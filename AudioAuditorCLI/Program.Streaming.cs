using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    internal static bool IsExtractedScanPath(string path)
    {
        string full = Path.GetFullPath(path);
        lock (_tempDirs)
            return _tempDirs.Any(dir => full.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir))
                + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    }

    static async Task<int> RunStreamingAnalyze(string[] args)
    {
        if (ValidateOptionValues(args) is { } invalid) return Error(invalid);
        string? checkpointPath = null, resumePath = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--checkpoint", StringComparison.OrdinalIgnoreCase)) checkpointPath = args[i + 1];
            if (args[i].Equals("--resume", StringComparison.OrdinalIgnoreCase)) resumePath = args[i + 1];
            if (OptionTakesValue(args[i])) i++;
        }
        if (checkpointPath != null && resumePath != null) return Error("Use either --checkpoint or --resume.");
        using var resumed = resumePath == null ? null : new ScanJournal(resumePath);
        var requestedSelection = TrueHdAudio.ScopeSelection;
        var savedSelection = resumed?.Configuration.TrueHdSelection ?? new TrueHdSelection(null, 3);
        if (resumed != null && ((requestedSelection.TrackIndex.HasValue && requestedSelection.TrackIndex != savedSelection.TrackIndex)
            || (requestedSelection.Presentation.HasValue && requestedSelection.Presentation != savedSelection.Presentation)))
            return Error("TrueHD options conflict with the saved checkpoint configuration. Start a new checkpoint for different settings.");
        using var resumedSelection = resumed == null ? null : TrueHdAudio.BeginScope(savedSelection.TrackIndex, savedSelection.Presentation);
        var cf = CommonFlags.Default();
        if (resumed != null) { cf.Recursive = resumed.Configuration.Recursive; cf.Strict = resumed.Configuration.Strict; cf.RipLog = resumed.Configuration.RipLog; }
        var settings = resumed?.Configuration.Settings ?? CreateAnalysisSettingsSnapshot();
        bool json = false, jsonl = false, verbose = false, cosmic = resumed?.Configuration.Cosmic ?? false;
        bool explicitCosmic = false;
        bool openAi = resumed?.Configuration.OpenAi ?? false, resemble = resumed?.Configuration.Resemble ?? false;
        bool explicitOpenAi = false, explicitResemble = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (TryListingOption(args, ref i, ref cf.Listing, out var error) ||
                TryParseOutputFlag(args, ref i, ref cf, out error) || TryParseCommonFlag(args, ref i, ref cf, out error))
            {
                if (error != null) return Error(error);
                continue;
            }
            if (TryParseDefectSensitivity(args, ref i, ref settings, out var defectError))
            {
                if (defectError != null) return Error(defectError);
                continue;
            }
            if (TryApplyAnalysisToggle(args[i], ref settings, out bool enableCosmic))
            {
                cosmic |= enableCosmic; explicitCosmic |= enableCosmic;
                continue;
            }
            switch (args[i].ToLowerInvariant())
            {
                case "--openai": openAi = explicitOpenAi = true; break;
                case "--resemble": resemble = explicitResemble = true; break;
                case "--checkpoint" or "--resume": i++; break;
                case "--json": json = true; break;
                case "--jsonl": jsonl = true; break;
                case "--verbose" or "-v": verbose = true; break;
                case "--cutoff-allow":
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hz) || hz <= 0)
                        return Error("Invalid frequency cutoff allowance.");
                    settings = settings with { FrequencyCutoffAllowEnabled = true, FrequencyCutoffAllowHz = hz };
                    break;
                default: return Error("Unknown or incomplete option: " + args[i]);
            }
        }
        if (json && jsonl) return Error("Use either --json or --jsonl.");
        if (cf.Listing.Validate(verbose, json || jsonl) is { } displayError) return Error(displayError);
        using var machineOutput = json || jsonl ? CheckedStdout.Open() : null;
        if (resumed != null)
        {
            if (cf.Paths.Count != 0) return Error("Resume uses the inputs saved in the checkpoint; omit additional paths.");
            if (settings != resumed.Configuration.Settings || cf.Recursive != resumed.Configuration.Recursive
                || cosmic != resumed.Configuration.Cosmic || cf.RipLog != resumed.Configuration.RipLog)
                return Error("Analysis options conflict with the saved checkpoint configuration. Start a new checkpoint for different settings.");
            if (openAi != resumed.Configuration.OpenAi || resemble != resumed.Configuration.Resemble)
                return Error("Provider options conflict with the saved checkpoint configuration. Start a new checkpoint for different providers.");
            cf.Paths.AddRange(resumed.Configuration.Inputs);
        }
        else if (cf.Paths.Count == 0 && Console.IsInputRedirected && !ReadStdinPaths(cf.Paths))
            return Error("Too many input paths on stdin (maximum 50000).");
        if (cf.Paths.Count == 0) return Error("No input path specified.");
        if (ApplyListingOptions(cf) is { } listingError) return Error(listingError);
        var filterRoots = ResultRoots(cf.Paths, Array.Empty<AudioFileInfo>());
        if (resumed != null && ((openAi && !explicitOpenAi) || (resemble && !explicitResemble)))
            return Error("Repeat the checkpoint's --openai and/or --resemble flags with --resume to authorize new uploads.");
        if (!TryCreateRemoteVerifiers(openAi, resemble, out var verifiers, out string providerError)) return Error(providerError);
        if (cosmic && resumed != null && !explicitCosmic)
        {
            Console.Error.WriteLine("This checkpoint requests COSMIC verification, which uploads recordings and may use credits.");
            if (Console.IsInputRedirected) return Error("Repeat --cosmic with --resume to authorize new uploads.");
            Console.Error.Write("Authorize new COSMIC uploads? [y/N] ");
            if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase)) return 130;
        }
        var files = CollectFiles(cf.Paths, cf.Recursive, out bool discoveryIncomplete, out var sources, allowCue: true);
        if (files.Count == 0) Console.Error.WriteLine("No supported audio files found.");
        string fingerprint = settings.CacheFingerprint + "|cosmic=" + cosmic + "|ripLog=" + cf.RipLog
            // Only once a rule change has happened, so checkpoints written before the field existed still resume.
            + (ScanCacheService.DetectorRulesRevision > 0 ? "|rules=" + ScanCacheService.DetectorRulesRevision : "");
        if (openAi || resemble) fingerprint += "|openai=" + openAi + "|resemble=" + resemble;
        if (checkpointPath != null) ExportService.ValidateDestination(checkpointPath, cf.Paths.Concat(sources).Concat(files));
        using var created = checkpointPath == null ? null : new ScanJournal(checkpointPath, new ScanJournal.Header {
            Inputs = cf.Paths.Select(Path.GetFullPath).ToArray(), Settings = settings, Fingerprint = fingerprint,
            TrueHdSelection = new(requestedSelection.TrackIndex, requestedSelection.Presentation ?? 3),
            Schema = openAi || resemble ? 3 : 2, OpenAi = openAi, Resemble = resemble,
            Cosmic = cosmic, RipLog = cf.RipLog, Strict = cf.Strict, Recursive = cf.Recursive });
        var journal = resumed ?? created;
        var scanHeader = journal?.Configuration ?? ScanHeader(cf, settings, cosmic, openAi, resemble);
        if (!json && !jsonl) RememberScan(scanHeader, cf);
        string? journalPath = resumePath ?? checkpointPath;
        bool managedJournal = resumePath != null && KnownManagedCheckpoint(resumePath);
        if (journalPath != null) TrackCheckpoint(journalPath, scanHeader, managedJournal, false);
        using var recovery = journal == null && files.Count > 0 && !json && !jsonl && AutomaticRecovery(args)
            ? AutomaticCheckpoint.Create(scanHeader) : null;
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            LoadCliCache();
            var channel = Channel.CreateBounded<(AudioFileInfo File, long Length, DateTime Written, bool Reused)>(
                new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.Wait, SingleReader = false });
            var reusedPaths = new ConcurrentDictionary<string, byte>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var ripLogs = new ConcurrentDictionary<string, Lazy<Task<RipLogResult?>>>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            string key = cosmic ? Environment.GetEnvironmentVariable("COSMIC_API_KEY") ?? "" : "";
            if (cosmic && string.IsNullOrWhiteSpace(key)) key = CredentialStore.Load().GetValueOrDefault(CosmicDetectionService.CredentialKey, "");
            var cosmicService = cosmic ? new CosmicDetectionService(() => key) : null;
            using var providerCache = _cliCacheEnabled && (cosmic || verifiers.Count > 0) ? new ScanProviderEvidenceCache() : null;
            string providerFingerprint = settings.CacheFingerprint;
            var outputLock = new object();
            var retained = new List<AudioFileInfo>();
            int processed = 0, failed = 0, reusedCount = 0, emitted = 0;
            bool checksIncomplete = false, failOnMatched = false;
            Exception? failure = null;
            var consumer = Task.Run(async () =>
            {
                try
                {
                    await Parallel.ForEachAsync(channel.Reader.ReadAllAsync(cts.Token), new ParallelOptions {
                        MaxDegreeOfParallelism = cosmic ? 3 : 1, CancellationToken = cts.Token }, async (item, token) =>
                    {
                        var row = item.File;
                        var source = item.Length < 0 ? (AudioFileStamp?)null : new(row.FilePath, item.Length, item.Written);
                        bool reused = item.Reused && source is { } current && current.IsCurrent();
                        if (item.Reused && !reused) MarkChangedProviderSource(row);
                        if (!reused)
                        {
                            var context = new ScanProviderContext(source, providerFingerprint, providerCache);
                            await VerifyRequestedProvidersAsync(row, verifiers, token, context);
                            if (cosmicService != null)
                                await CheckScanProviderAsync(row, context, CosmicDetectionService.DetectorId,
                                    ct => cosmicService.AnalyzeAsync(row.FilePath, row.DurationSeconds, ct), token);
                            if (cf.RipLog && RipLogCheckService.IsAvailable && !string.IsNullOrEmpty(row.FolderPath))
                            {
                                var log = await ripLogs.GetOrAdd(row.FolderPath, folder => new Lazy<Task<RipLogResult?>>(
                                    () => RipLogCheckService.CheckFolderAsync(folder, token))).Value;
                                if (log?.IsParsed == true) row.SetRipLog(log.Score, log.Verdict);
                            }
                        }
                        token.ThrowIfCancellationRequested();
                        lock (outputLock)
                        {
                            if (!reused) journal?.Append(row, item.Length, item.Written, fingerprint);
                            recovery?.Append(row, item.Length, item.Written);
                            processed++;
                            if (!string.IsNullOrEmpty(row.ErrorMessage)) failed++;
                            if (HasIncompleteEvidence(row)) checksIncomplete = true;
                            if (settings.EnableAudioDefects && row.AudioDefects?.Status is not (AudioDefectStatus.NoSuspectedDefects or AudioDefectStatus.SuspectedDefects)) checksIncomplete = true;
                            if (reused) reusedCount++;
                            IEnumerable<AudioFileInfo> expanded = ExpandCliCueRows(row);
                            if (!failOnMatched && cf.FailOn != null)
                            {
                                var rows = expanded.ToArray();
                                failOnMatched = rows.Any(result => MatchesFailOn(result, cf.FailOn));
                                expanded = rows;
                            }
                            foreach (var outputRow in ApplyResultFilters(expanded, cf with { Sort = null }, filterRoots))
                            {
                                emitted++;
                                if (jsonl)
                                    machineOutput!.WriteLine(JsonSerializer.Serialize(new { type = "result", result = CreateJsonResult(outputRow) }, ScanJsonLineOptions));
                                else retained.Add(outputRow);
                            }
                        }
                    });
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
                catch (Exception e) { failure = e; cts.Cancel(); }
            });
            bool stopped = false;
            try
            {
                await Task.Run(() => AnalyzeFiles(files, settings, cf.Threads, !json && !jsonl && CanUseLiveTerminal(), cf.MemoryLimitMb, out stopped,
                    (row, size, written) => channel.Writer.WriteAsync((row, size, written, reusedPaths.TryRemove(row.FilePath, out _)), cts.Token).AsTask().GetAwaiter().GetResult(),
                    cts.Token, source =>
                    {
                        var row = resumed?.Reuse(source, fingerprint);
                        if (row != null) reusedPaths[source.Path] = 0;
                        return row;
                    }, retainResults: false, onStop: () => cts.Cancel()));
            }
            finally { channel.Writer.TryComplete(); await consumer; }
            if (failure != null) throw new IOException("Could not finalize scan output or checkpoint: " + failure.Message, failure);
            bool cancelled = stopped || cts.IsCancellationRequested;
            int exitCode = cancelled ? 130 : cf.Strict && (discoveryIncomplete || failed > 0 || checksIncomplete) ? 2 : files.Count == 0 ? 1
                : failOnMatched ? 3 : 0;
            if (jsonl)
            {
                machineOutput!.WriteLine(JsonSerializer.Serialize(new { type = "summary", total = files.Count, processed, emitted,
                    reused = reusedCount, failed, incomplete = discoveryIncomplete || processed != files.Count || failed > 0 || checksIncomplete, cancelled, exitCode }));
            }
            else if (json) WriteJsonArray(cf.Sort is { } sort ? SortRows(retained, sort).ToList() : retained, machineOutput!);
            else
            {
                PrintScanListing(retained, verbose, cf);
                Console.WriteLine($"Processed {processed}/{files.Count}; reused {reusedCount}; failed {failed}.");
            }
            SaveCliCache();
            bool finished = !cancelled && !discoveryIncomplete && failed == 0 && !checksIncomplete && processed == files.Count;
            recovery?.Finish(finished);
            if (journalPath != null) TrackCheckpoint(journalPath, scanHeader, managedJournal, finished);
            if (!json && !jsonl && !cancelled && _ui.BrowseAfterScan && CanUseLiveTerminal() && retained.Count > 0) RunBrowseCurrent([]);
            return exitCode;
        }
        finally { Console.CancelKeyPress -= cancel; }
    }
}
