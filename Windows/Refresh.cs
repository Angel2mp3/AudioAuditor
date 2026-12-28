using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker
{
    public partial class MainWindow
    {
        // ═══════════════════════════════════════════
        //  Refresh — re-analyze loaded rows in place
        // ═══════════════════════════════════════════
        //
        // Re-runs analysis for the highlighted rows (or every loaded row when none are
        // selected) and copies the results back into the existing AudioFileInfo objects, so
        // favorites, selection, sort and grouping all survive. Used to recover rows that
        // didn't read the first time, or to backfill data after the user adds columns.

        private CancellationTokenSource? _refreshCts;
        private volatile bool _isRefreshing;
        private DispatcherTimer? _refreshStatusTimer;
        internal TimeSpan RefreshStatusDuration { get; set; } = TimeSpan.FromSeconds(5);

        internal void ShowRefreshCompletionStatus(string message)
        {
            _refreshStatusTimer?.Stop();
            int generation = _analysisGeneration, epoch = _scanCompletionEpoch;
            StatusText.Text = message;
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = RefreshStatusDuration };
            _refreshStatusTimer = timer;
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (ReferenceEquals(_refreshStatusTimer, timer) && !_mainWindowClosed && !_isAnalyzing && !_isRefreshing && generation == _analysisGeneration
                    && epoch == _scanCompletionEpoch && StatusText.Text == message)
                    UpdateStatusSummary();
            };
            timer.Start();
        }

        /// <summary>
        /// Backfills only the column(s) for the given just-enabled analysis features across all
        /// loaded rows — re-analyzes each file but copies just those features' fields, leaving the
        /// other columns' values untouched. Called from Settings when a feature flips OFF→ON.
        /// </summary>
        public void RefreshColumnsForFeatures(IReadOnlyCollection<string> featureHeaders)
        {
            if (_files.Count == 0 || _isAnalyzing || _isRefreshing) return;

            // "Rip Log" isn't produced by AnalyzeFile — it comes from cambia per folder, so it gets
            // its own backfill path rather than a re-analysis.
            // One snapshot shared by both consumers — _files was copied twice in this method.
            var snapshot = _files.ToList();

            if (featureHeaders.Contains(AnalysisFeatureFields.RipLog, StringComparer.OrdinalIgnoreCase))
                BackfillRipLogsAsync(snapshot).Observe(nameof(BackfillRipLogsAsync));

            // Feature → property map lives in Core so Avalonia's refresh fills the same fields.
            var fields = AnalysisFeatureFields.For(featureHeaders);
            if (fields.Count == 0) return;

            RefreshFilesAsync(snapshot, fields).Observe(nameof(RefreshFilesAsync));
        }

        /// <summary>
        /// CD Rip Checker scan auto-detect: runs cambia once per distinct folder across the given rows
        /// and stamps the resulting score/verdict onto every file in that folder. No-op unless the
        /// feature is enabled and the cambia binary is available. Safe to call repeatedly (idempotent).
        /// </summary>
        private async Task BackfillRipLogsAsync(IReadOnlyList<AudioFileInfo> files)
        {
            if (!ThemeManager.RipLogCheckEnabled || files.Count == 0) return;
            if (!RipLogCheckService.IsAvailable) return;

            var folders = files.Select(f => f.FolderPath)
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (folders.Count == 0) return;

            Dictionary<string, RipLogResult> map;
            try { map = await Task.Run(() => RipLogCheckService.CheckFoldersAsync(folders)); }
            catch { return; }
            if (map.Count == 0) return;

            // Back on the UI thread (no ConfigureAwait above) — safe to stamp and notify.
            foreach (var f in files)
                if (!string.IsNullOrEmpty(f.FolderPath) && map.TryGetValue(f.FolderPath, out var r))
                    f.SetRipLog(r.Score, r.Verdict);
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileGrid.SelectedItems.Cast<AudioFileInfo>().ToList();
            // Selection scopes the refresh; with nothing selected we refresh everything loaded.
            var scope = selected.Count > 0 ? selected : _files.ToList();
            await RefreshFilesAsync(scope, onlyFields: null);
        }

        /// <summary>
        /// Re-analyzes <paramref name="targets"/> and copies the fresh results into the existing
        /// rows. When <paramref name="onlyFields"/> is non-null only those properties are copied
        /// (used to fill a single newly-enabled column without disturbing the other columns).
        /// </summary>
        internal TimeSpan RefreshFileTimeout { get; set; } = TimeSpan.FromSeconds(120);
        internal sealed record RefreshSummary(int Refreshed, int Failed, int TimedOut, int Skipped, bool Cancelled,
            string[] Failures)
        {
            public override string ToString() => $"Refresh {(Cancelled ? "cancelled" : "finished")}: {Refreshed:N0} refreshed, {Failed:N0} failed, {TimedOut:N0} timed out, {Skipped:N0} skipped.";
        }
        internal RefreshSummary? LastRefreshSummary { get; private set; }

        /// <summary>
        /// The tracks of a CUE image with their own results, read off the UI thread. When that is
        /// cancelled or fails they are still listed, with their own checks marked as not run.
        /// </summary>
        private static async Task<List<AudioFileInfo>> BuildCueTracksAsync(CueSheet sheet, AudioFileInfo parent, HashSet<string> existing,
            AnalysisSettingsSnapshot settings, CancellationToken ct)
        {
            bool useCache = ThemeManager.ScanCacheEnabled;
            try
            {
                return await DecoderWorkers.RunAsync(token => CueVirtualTracks.BuildMeasured(sheet, parent, settings, existing, useCache, token),
                    Math.Max(1, ThemeManager.MaxConcurrency), AudioDefectScanner.ScanTimeBudget(false, true), ct, System.IO.Path.GetExtension(parent.FilePath));
            }
            catch (Exception ex)
            {
                if (ex is not OperationCanceledException && ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex);
                return CueVirtualTracks.Build(sheet, parent, existing);
            }
        }

        private void CancelRefresh_Click(object sender, RoutedEventArgs e) => _refreshCts?.Cancel();

        private async Task RefreshFilesAsync(IReadOnlyList<AudioFileInfo> targets, IReadOnlyCollection<string>? onlyFields)
        {
            if (_isAnalyzing || _isRefreshing)
            {
                StatusText.Text = "A scan or refresh is running. Try again when it finishes.";
                return;
            }
            var files = targets.Distinct(ReferenceEqualityComparer.Instance).Cast<AudioFileInfo>().ToArray();
            if (files.Length == 0) return;
            // CUE tracks have no file of their own: they are measured again from their image, after it.
            var cueImages = files.Where(file => file.IsCueVirtualTrack && string.IsNullOrEmpty(file.ImportedReportPath))
                .GroupBy(CueVirtualTracks.AudioPath, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
            var freshImages = new System.Collections.Concurrent.ConcurrentDictionary<string, AudioFileInfo>(StringComparer.OrdinalIgnoreCase);
            int generation = _analysisGeneration;
            _isRefreshing = true;
            using var cts = new CancellationTokenSource();
            _refreshCts = cts;
            var ct = cts.Token;
            var settings = AnalysisSettingsSnapshot.From(new ThemeManagerSettings());
            string fingerprint = settings.CacheFingerprint;
            var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
            int completed = 0, refreshed = 0, failed = 0, timedOut = 0, skipped = 0;
            AnalysisProgress.Maximum = files.Length;
            AnalysisProgress.Value = 0;
            AnalysisProgressPanel.Visibility = Visibility.Visible;
            CancelRefreshButton.Visibility = Visibility.Visible;
            _refreshStatusTimer?.Stop();
            StatusText.Text = $"Refreshing {files.Length:N0} files...";
            bool Current() => !ct.IsCancellationRequested && !_mainWindowClosed && generation == _analysisGeneration;
            try
            {
                await Parallel.ForEachAsync(files, new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, ThemeManager.MaxConcurrency), CancellationToken = ct
                }, async (file, _) =>
                {
                    if (file.IsCueVirtualTrack && string.IsNullOrEmpty(file.ImportedReportPath)) return;
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        if (file.IsCueVirtualTrack || string.IsNullOrEmpty(file.FilePath))
                        {
                            Interlocked.Increment(ref skipped);
                            return;
                        }
                        if (!string.IsNullOrEmpty(file.ImportedReportPath) && !ReportImportService.CanReadAudio(file, _reportAudioAccess))
                        {
                            await Dispatcher.InvokeAsync(() =>
                            {
                                if (Current() && _sourcePositions.ContainsKey(file))
                                {
                                    file.ImportedAudioUnavailable = true;
                                    file.NotifyAiEvidenceChanged();
                                }
                            });
                            Interlocked.Increment(ref skipped);
                            failures.Enqueue($"{file.FilePath}: source audio is unavailable; saved results were retained.");
                            return;
                        }
                        if (AudioFileStamp.Capture(file.FilePath) is not { } source)
                        {
                            Interlocked.Increment(ref skipped);
                            failures.Enqueue($"{file.FilePath}: source audio is unavailable; previous results were retained.");
                            return;
                        }
                        bool SourceCurrent() => string.Equals(file.FilePath, source.Path, StringComparison.OrdinalIgnoreCase)
                            && source.IsCurrent();
                        void SkipChangedSource()
                        {
                            Interlocked.Increment(ref skipped);
                            failures.Enqueue($"{source.Path}: the recording changed; previous results were retained.");
                        }
                        var timeout = RefreshFileTimeout + AudioDefectScanner.ScanTimeBudget(settings.EnableIntegrityVerification, settings.EnableAudioDefects)
                            - AudioIntegrityService.ScanTimeBudget(false);
                        var fresh = await DecoderWorkers.RunAsync(token => _scanFileAnalyzer != null
                                ? _scanFileAnalyzer(source.Path, settings, token)
                                : AudioAnalyzer.AnalyzeFile(source.Path, settings, token, deferLocalNeuralChecks: true),
                            Math.Max(1, ThemeManager.MaxConcurrency), timeout, ct, System.IO.Path.GetExtension(source.Path));
                        ct.ThrowIfCancellationRequested();
                        if (!SourceCurrent()) { SkipChangedSource(); return; }
                        // Local AI runs on one shared worker; as in the scan, time spent queued for it
                        // must not count against this file's budget. The queued call bounds the run itself.
                        if (fresh.AiEvidenceReport.Evidence.Any(e => e.IsPending && AiEvidencePipeline.IsLocalNeuralRecord(e)))
                            AiEvidencePipeline.CompleteLocalNeural(fresh, await LocalNeuralAnalyzer(source.Path, settings.AiDetectionMode, ct));
                        if (!SourceCurrent()) { SkipChangedSource(); return; }
                        if (!string.IsNullOrWhiteSpace(fresh.ErrorMessage))
                        {
                            Interlocked.Increment(ref failed);
                            failures.Enqueue($"{file.FilePath}: {fresh.ErrorMessage}; previous results were retained.");
                            return;
                        }
                        if (cueImages.ContainsKey(source.Path)) freshImages[source.Path] = fresh;
                        bool applied = false;
                        bool changed = false;
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (!Current() || !_sourcePositions.ContainsKey(file)) return;
                            if (!SourceCurrent()) { changed = true; return; }
                            file.ImportedAudioUnavailable = false;
                            file.CopyAnalysisFrom(fresh, onlyFields);
                            applied = true;
                        }, DispatcherPriority.Background);
                        if (changed) { SkipChangedSource(); return; }
                        if (!applied) { Interlocked.Increment(ref skipped); return; }
                        Interlocked.Increment(ref refreshed);
                        if (ThemeManager.ScanCacheEnabled && source.IsCurrent()
                            && string.Equals(fresh.FilePath, source.Path, StringComparison.OrdinalIgnoreCase))
                        {
                            try { ScanCacheService.Set(fresh, fingerprint, source.Length, source.LastWriteUtc); }
                            catch (Exception ex) { if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex); }
                            CheckpointScanCacheIfDue();
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        Interlocked.Increment(ref timedOut);
                        failures.Enqueue($"{file.FilePath}: timed out; previous results were retained.");
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failed);
                        failures.Enqueue($"{file.FilePath}: {ex.Message}; previous results were retained.");
                    }
                    finally
                    {
                        int count = Interlocked.Increment(ref completed);
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (Current() && !_isAnalyzing) AnalysisProgress.Value = Math.Min(count, files.Length);
                        }, DispatcherPriority.Background);
                    }
                });
                foreach (var (imagePath, rows) in cueImages)
                {
                    string? problem = null;
                    try
                    {
                        if (AudioFileStamp.Capture(imagePath) is not { } source) problem = "source audio is unavailable";
                        else
                        {
                            var fresh = await DecoderWorkers.RunAsync(token =>
                                {
                                    var image = freshImages.TryGetValue(imagePath, out var done) ? done
                                        : _scanFileAnalyzer != null ? _scanFileAnalyzer(imagePath, settings, token)
                                        : AudioAnalyzer.AnalyzeFile(imagePath, settings, token, deferLocalNeuralChecks: true);
                                    return string.IsNullOrWhiteSpace(image.ErrorMessage)
                                        ? CueVirtualTracks.Remeasure(rows, image, settings, ThemeManager.ScanCacheEnabled, token, rereadSheet: onlyFields == null)
                                        : throw new System.IO.InvalidDataException(image.ErrorMessage);
                                }, Math.Max(1, ThemeManager.MaxConcurrency),
                                RefreshFileTimeout + AudioDefectScanner.ScanTimeBudget(settings.EnableIntegrityVerification, true), ct, System.IO.Path.GetExtension(imagePath));
                            if (!Current()) return;
                            if (!source.IsCurrent()) problem = "the recording changed";
                            else
                            {
                                var byId = fresh.ToDictionary(track => track.FilePath, StringComparer.OrdinalIgnoreCase);
                                int unread = 0;
                                foreach (var row in rows)
                                {
                                    if (!_sourcePositions.ContainsKey(row)) { skipped++; continue; }
                                    if (!byId.TryGetValue(row.FilePath, out var track)) { unread++; continue; }
                                    CueVirtualTracks.UpdateFrom(row, track, onlyFields);
                                    refreshed++;
                                }
                                failed += unread;
                                if (unread > 0) failures.Enqueue($"{imagePath}: {DisplayText.Count(unread, "CUE track")} could not be read; previous results were retained.");
                            }
                        }
                        if (problem != null) skipped += rows.Length;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { timedOut += rows.Length; problem = "timed out"; }
                    catch (Exception ex) when (ex is not OperationCanceledException) { failed += rows.Length; problem = ex.Message; }
                    if (problem != null) failures.Enqueue($"{imagePath}: {problem}; previous results were retained.");
                    completed += rows.Length;
                    if (Current() && !_isAnalyzing) AnalysisProgress.Value = Math.Min(completed, files.Length);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                // A cancelled operation still owns its successful updates and their cache writes.
                if (refreshed > 0 && ThemeManager.ScanCacheEnabled)
                {
                    try
                    {
                        var error = await Task.Run(() => ScanCacheService.SaveToDisk());
                        if (error != null) throw error;
                    }
                    catch (Exception ex) { if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex); }
                }
                _isRefreshing = false;
                if (ReferenceEquals(_refreshCts, cts)) _refreshCts = null;
                if (!_mainWindowClosed && generation == _analysisGeneration && !_isAnalyzing)
                {
                    AnalysisProgressPanel.Visibility = Visibility.Collapsed;
                    CancelRefreshButton.Visibility = Visibility.Collapsed;
                    LastRefreshSummary = new(refreshed, failed, timedOut,
                        Math.Max(skipped, files.Length - refreshed - failed - timedOut), ct.IsCancellationRequested, failures.ToArray());
                    UpdateFileFilter();
                    UpdateStatusSummary();
                    ShowRefreshCompletionStatus(LastRefreshSummary.ToString());
                    if (refreshed > 0) SaveSessionState();
                }
            }
        }
    }
}
