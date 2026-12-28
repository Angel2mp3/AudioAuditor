using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;
using IOPath = System.IO.Path;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker
{
    public partial class MainWindow
    {
        // ═══════════════════════════════════════════
        //  File Analysis (multi-threaded)
        // ═══════════════════════════════════════════

        private ScanRemoteScheduler? _remoteScanScheduler;
        private readonly object _remoteScanSchedulerGate = new();
        private int _analysisGeneration;
        private Func<string, AnalysisSettingsSnapshot, CancellationToken, AudioFileInfo>? _scanFileAnalyzer;
        private static readonly AnalysisWorkGate DecoderWorkers = new();
        internal Func<string, AnalysisSettingsSnapshot, CancellationToken, AudioFileInfo> ScanFileAnalyzer
        {
            get => _scanFileAnalyzer ?? ((path, settings, token) => AudioAnalyzer.AnalyzeFile(path, settings, token));
            set => _scanFileAnalyzer = value;
        }
        internal Func<string, AiDetectionMode, CancellationToken, Task<IReadOnlyList<AiEvidenceRecord>>> LocalNeuralAnalyzer { get; set; } =
            (path, mode, token) => LocalNeuralDetectorPackService.AnalyzeQueuedAsync(path, mode, ThemeManager.MaxMemoryMB, token);
        private static IReadOnlyList<AiEvidenceRecord> LocalAiFailure(AiEvidenceOutcome outcome, string detail) =>
            new[] { new AiEvidenceRecord
            {
                DetectorId = "local-neural-pack", Kind = AiEvidenceKind.EmbeddedWatermark,
                Strength = AiEvidenceStrength.Authoritative, Outcome = outcome,
                Signal = "Local AI analysis", CheckedAtUtc = DateTime.UtcNow, Details = { detail }
            } };
        private int _analysisAddedItemCount;
        private long _analysisAddedBytes;
        private ScanPublicationBudget _scanPublicationBudget = new(1024);
        private readonly Dictionary<int, int> _analysisBatchesByGeneration = new();
        private readonly Dictionary<string, (int Generation, Task Completion)> _pendingAnalysisPaths =
            new(StringComparer.OrdinalIgnoreCase);

        private Task AnalyzeAndAddFiles(string[] filePaths) => AnalyzeManifestAsync(filePaths, _analysisGeneration);

        private async Task AnalyzeManifestAsync(IReadOnlyList<string> filePaths, int generation)
        {
            if (generation != _analysisGeneration || _mainWindowClosed) return;
            _refreshCts?.Cancel();
            CancelRefreshButton.Visibility = Visibility.Collapsed;
            var preparationToken = _importCts.Token;
            var claimedPaths = new List<string>();
            var batchCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cueParentsToWait = new List<Task>();
            try
            {

            bool IsKnownPath(string path) => _loadedFilePaths.Contains(path)
                || _pendingAnalysisPaths.TryGetValue(path, out var pending) && pending.Generation == generation;
            var candidates = new List<string>(filePaths.Count);
            var preparationSlice = Stopwatch.StartNew();
            foreach (string path in filePaths)
            {
                if (!IsKnownPath(path)) candidates.Add(path);
                if (preparationSlice.ElapsedMilliseconds < 8) continue;
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (generation != _analysisGeneration || _mainWindowClosed) return;
                preparationToken.ThrowIfCancellationRequested();
                preparationSlice.Restart();
            }
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var invalidCueFiles = new List<string>();
            var prepared = await Task.Run(() =>
            {
                var regular = new List<string>();
                var cues = new List<string>();
                var entries = new List<(string audioPath, Services.CueSheet sheet)>();
                foreach (string path in candidates)
                {
                    preparationToken.ThrowIfCancellationRequested();
                    if (!existing.Add(path)) continue;
                    if (!IOPath.GetExtension(path).Equals(".cue", StringComparison.OrdinalIgnoreCase)) regular.Add(path);
                    else
                    {
                        cues.Add(path);
                        var sheet = Services.CueSheetParser.Parse(path);
                        if (sheet != null && !string.IsNullOrEmpty(sheet.AudioFilePath)) entries.Add((sheet.AudioFilePath, sheet));
                        if (sheet == null) invalidCueFiles.Add(path);
                        else foreach (string audioSource in sheet.AudioFilePaths)
                            if (!string.Equals(audioSource, sheet.AudioFilePath, StringComparison.OrdinalIgnoreCase)) entries.Add((audioSource, sheet));
                    }
                }
                foreach (var entry in entries)
                    if (existing.Add(entry.audioPath)) regular.Add(entry.audioPath);
                // The first cache fingerprint can run FFmpeg's version probe. Resolve it on
                // the preparation worker, before the dispatcher claims any of these paths.
                if (regular.Count > 0)
                {
                    preparationToken.ThrowIfCancellationRequested();
                    _ = FfmpegDecoder.IsAvailable;
                }
                return (regular, cues, entries);
            }, preparationToken);
            if (generation != _analysisGeneration || _mainWindowClosed) return;
            var newPaths = prepared.regular;
            if (invalidCueFiles.Count > 0)
                ErrorDialog.Show("CUE Sheets Skipped", $"{invalidCueFiles.Count:N0} CUE sheet(s) could not be imported because a source file is missing or the track definitions are invalid.", this);
            var cueFiles = prepared.cues;
            var cueEntries = prepared.entries;
            // Another import may have claimed or published paths while preparation ran.
            newPaths.RemoveAll(IsKnownPath);
            foreach (var entry in cueEntries)
            {
                if (_pendingAnalysisPaths.TryGetValue(entry.audioPath, out var parent) && parent.Generation == generation)
                    cueParentsToWait.Add(parent.Completion);
            }
            if (newPaths.Count == 0 && cueEntries.Count == 0)
            {
                // Every file was already loaded. With no scan running, the record written for this
                // import would otherwise offer to resume a scan that never needed to run.
                if (Volatile.Read(ref _activeBatches) == 0) ClearInterruptedScan();
                return;
            }

            foreach (string path in newPaths.Concat(cueFiles).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                _pendingAnalysisPaths[path] = (generation, batchCompletion.Task);
                claimedPaths.Add(path);
            }

            // ── COSMIC pre-flight: decide whether this batch goes to COSMIC ──
            // Each new recording spends a check or a credit, so a batch is confirmed first unless
            // the user said not to ask. Skipping still scans the files, just without COSMIC.
            HashSet<string>? cosmicTargets = null;
            string cosmicKey = "";
            if (ThemeManager.CosmicAiDetection && ThemeManager.CosmicPrivacyAccepted && !ThemeManager.OfflineModeEnabled)
            {
                cosmicKey = CredentialStore.Load().GetValueOrDefault(CosmicDetectionService.CredentialKey, "");
                var eligible = newPaths.Where(CosmicDetectionService.AcceptsExtension)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (string.IsNullOrWhiteSpace(cosmicKey))
                {
                    MaybeShowCosmicSetupReminder();
                }
                else if (eligible.Count > 0
                         && (ThemeManager.CosmicSkipBatchConfirm || await ShowCosmicBatchOverlayAsync(eligible.Count)))
                {
                    cosmicTargets = eligible;
                }
            }

            // ── Slow-scan offer: a long scan can leave out its slower checks, for this scan only ──
            // Only for a fresh scan (a batch added to a running one keeps that scan's checks), and
            // only for files the cache cannot answer, so rescanning a known library never asks.
            bool skipSlowChecks = false;
            if (!_isAnalyzing && newPaths.Count > 0)
            {
                var liveSettings = AnalysisSettingsSnapshot.From(new ThemeManagerSettings());
                bool offerSkip = ThemeManager.SlowScanPromptEnabled && AnalysisCostTable.Skippable(liveSettings).Count > 0;
                bool mayBeLarge = newPaths.Count >= LargeImportNoticeFiles;
                if (offerSkip || mayBeLarge)
                {
                    string liveFingerprint = liveSettings.CacheFingerprint;
                    bool cacheOn = ThemeManager.ScanCacheEnabled;
                    int uncached = await Task.Run(() =>
                    {
                        if (cacheOn) ScanCacheService.EnsureLoaded();
                        return ScanCacheService.EstimateUncachedCount(newPaths, liveFingerprint, cacheOn);
                    });
                    int workers = ThemeManager.MaxConcurrency;
                    if (generation != _analysisGeneration) return;
                    if (offerSkip && !_isAnalyzing && AnalysisCostTable.ShouldOfferSkip(uncached, liveSettings, workers))
                    {
                        skipSlowChecks = await ShowSlowScanOverlayAsync(uncached,
                            AnalysisCostTable.Estimate(uncached, liveSettings, workers),
                            AnalysisCostTable.Estimate(uncached, AnalysisCostTable.WithoutSlowChecks(liveSettings), workers),
                            AnalysisCostTable.Skippable(liveSettings));
                        if (generation != _analysisGeneration) return;
                    }
                    if (!_isAnalyzing && uncached >= LargeImportNoticeFiles)
                    {
                        var settingsForEstimate = skipSlowChecks ? AnalysisCostTable.WithoutSlowChecks(liveSettings) : liveSettings;
                        string duration = AnalysisCostTable.Describe(AnalysisCostTable.Estimate(uncached, settingsForEstimate, workers).Duration);
                        string saved = ThemeManager.ScanCacheEnabled
                            ? " Results are saved as you go, so you can pause, or close the app and pick up where you left off."
                            : " Turn on \"Remember previous scan results\" in Settings to keep results if the scan is interrupted.";
                        ShowThemedNotice("Large import",
                            $"{uncached:N0} files to check. This should take {duration}.{saved}", autoDismissSeconds: 15);
                    }
                }
            }

            if (generation != _analysisGeneration) return;
            bool isFirstBatch = !_isAnalyzing;
            if (isFirstBatch)
            {
                ResetScanCacheSaveWarning();
                LastScanPhaseMilliseconds.Clear();
                _scanCompletionEpoch++;
                _analysisAddedItemCount = 0;
                _analysisAddedBytes = 0;
                _analysisCts?.Cancel();
                _remoteScanScheduler?.Stop();
                _remoteScanScheduler = null;
                _analysisCts = new CancellationTokenSource();
                _analysisCompleted = 0;
                _analysisTotal = 0;
                _analysisStartTime = DateTime.UtcNow;
                // Dispose the previous scan's gates before replacing them — every completed scan
                // used to leave one of each behind for the GC.
                // A cleared generation still owns its gates until all of its workers finish.
                if (_analysisBatchesByGeneration.Count == 0)
                {
                _analysisSemaphore?.Dispose();
                _cosmicSemaphore?.Dispose();
                }
                _analysisSemaphore = new SemaphoreSlim(ThemeManager.MaxConcurrency);
                // Three at once: the most analyses a paid COSMIC account may have waiting.
                _cosmicSemaphore = new SemaphoreSlim(3);
                var scanSettings = AnalysisSettingsSnapshot.From(new ThemeManagerSettings());
                _analysisSettingsSnapshot = skipSlowChecks ? AnalysisCostTable.WithoutSlowChecks(scanSettings) : scanSettings;
                _scanEta = new ScanEtaEstimator(ThemeManager.MaxConcurrency,
                    ScanEtaEstimator.PriorFromCostTable(_analysisSettingsSnapshot));
                _isAnalyzing = true;
                AnalysisProgressPanel.Visibility = Visibility.Visible;
                AnalysisPauseButton.Visibility = Visibility.Visible;
                AnalysisPauseButton.Content = "⏸";
                _analysisPauseEvent.Set(); // ensure not paused from previous run
                AudioAnalyzer.PauseEvent = _analysisPauseEvent;
                AnalysisProgress.Value = 0;
                AnalysisEtaText.Text = "";
            }
            var ct = _analysisCts!.Token;
            var analysisSettings = _analysisSettingsSnapshot ?? AnalysisSettingsSnapshot.From(new ThemeManagerSettings());

            Interlocked.Add(ref _analysisTotal, newPaths.Count);
            var eta = _scanEta;
            if (eta != null) StartScanEtaProfiling(eta, newPaths, analysisSettings.CacheFingerprint, ct);
            int currentTotal = _analysisTotal;
            AnalysisProgress.Maximum = currentTotal;
            StatusText.Text = $"Analyzing {_analysisCompleted} / {currentTotal} files..."
                              + (ThemeManager.OpenAiProvenanceBatchEnabled
                                  ? "  |  OpenAI verification enabled" : "")
                              + (cosmicTargets != null ? "  |  Checking with COSMIC" : "");

            Interlocked.Increment(ref _activeBatches);
            _analysisBatchesByGeneration.TryGetValue(generation, out int generationBatches);
            _analysisBatchesByGeneration[generation] = generationBatches + 1;
            var semaphore = _analysisSemaphore!;
            var cosmicGate = _cosmicSemaphore!;
            var pendingUiResults = new ConcurrentQueue<AudioFileInfo>();
            var publicationBudget = _scanPublicationBudget;
            int uiFlushScheduled = 0;
            AudioFileInfo? firstAddedItem = null;
            int addedItemCount = 0;
            var publishedPaths = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            AudioFileInfo? failedUiPublication = null;

            void FlushPendingResultsOnUi()
            {
                if (generation != _analysisGeneration)
                {
                    while (pendingUiResults.TryDequeue(out _)) publicationBudget.Release();
                    return;
                }
                // Do NOT wrap these adds in _filteredView.DeferRefresh(). The grid's view is
                // filtered, sorted and grouped by folder, so batching the re-settle looks like an
                // easy win — but ListCollectionView throws "Cannot change or check the contents or
                // Current position of CollectionView while Refresh is being deferred" on the first
                // Add, because it reads CurrentPosition while processing the change. DeferRefresh
                // is for batching changes to the *view's* filter/sort/group settings, not for bulk
                // mutation of the source. Deferring here dequeued an item, threw on Add, lost that
                // row, and left uiFlushScheduled stuck at 1 so the grid stopped updating for the
                // rest of the scan. See GroupedViewDeferRefreshTests.
                long publishStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    ScanUiBatch.Drain(pendingUiResults, pending =>
                    {
                        // A collection observer can throw after Add has already inserted the row.
                        // Retrying that publication must not insert it twice.
                        if (!ReferenceEquals(failedUiPublication, pending) || !_files.Contains(pending))
                        {
                            FavoritesService.Apply(new[] { pending });
                            try { _files.Add(pending); }
                            catch { failedUiPublication = pending; throw; }
                        }
                        failedUiPublication = null;
                        firstAddedItem ??= pending;
                        addedItemCount++;
                        _analysisAddedItemCount++;
                        _analysisAddedBytes += pending.FileSizeBytes;
                        LocalStatsCollector.RecordAnalysisResult(pending);
                    }, _ => publicationBudget.Release());
                }
                catch (Exception ex) when (failedUiPublication != null && _files.Contains(failedUiPublication))
                {
                    // The row still owns its queue slot. Let either drain loop retry it even
                    // when every producer is waiting for a permit and cannot schedule a flush.
                    if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex, "Scan result publication");
                    return;
                }
                RecordScanPhase("publication", publishStarted);

                int count = Volatile.Read(ref _analysisCompleted);
                int total = Volatile.Read(ref _analysisTotal);
                AnalysisProgress.Maximum = total;
                AnalysisProgress.Value = Math.Min(count, total);
                StatusText.Text = $"Analyzed {count} / {total} files..."
                                  + (ThemeManager.OpenAiProvenanceBatchEnabled
                                      ? "  |  OpenAI verification enabled" : "")
                                  + (cosmicTargets != null ? "  |  Checking with COSMIC" : "");
                AnalysisEtaText.Text = _scanEta is { } liveEta
                    ? ScanEtaEstimator.Format(liveEta.Remaining())
                    : AnalysisEta.Format(count, total, DateTime.UtcNow - _analysisStartTime);
                if (_remoteScanScheduler is { } remote)
                {
                    int cosmicPending = remote.Pending(0), openAiPending = remote.Pending(1), resemblePending = remote.Pending(2);
                    if (cosmicPending > 0) StatusText.Text += $"  |  COSMIC pending: {cosmicPending:N0}";
                    if (openAiPending > 0) StatusText.Text += $"  |  OpenAI pending: {openAiPending:N0}";
                    if (resemblePending > 0) StatusText.Text += $"  |  Resemble pending: {resemblePending:N0}";
                    if (remote.Pending(3) > 0) StatusText.Text += $"  |  Local AI pending: {remote.Pending(3):N0}";
                }
            }

            void ScheduleUiFlush()
            {
                if (Interlocked.CompareExchange(ref uiFlushScheduled, 1, 0) != 0)
                    return;

                _ = Dispatcher.InvokeAsync(() =>
                {
                    RunScheduledUiFlush(() =>
                    {
                        FlushPendingResultsOnUi();
                    }, () =>
                    {
                        Interlocked.Exchange(ref uiFlushScheduled, 0);
                    });
                    if (!pendingUiResults.IsEmpty)
                        ScheduleUiFlush();
                }, DispatcherPriority.Background);
            }

            async ValueTask QueueUiResultAsync(AudioFileInfo result)
            {
                if (generation != _analysisGeneration || ct.IsCancellationRequested) return;
                if (!publishedPaths.TryAdd(result.FilePath, 0)) { ScheduleUiFlush(); return; }
                await publicationBudget.WaitAsync(ct);
                if (generation != _analysisGeneration || ct.IsCancellationRequested)
                {
                    publicationBudget.Release();
                    return;
                }
                pendingUiResults.Enqueue(result);
                ScheduleUiFlush();
            }

            async Task FlushPendingResultsAsync()
            {
                do
                {
                    await Dispatcher.InvokeAsync(FlushPendingResultsOnUi, DispatcherPriority.Background);
                } while (!pendingUiResults.IsEmpty || Volatile.Read(ref uiFlushScheduled) != 0);
            }

            try
            {
                // Built once for the whole batch. CacheFingerprint is a computed property (~20
                // interpolated strings + a Join); the per-file overloads rebuilt it twice per file
                // for a value that never changes within a scan.
                string batchFingerprint = analysisSettings.CacheFingerprint;
                string openAiKey = CredentialStore.Load()
                    .GetValueOrDefault(OpenAiProvenanceVerifier.CredentialKey, "");
                bool openAiBatchEnabled = ThemeManager.OpenAiProvenanceBatchEnabled
                                          && ThemeManager.OpenAiProvenancePrivacyAccepted
                                          && !ThemeManager.OfflineModeEnabled
                                          && !string.IsNullOrWhiteSpace(openAiKey);
                var openAiVerifier = new OpenAiProvenanceVerifier(apiKey: () => openAiKey);
                using var openAiGate = new SemaphoreSlim(1, 1);
                string openAiBatchId = Guid.NewGuid().ToString("N");

                // The user's own Resemble key is read once per scan and sent only to Resemble.
                string resembleKey = CredentialStore.Load()
                    .GetValueOrDefault(ResembleWatermarkVerifier.CredentialKey, "");
                bool resembleEnabled = ThemeManager.ResembleWatermarkEnabled
                                       && ThemeManager.ResembleUploadPrivacyAccepted
                                       && ThemeManager.ResembleUploadPrivacyVersion == ResembleWatermarkVerifier.CurrentConsentVersion
                                       && !ThemeManager.OfflineModeEnabled
                                       && !string.IsNullOrWhiteSpace(resembleKey);
                var resembleVerifier = new ResembleWatermarkVerifier(apiKey: () => resembleKey);
                using var resembleGate = new SemaphoreSlim(1, 1);
                string resembleBatchId = Guid.NewGuid().ToString("N");
                if (resembleEnabled)
                    batchFingerprint += "|resembleRemote=" + ResembleWatermarkVerifier.CurrentConsentVersion;
                var cosmic = new CosmicDetectionService(apiKey: () => cosmicKey);
                if (cosmicTargets != null)
                    batchFingerprint += "|cosmicRemote=1";
                if (openAiBatchEnabled)
                {
                    long sevenDayBucket = DateTime.UtcNow.Ticks / TimeSpan.FromDays(7).Ticks;
                    batchFingerprint += $"|openAiRemote=1|openAiCacheBucket={sevenDayBucket}";
                }

                // One bounded pass over the whole batch rather than chunks of 500 joined by a
                // Task.WhenAll. The chunk barrier meant a single slow file at the tail of a chunk
                // left every other worker idle until it finished, and a paused scan could hold one
                // Task.Delay poller per queued file. ForEachAsync keeps only MaxDegreeOfParallelism
                // workers alive, which caps both the task allocation the chunking was there to
                // avoid and the number of pollers.
                var parallelOptions = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, ThemeManager.MaxConcurrency),
                    CancellationToken = ct
                };

                void LogRemoteQueueError(Exception ex)
                {
                    if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex);
                }
                // The fourth stage runs verified local models independently of the audio workers.
                bool localAiEnabled = analysisSettings.EnableDefaultAiDetection && analysisSettings.AiDetectionMode != AiDetectionMode.Fast;
                ScanRemoteScheduler GetScheduler()
                {
                    lock (_remoteScanSchedulerGate)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (generation != _analysisGeneration) throw new OperationCanceledException(ct);
                        return _remoteScanScheduler ??= new ScanRemoteScheduler(ct, LogRemoteQueueError,
                        async work =>
                        {
                            if (generation != _analysisGeneration || !work.File.IsLocalAiPending) return;
                            await Dispatcher.InvokeAsync(() =>
                            {
                                if (generation == _analysisGeneration && work.File.IsLocalAiPending)
                                    AiEvidencePipeline.CompleteLocalNeural(work.File, LocalAiFailure(AiEvidenceOutcome.Cancelled,
                                        "Local AI analysis was cancelled."));
                            }, DispatcherPriority.Background);
                        });
                    }
                }
                var scheduler = cosmicTargets != null || openAiBatchEnabled || resembleEnabled ? GetScheduler() : null;

                Task CompleteAnalyzedRow(AudioFileInfo row, bool cacheable, long size, DateTime written, bool hasStamp, bool deferred = false)
                {
                    if (generation != _analysisGeneration || ct.IsCancellationRequested) return Task.CompletedTask;
                    if (ThemeManager.ScanCacheEnabled && cacheable && !row.AiEvidenceReport.HasRemoteFailure)
                    {
                        try
                        {
                            if (hasStamp) ScanCacheService.Set(row, batchFingerprint, size, written);
                            else ScanCacheService.Set(row, batchFingerprint);
                        }
                        catch (Exception ex) { LogRemoteQueueError(ex); }
                        CheckpointScanCacheIfDue();
                    }
                    Interlocked.Increment(ref _analysisCompleted);
                    if (deferred) ScheduleUiFlush();
                    return Task.CompletedTask;
                }

                async Task RunScheduledRemote(ScanRemoteScheduler.Row work, int provider, CancellationToken token)
                {
                    while (!_analysisPauseEvent.Wait(0)) await Task.Delay(10, token);
                    token.ThrowIfCancellationRequested();
                    if (generation != _analysisGeneration) return;
                    if (provider == 3)
                    {
                        IReadOnlyList<AiEvidenceRecord> evidence;
                        try
                        {
                            evidence = work.SourceUnchanged()
                                ? await LocalNeuralAnalyzer(work.SourcePath, analysisSettings.AiDetectionMode, token)
                                : LocalAiFailure(AiEvidenceOutcome.Error, "Source audio changed before local AI analysis. Refresh the file.");
                            if (!work.SourceUnchanged())
                                evidence = LocalAiFailure(AiEvidenceOutcome.Error, "Source audio changed during local AI analysis. Refresh the file.");
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            evidence = LocalAiFailure(AiEvidenceOutcome.Cancelled, "Local AI analysis was cancelled.");
                        }
                        catch (Exception ex)
                        {
                            LogRemoteQueueError(ex);
                            evidence = LocalAiFailure(AiEvidenceOutcome.Error, "Local AI analysis could not be completed.");
                        }
                        // Older packs may explicitly report optional WavMark as unavailable even in Standard mode.
                        if (evidence.Any(e => e.IsPending || (e.DetectorId != "wavmark" || analysisSettings.AiDetectionMode == AiDetectionMode.Thorough)
                                && e.Outcome is AiEvidenceOutcome.Error or AiEvidenceOutcome.TimedOut
                                    or AiEvidenceOutcome.Cancelled or AiEvidenceOutcome.Unavailable)) work.Cacheable = false;
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (generation == _analysisGeneration)
                                AiEvidencePipeline.CompleteLocalNeural(work.File, evidence);
                        }, DispatcherPriority.Background);
                        return;
                    }
                    var check = provider == 0 ? CosmicRemote : provider == 1 ? OpenAiRemote : ResembleRemote;
                    var temporary = new AudioFileInfo();
                    try
                    {
                        if (!work.SourceUnchanged())
                        {
                            work.Cacheable = false;
                            temporary.AiEvidenceReport.Add(RemoteFailure(check, AiEvidenceOutcome.Error,
                                "Source audio changed or became unavailable before the online check; no upload was started."));
                        }
                        else
                        {
                            if (provider == 0)
                                await RunRemoteCheckAsync(temporary, t => cosmic.AnalyzeAsync(work.SourcePath, work.File.DurationSeconds, t), check, cosmicGate, token);
                            else if (provider == 1)
                                await RunRemoteCheckAsync(temporary, t => VerifyRemote(openAiVerifier, work.SourcePath, work.File.DurationSeconds, openAiBatchId, t), check, openAiGate, token);
                            else
                                await RunRemoteCheckAsync(temporary, t => VerifyRemote(resembleVerifier, work.SourcePath, work.File.DurationSeconds, resembleBatchId, t), check, resembleGate, token);
                            if (!work.SourceUnchanged())
                            {
                                work.Cacheable = false;
                                temporary.AiEvidenceReport.Replace(RemoteFailure(check, AiEvidenceOutcome.Error,
                                    "Source audio changed during the online check. Refresh the file before checking it again."));
                            }
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        work.Cacheable = false;
                        LogRemoteQueueError(ex);
                        temporary.AiEvidenceReport.Replace(RemoteFailure(check, AiEvidenceOutcome.Error,
                            $"{check.Label} could not be completed."));
                    }
                    await Dispatcher.InvokeAsync(() =>
                    {
                        ScanRemoteWorkQueue.ApplyResult(work.File, temporary.AiEvidenceReport, generation, _analysisGeneration, token);
                    }, DispatcherPriority.Background);
                }

                var remoteBatch = new ScanRemoteScheduler.Batch(RunScheduledRemote,
                    work => CompleteAnalyzedRow(work.File, work.Cacheable, work.Size, work.Written, work.HasStamp, deferred: true));

                try
                {
                    await Parallel.ForEachAsync(newPaths, parallelOptions, async (path, _) =>
                    {
                        AudioFileInfo? info = null;
                        bool acquired = false;
                        bool cacheAnalysisResult = false;
                        long statSize = 0;
                        DateTime statWritten = default;
                        bool statTaken = false;
                        // Cached results must honor pause too, before taking the cache-hit return.
                        try
                        {
                            ct.ThrowIfCancellationRequested();
                            while (!_analysisPauseEvent.Wait(0)) await Task.Delay(10, ct);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { return; }
                        long slotStarted = Stopwatch.GetTimestamp();
                        long workStarted = 0;
                        long FileSizeOnWorker()
                        {
                            if (statTaken) return statSize;
                            try { return new FileInfo(path).Length; }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
                        }

                        // ── Check scan cache first ──
                        if (ThemeManager.ScanCacheEnabled)
                        {
                            try
                            {
                                var fi = new System.IO.FileInfo(path);
                                if (fi.Exists)
                                {
                                    statSize = fi.Length;
                                    statWritten = fi.LastWriteTimeUtc;
                                    statTaken = true;
                                    // Waits out the background startup load instead of missing every file.
                                    ScanCacheService.EnsureLoaded();
                                    if (ScanCacheService.TryGet(path, statSize, statWritten, batchFingerprint, out var cached) && cached != null)
                                    {
                                        eta?.Complete(path, cached: true, statSize, Stopwatch.GetElapsedTime(slotStarted).TotalSeconds);
                                        Interlocked.Increment(ref _analysisCompleted);
                                        await QueueUiResultAsync(cached);
                                        return;
                                    }
                                }
                            }
                            catch { /* cache miss — fall through to normal analysis */ }
                        }

                        if (!statTaken && (cosmicTargets != null || openAiBatchEnabled || resembleEnabled || localAiEnabled))
                        {
                            try
                            {
                                var stamp = new FileInfo(path);
                                statSize = stamp.Length; statWritten = stamp.LastWriteTimeUtc; statTaken = true;
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                        }

                        try
                        {
                            // Wait if analysis is paused (poll so we don't pin a ThreadPool thread)
                            while (!_analysisPauseEvent.Wait(0))
                            {
                                await Task.Delay(10, ct);
                            }
                            await semaphore.WaitAsync(ct);
                            acquired = true;
                            ct.ThrowIfCancellationRequested();
                            await ThemeManager.WaitForMemoryAsync(ct);
                            PauseIfSystemMemoryLow();
                            ct.ThrowIfCancellationRequested();
                            workStarted = Stopwatch.GetTimestamp();

                            // Runs on the ThreadPool. Concurrency is already capped by the semaphore
                            // above, so LongRunning only meant spinning up and tearing down a
                            // dedicated OS thread (1 MB of stack reserve) once PER FILE — 100k
                            // files meant 100k thread creations.
                            try
                            {
                                // Analysis runs as its own work item so the budget is binding: a decoder
                                // stuck in native code (seen in Media Foundation's Read) never observes the
                                // token, and awaiting it directly left the scan waiting on that file forever.
                                info = await DecoderWorkers.RunAsync(token => _scanFileAnalyzer != null ? _scanFileAnalyzer(path, analysisSettings, token)
                                        : AudioAnalyzer.AnalyzeFile(path, analysisSettings, token, deferLocalNeuralChecks: true),
                                    Math.Max(1, ThemeManager.MaxConcurrency),
                                    AudioDefectScanner.ScanTimeBudget(analysisSettings.EnableIntegrityVerification, analysisSettings.EnableAudioDefects),
                                    ct, IOPath.GetExtension(path));
                                cacheAnalysisResult = true;
                            }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                            {
                                info = new AudioFileInfo
                                {
                                    FilePath = path,
                                    FileName = IOPath.GetFileName(path),
                                    FolderPath = IOPath.GetDirectoryName(path) ?? "",
                                    Extension = IOPath.GetExtension(path).ToLowerInvariant(),
                                    Status = AudioStatus.Unknown,
                                    ErrorMessage = "Analysis timed out",
                                    AiEvidenceReport = new AiDetectionReport
                                    {
                                        Evidence = new List<AiEvidenceRecord>
                                        {
                                            new()
                                            {
                                                DetectorId = "analysis",
                                                Kind = AiEvidenceKind.EmbeddedWatermark,
                                                Strength = AiEvidenceStrength.Authoritative,
                                                Outcome = AiEvidenceOutcome.TimedOut,
                                                Signal = "AI detector scan",
                                                CheckedAtUtc = DateTime.UtcNow,
                                                Details = new List<string> { "Analysis exceeded the per-file time limit." }
                                            }
                                        }
                                    }
                                };
                            }
                            ct.ThrowIfCancellationRequested();
                        }
                        catch (OperationCanceledException) { return; }
                        catch
                        {
                            if (!ct.IsCancellationRequested)
                            {
                                Interlocked.Increment(ref _analysisCompleted);
                                await QueueUiResultAsync(new AudioFileInfo
                                {
                                    FilePath = path,
                                    FileName = IOPath.GetFileName(path),
                                    FolderPath = IOPath.GetDirectoryName(path) ?? "",
                                    Extension = IOPath.GetExtension(path).ToLowerInvariant(),
                                    Status = AudioStatus.Unknown,
                                    ErrorMessage = "Failed to open or analyze",
                                    FileSizeBytes = FileSizeOnWorker()
                                });
                            }
                            return;
                        }
                        finally
                        {
                            if (acquired) semaphore.Release();
                            if (workStarted != 0 && !ct.IsCancellationRequested)
                                eta?.Complete(path, cached: false, FileSizeOnWorker(), Stopwatch.GetElapsedTime(workStarted).TotalSeconds);
                        }

                        if (info != null)
                        {
                            if (info.FileSizeBytes == 0) info.FileSizeBytes = FileSizeOnWorker();
                            int providers = (cosmicTargets?.Contains(path) == true ? 1 : 0)
                                | (openAiBatchEnabled ? 2 : 0) | (resembleEnabled ? 4 : 0);
                            IDisposable? protection = null;
                            if (info.AiEvidenceReport.Evidence.Any(e => e.IsPending && AiEvidencePipeline.IsLocalNeuralRecord(e)))
                            {
                                scheduler ??= GetScheduler();
                                try
                                {
                                    protection = AudioFileMutationGuard.ProtectForLocalAi(path);
                                    info.IsLocalAiPending = true;
                                    providers |= 8;
                                }
                                catch (IOException ex)
                                {
                                    cacheAnalysisResult = false;
                                    AiEvidencePipeline.CompleteLocalNeural(info, LocalAiFailure(AiEvidenceOutcome.Error, ex.Message));
                                }
                            }
                            if (providers != 0)
                            {
                                // Requested-but-pending checks remain visible in reports and issue filters.
                                for (int provider = 0; provider < 3; provider++)
                                    if ((providers & (1 << provider)) != 0)
                                        info.AiEvidenceReport.Replace(RemoteFailure(provider == 0 ? CosmicRemote : provider == 1 ? OpenAiRemote : ResembleRemote,
                                            AiEvidenceOutcome.NotRun, "Online check is pending."));
                            }
                            try
                            {
                                await QueueUiResultAsync(info);
                                if (providers == 0)
                                    await CompleteAnalyzedRow(info, cacheAnalysisResult, statSize, statWritten, statTaken);
                                else
                                {
                                    scheduler!.Register(new ScanRemoteScheduler.Row(info, remoteBatch, providers, cacheAnalysisResult,
                                        statSize, statWritten, statTaken, protection));
                                    protection = null;
                                }
                            }
                            finally
                            {
                                if (protection != null)
                                {
                                    protection.Dispose();
                                    await Dispatcher.InvokeAsync(() =>
                                    {
                                        if (generation == _analysisGeneration && info.IsLocalAiPending)
                                            AiEvidencePipeline.CompleteLocalNeural(info, LocalAiFailure(AiEvidenceOutcome.Cancelled,
                                                "Local AI analysis was cancelled."));
                                    }, DispatcherPriority.Background);
                                }
                            }
                        }
                    });
                }
                catch (OperationCanceledException) { /* cancelled — still flush what finished */ }
                finally
                {
                    remoteBatch.Seal();
                    try { await remoteBatch.Completion.WaitAsync(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                }

                await FlushPendingResultsAsync();
                if (generation != _analysisGeneration) return;

                // Save scan cache to disk after batch completes
                if (ThemeManager.ScanCacheEnabled)
                {
                    long cacheStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    // Whole-scan cache write: failing silently means every rescan stays slow.
                    try
                    {
                        var error = await Task.Run(() => ScanCacheService.SaveToDisk());
                        if (error != null) throw error;
                    }
                    catch (Exception ex) { ReportScanCacheSaveFailure(ex, "Scan cache"); }
                    RecordScanPhase("cachePersistence", cacheStarted);
                }

                // ── Create virtual tracks from cue sheets ──
                // One index up front instead of a linear scan of _files per cue entry.
                if (cueParentsToWait.Count > 0)
                    await Task.WhenAll(cueParentsToWait);
                if (generation != _analysisGeneration) return;
                Dictionary<string, AudioFileInfo>? filesByPath = null;
                bool cueTracksAdded = false;
                if (cueEntries.Count > 0)
                {
                    filesByPath = new Dictionary<string, AudioFileInfo>(StringComparer.OrdinalIgnoreCase);
                    foreach (var f in _files)
                    {
                        existing.Add(f.FilePath);
                        filesByPath[f.FilePath] = f;
                    }
                }

                foreach (var (audioPath, sheet) in cueEntries)
                {
                    // Find the analyzed parent file
                    if (!filesByPath!.TryGetValue(audioPath, out var parent)) continue;

                    StatusText.Text = "Checking CUE tracks...";
                    var virtualTracks = await BuildCueTracksAsync(sheet, parent, existing, analysisSettings, ct);
                    if (generation != _analysisGeneration) return;
                    // Another scan may have listed these tracks in the meantime, or the image may have been removed.
                    if (!_sourcePositions.ContainsKey(parent)) continue;
                    existing.UnionWith(_files.Where(f => f.IsCueVirtualTrack).Select(f => f.FilePath));
                    virtualTracks.RemoveAll(track => existing.Contains(track.FilePath));
                    cueTracksAdded |= virtualTracks.Count > 0;
                    foreach (var virtualTrack in virtualTracks)
                    {
                        firstAddedItem ??= virtualTrack;
                        addedItemCount++;
                        _analysisAddedItemCount++;
                        existing.Add(virtualTrack.FilePath);
                        FavoritesService.Apply(new[] { virtualTrack });
                        _files.Add(virtualTrack);
                    }
                }
                if (cueTracksAdded && ThemeManager.ScanCacheEnabled)
                {
                    var error = await Task.Run(() => ScanCacheService.SaveToDisk());
                    if (error != null) ReportScanCacheSaveFailure(error, "Scan cache");
                }
            }
            finally
            {
                try
                {
                if (generation == _analysisGeneration)
                {
                if (Interlocked.Decrement(ref _activeBatches) == 0)
                {
                    addedItemCount = _analysisAddedItemCount;
                    long completedAddedBytes = _analysisAddedBytes;
                    _isAnalyzing = false;
                    _scanEta = null;
                    ClearInterruptedScan();
                    _remoteScanScheduler?.Stop();
                    _analysisSettingsSnapshot = null;
                    AudioAnalyzer.PauseEvent = null;
                    AnalysisProgressPanel.Visibility = Visibility.Collapsed;
                    AnalysisPauseButton.Visibility = Visibility.Collapsed;
                    AnalysisEtaText.Text = "";

                    // New rows already carry favorites before entering the view.
                    long favoriteStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    RefreshScanFavoriteSort();
                    RecordScanPhase("favoriteSort", favoriteStarted);
                    var completionSnapshot = await CaptureScanCompletionAsync(generation);
                    if (completionSnapshot != null)
                    {
                        StatusText.Text = completionSnapshot.Summary;
                        FocusNewlyAddedFile(firstAddedItem, addedItemCount);
                    }

                    LocalStatsCollector.RecordScan(addedItemCount, completedAddedBytes);

                    // End of scan is the natural point to persist everything the per-file
                    // RecordAnalysisResult calls accumulated in memory. Off the UI thread: the
                    // stats file can be several MB before compression.
                    _ = Task.Run(() => LocalStatsCollector.Flush());

                    // Update lifetime stats for 30-day popup
                    if (ThemeManager.FirstScanDate == default)
                        ThemeManager.FirstScanDate = DateTime.Now;
                    ThemeManager.TotalFilesScannedLifetime += addedItemCount;
                    int beforeStatsSave = ThemeManager.SettingsRevision;
                    ThemeManager.SavePlayOptions();
                    PreservePreloadAfterBookkeeping(beforeStatsSave);

                    // Persist the working set so "restore last session" can reload it.
                    if (completionSnapshot != null) SaveScanCompletion(completionSnapshot, generation);

                    // CD Rip Checker: stamp per-folder rip-log verdicts (opt-in; one cambia run per folder).

                    ScheduleDonationPopup();
                }
                }
                }
                finally
                {
                    int remaining = _analysisBatchesByGeneration[generation] - 1;
                    if (remaining > 0) _analysisBatchesByGeneration[generation] = remaining;
                    else
                    {
                        _analysisBatchesByGeneration.Remove(generation);
                        if (generation != _analysisGeneration)
                        {
                            semaphore.Dispose();
                            cosmicGate.Dispose();
                        }
                        if (_mainWindowClosed && _analysisBatchesByGeneration.Count == 0)
                            _analysisPauseEvent.Dispose();
                    }
                }
            }
            }
            catch (OperationCanceledException) when (preparationToken.IsCancellationRequested) { }
            finally
            {
                foreach (string path in claimedPaths)
                    if (_pendingAnalysisPaths.TryGetValue(path, out var claim)
                        && ReferenceEquals(claim.Completion, batchCompletion.Task))
                        _pendingAnalysisPaths.Remove(path);
                batchCompletion.TrySetResult();
            }
        }

        /// <summary>Who a remote check's records belong to, so a failure is labelled as its own.</summary>
        private sealed record RemoteCheck(string DetectorId, string Provider, string Signal, string Label);

        private static readonly RemoteCheck OpenAiRemote =
            new("openai-provenance-api", "OpenAI", "SynthID", "OpenAI verification");
        private static readonly RemoteCheck ResembleRemote =
            new("resemble-watermark-api", "Resemble AI", "PerTh watermark", "Resemble verification");
        private static readonly RemoteCheck CosmicRemote =
            new(CosmicDetectionService.DetectorId, CosmicDetectionService.ProviderName,
                CosmicDetectionService.SignalName, "The COSMIC check");

        private static Task<AiEvidenceRecord> VerifyRemote(IAiProviderVerifier verifier, string path,
            double durationSeconds, string batchId, CancellationToken ct) =>
            RemoteAiVerificationService.VerifyAsync(verifier, path, durationSeconds,
                new RemoteVerificationConsent(batchId, verifier.ProviderId, DateTime.UtcNow, UploadApproved: true), ct);

        /// <summary>
        /// Runs one remote check for one file and records exactly one result for it: the
        /// provider's answer, or a failure that names that provider. Scan cancellation propagates.
        /// </summary>
        private static void RunScheduledUiFlush(Action flush, Action release)
        {
            try { flush(); }
            finally { release(); }
        }

        private static async Task RunRemoteCheckAsync(AudioFileInfo info,
            Func<CancellationToken, Task<AiEvidenceRecord>> run, RemoteCheck check, SemaphoreSlim gate,
            CancellationToken ct)
        {
            await gate.WaitAsync(ct);
            AiEvidenceRecord record;
            try
            {
                record = await run(ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                record = RemoteFailure(check, AiEvidenceOutcome.TimedOut, $"{check.Label} timed out.");
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                record = RemoteFailure(check, AiEvidenceOutcome.Error, $"{check.Label} could not be completed.");
            }
            finally { gate.Release(); }

            info.AiEvidenceReport.Replace(record);
            info.NotifyAiEvidenceChanged();
        }

        private static AiEvidenceRecord RemoteFailure(RemoteCheck check, AiEvidenceOutcome outcome, string detail) => new()
        {
            DetectorId = check.DetectorId,
            DetectorVersion = "v1",
            // A failure has nothing to confirm, but it keeps its detector's kind so the evidence
            // window groups it with that detector's results.
            Kind = check == CosmicRemote ? AiEvidenceKind.StatisticalModel : AiEvidenceKind.ProviderVerification,
            Strength = check == CosmicRemote ? AiEvidenceStrength.Statistical : AiEvidenceStrength.Authoritative,
            Outcome = outcome,
            Provider = check.Provider,
            Signal = check.Signal,
            IsRemote = true,
            CheckedAtUtc = DateTime.UtcNow,
            Details = new List<string> { detail }
        };

        private void FocusNewlyAddedFile(AudioFileInfo? item, int addedCount)
        {
            if (!ThemeManager.FocusNewlyAddedFilesEnabled || item == null || addedCount <= 0)
                return;

            Dispatcher.InvokeAsync(() =>
            {
                if (_filteredView == null) return;

                bool isVisible = false;
                foreach (var visible in _filteredView)
                {
                    if (ReferenceEquals(visible, item))
                    {
                        isVisible = true;
                        break;
                    }
                }

                if (!isVisible)
                {
                    StatusText.Text = addedCount == 1
                        ? "Added 1 file. The new item is hidden by the current filter."
                        : $"Added {addedCount:N0} files. The first new item is hidden by the current filter.";
                    return;
                }

                FileGrid.SelectedItems.Clear();
                FileGrid.SelectedItem = item;
                FileGrid.ScrollIntoView(item);
                FileGrid.Focus();
            }, DispatcherPriority.ContextIdle);
        }

        private void UpdateAnalysisEta(int completed, int total) =>
            AnalysisEtaText.Text = AnalysisEta.Format(completed, total, DateTime.UtcNow - _analysisStartTime);
    }
}
