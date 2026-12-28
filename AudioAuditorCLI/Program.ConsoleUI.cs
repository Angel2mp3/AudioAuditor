using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;
using AudioQualityChecker.Abstractions;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI
{
    partial class Program
    {        // ═══════════════════════════════════════════
        //  Helpers
        // ═══════════════════════════════════════════

        private static readonly List<CueSheet> _cliCueSheets = new();

        static IEnumerable<AudioFileInfo> ExpandCliCueRows(AudioFileInfo parent)
        {
            yield return parent;
            foreach (var track in _cliCueRows.TryGetValue(parent, out var measured) ? measured
                : BuildCliCueRows(parent, (sheet, seen) => CueVirtualTracks.Build(sheet, parent, seen)))
                yield return track;
        }

        // Rows are expanded more than once per command (filters, --fail-on, output), but measured only here.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AudioFileInfo, List<AudioFileInfo>> _cliCueRows = new();

        static void MeasureCliCueRows(AudioFileInfo parent, IAnalysisSettings settings, int concurrency, CancellationToken token)
        {
            if (!_cliCueSheets.Any(sheet => sheet.ReferencesAudioFile(parent.FilePath))) return;
            try
            {
                _cliCueRows.AddOrUpdate(parent, DecoderWorkers.RunAsync(
                    ct => BuildCliCueRows(parent, (sheet, seen) => CueVirtualTracks.BuildMeasured(sheet, parent, settings, seen, _cliCacheEnabled, ct)),
                    concurrency, AudioDefectScanner.ScanTimeBudget(false, true), token, Path.GetExtension(parent.FilePath)).GetAwaiter().GetResult());
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { /* Timed out: the tracks are listed as not checked. */ }
        }

        static List<AudioFileInfo> BuildCliCueRows(AudioFileInfo parent, Func<CueSheet, ICollection<string>, List<AudioFileInfo>> build)
        {
            var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) { parent.FilePath };
            var rows = new List<AudioFileInfo>();
            foreach (var sheet in _cliCueSheets.Where(s => s.ReferencesAudioFile(parent.FilePath)))
                rows.AddRange(build(sheet, seen).Where(track => seen.Add(track.FilePath)));
            return rows;
        }

        static List<string> CollectFiles(List<string> paths, bool recursive)
            => CollectFiles(paths, recursive, out _);

        static List<string> CollectFiles(List<string> paths, bool recursive, out bool incomplete)
            => CollectFiles(paths, recursive, out incomplete, out _);

        static int NoWritableAudio(List<string> paths, bool incomplete)
        {
            Error("No writable audio files found.");
            return incomplete && paths.Any(Directory.Exists) ? 2 : 1;
        }

        static List<string> CollectFiles(List<string> paths, bool recursive, out bool incomplete, out List<string> inputFiles, bool allowArchives = true, bool allowCue = false, bool writing = true)
        {
            _cliCueSheets.Clear();
            var files = new List<string>();
            var sources = new List<string>();
            bool failed = false;
            var directories = new Stack<string>();
            var visited = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var expandedSources = new HashSet<string>(visited.Comparer);
            var archiveBatch = new FileSourceExpander.ArchiveExtractionBatch();

            void Warn(string path, string reason)
            {
                failed = true;
                Console.Error.WriteLine($"Warning: Skipped {TerminalFrame.HumanText(path)}: {TerminalFrame.HumanText(reason)}");
            }

            void AddFile(string path, bool explicitInput, int depth = 0)
            {
                string ext = Path.GetExtension(path);
                if (SupportedFormats.PlaylistExtensions.Contains(ext))
                {
                    if (!expandedSources.Add(path)) return;
                    if (depth >= 16) { Warn(path, "playlist nesting is too deep"); return; }
                    sources.Add(path);
                    foreach (string entry in FileSourceExpander.ExpandPlaylists(new[] { path }, CancellationToken.None, (failedPath, error) => Warn(failedPath, error.Message), _playlistAccess))
                    {
                        if (!_playlistAccess.Allows(path, entry)) { Warn(entry, "playlist network access is disabled or not approved"); continue; }
                        if (Directory.Exists(entry)) directories.Push(entry);
                        else if (File.Exists(entry)) AddFile(entry, explicitInput: true, depth + 1);
                        else Warn(entry, "playlist entry not found");
                    }
                    return;
                }
                if (ext.Equals(".cue", StringComparison.OrdinalIgnoreCase))
                {
                    if (!allowCue) { if (explicitInput) Warn(path, writing ? "virtual CUE tracks are not writable targets" : "CUE sheets are not supported here; give the audio file or its folder"); return; }
                    if (!expandedSources.Add(path)) return;
                    sources.Add(path);
                    if (new FileInfo(path).Length > 8L * 1024 * 1024) { Warn(path, "cue sheet exceeds 8 MiB"); return; }
                    var sheet = CueSheetParser.Parse(path);
                    if (sheet == null || string.IsNullOrWhiteSpace(sheet.AudioFilePath)) { Warn(path, "invalid or missing CUE source audio"); return; }
                    _cliCueSheets.Add(sheet);
                    foreach (string source in sheet.AudioFilePaths) AddFile(source, explicitInput: true, depth + 1);
                    return;
                }
                if (!allowArchives && ArchiveExtensions.Contains(ext)) { Warn(path, writing ? "archives are not writable targets" : "archives are not supported here; extract the files first"); return; }
                if (!allowArchives && IsExtractedScanPath(path)) { Warn(path, "temporary archive entries are not writable targets"); return; }
                if (SupportedExtensions.Contains(ext) || ArchiveExtensions.Contains(ext)) sources.Add(path);
                if (SupportedExtensions.Contains(ext)) files.Add(path);
                else if (ArchiveExtensions.Contains(ext))
                {
                    if (!expandedSources.Add(path)) return;
                    var extracted = ExtractAudioFromArchiveBatch(path, archiveBatch, Warn);
                    files.AddRange(extracted);
                    if (extracted.Count == 0) failed = true;
                }
                else if (explicitInput) Warn(path, "unsupported file type");
            }

            foreach (var path in paths)
            {
                try
                {
                    string fullPath = Path.GetFullPath(path);
                    if (File.Exists(fullPath))
                        AddFile(fullPath, explicitInput: true);
                    else if (Directory.Exists(fullPath))
                        directories.Push(fullPath);
                    else
                        Warn(fullPath, "path not found or inaccessible");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    Warn(path, ex.Message);
                }
            }

            while (directories.TryPop(out var directory))
            {
                if (_commandInterrupted) throw new OperationCanceledException();
                try
                {
                    // Walk the target once, including junctions that point back to an ancestor.
                    directory = new DirectoryInfo(directory).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? directory;
                    if (!visited.Add(directory)) continue;
                    foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                    {
                        try
                        {
                            var attributes = File.GetAttributes(entry);
                            if ((attributes & FileAttributes.Directory) == 0) AddFile(entry, explicitInput: false);
                            else if (recursive)
                                directories.Push(entry);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            Warn(entry, ex.Message);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Warn(directory, ex.Message);
                }
            }

            incomplete = failed;
            inputFiles = sources;
            return files.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToList();
        }

        static bool ReadStdinPaths(List<string> paths)
        {
            const int MaxStdinPaths = 50_000;
            string? line;
            while ((line = Console.ReadLine()) != null)
            {
                line = line.Trim().Trim('"');
                if (string.IsNullOrEmpty(line)) continue;
                if (paths.Count == MaxStdinPaths) return false;
                paths.Add(line);
            }
            return true;
        }

        /// <summary>2 when --strict and something was skipped or failed, else 3 when a row matches --fail-on, else 0.</summary>
        static int ScanExitCode(bool strict, bool discoveryIncomplete, IReadOnlyCollection<AudioFileInfo> results, string[]? failOn = null) =>
            strict && (discoveryIncomplete || results.Any(r => !string.IsNullOrEmpty(r.ErrorMessage)) || HasIncompleteEvidence(results)) ? 2
            : failOn != null && results.SelectMany(ExpandCliCueRows).Any(r => MatchesFailOn(r, failOn)) ? 3 : 0;

        static volatile bool _commandInterrupted;

        /// <summary>
        /// Keeps the prompt open when Ctrl+C arrives before a command has set up its own cancellation, such as while
        /// files are still being collected. A second Ctrl+C closes the program if the command does not handle it.
        /// </summary>
        private sealed class PromptInterruptGuard : IDisposable
        {
            public PromptInterruptGuard()
            {
                _commandInterrupted = false;
                Console.CancelKeyPress += Interrupt;
            }

            private static void Interrupt(object? sender, ConsoleCancelEventArgs e)
            {
                if (_commandInterrupted) return;
                _commandInterrupted = true;
                e.Cancel = true;
            }

            public void Dispose()
            {
                Console.CancelKeyPress -= Interrupt;
                _commandInterrupted = false;
            }
        }

        private sealed class CommandCancellation : IDisposable
        {
            private readonly CancellationTokenSource _source = new();
            public CancellationToken Token => _source.Token;

            public CommandCancellation() => Console.CancelKeyPress += Cancel;

            private void Cancel(object? sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                try { _source.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            public void Dispose()
            {
                Console.CancelKeyPress -= Cancel;
                _source.Dispose();
            }
        }

        static List<string> ExtractAudioFromArchive(string archivePath)
            => ExtractAudioFromArchiveBatch(archivePath, new FileSourceExpander.ArchiveExtractionBatch());

        static List<string> ExtractAudioFromArchiveBatch(string archivePath, FileSourceExpander.ArchiveExtractionBatch batch,
            Action<string, string>? warn = null)
        {
            var result = FileSourceExpander.ExtractAudioFromArchives(new[] { archivePath }, tempDir =>
            {
                lock (_tempDirs)
                    _tempDirs.Add(tempDir);
            }, CancellationToken.None, (path, error) => warn?.Invoke(path, error.Message), batch);
            // stdout belongs to the result format, including --json and piped output.
            if (result.Count > 0)
                Console.Error.WriteLine($"Extracted {result.Count:N0} audio {Noun(result.Count, "file")} from {TerminalFrame.HumanText(Path.GetFileName(archivePath))}");
            else
                Console.Error.WriteLine($"Warning: No supported audio files extracted from {TerminalFrame.HumanText(Path.GetFileName(archivePath))}.");
            return result;
        }

        static AnalysisSettingsSnapshot CreateAnalysisSettingsSnapshot()
            => _profileSnapshot ?? CreateBaseAnalysisSettingsSnapshot();

        static AnalysisSettingsSnapshot CreateBaseAnalysisSettingsSnapshot()
        {
            var baseline = AnalysisSettingsSnapshot.From(AudioAnalyzer.ActiveSettings);
            if (_guiOptions != null && !_guiAnalysisSettingsIgnored)
                baseline = SharedAnalysisPreferences.ApplyTo(baseline, _guiOptions);
            return baseline with
            {
                EnableAudioDefects = AudioDefectPreferences.Enabled,
                AudioDefectSensitivity = AudioDefectPreferences.Sensitivity
            };
        }

        private static readonly AnalysisWorkGate DecoderWorkers = new();

        private static long _memoryCheckTick = long.MinValue;
        private static bool _memoryOver;

        /// <summary>
        /// The --memory gate. Throttled to one query per 400 ms and disposed, like the desktop
        /// gate: reading a process's working set enumerates every process on Windows (~3 ms) and
        /// used to run once per file. Still Process.WorkingSet64, so the limit means the same
        /// thing in every build.
        /// </summary>
        internal static bool OverMemoryLimit(int limitMb)
        {
            if (limitMb <= 0) return false;
            long now = Environment.TickCount64;
            if (now - Volatile.Read(ref _memoryCheckTick) < 400) return Volatile.Read(ref _memoryOver);
            Volatile.Write(ref _memoryCheckTick, now);
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            bool over = process.WorkingSet64 > limitMb * 1024L * 1024;
            Volatile.Write(ref _memoryOver, over);
            return over;
        }

        static AudioFileInfo AnalyzeFileWithTimeout(string filePath, IAnalysisSettings settings, CancellationToken ct,
            out bool completed, int physicalConcurrency = 1)
        {
            completed = false;
            try
            {
                var result = DecoderWorkers.RunAsync(
                        token => AudioAnalyzer.AnalyzeFile(filePath, settings, token, deferLocalNeuralChecks: true),
                        physicalConcurrency, AudioDefectScanner.ScanTimeBudget(settings.EnableIntegrityVerification, settings.EnableAudioDefects),
                        ct, Path.GetExtension(filePath))
                    .GetAwaiter().GetResult();
                completed = true;
                // The local detector pack is one serialized worker process. Run it outside the
                // per-file budget, as the desktop scan does, so files queued behind it are not
                // reported as timed out; AnalyzeQueuedAsync bounds the run itself once it starts.
                if (result.AiEvidenceReport.Evidence.Any(e => e.IsPending && AiEvidencePipeline.IsLocalNeuralRecord(e)))
                    AiEvidencePipeline.CompleteLocalNeural(result, LocalNeuralDetectorPackService
                        .AnalyzeQueuedAsync(filePath, settings.AiDetectionMode, 0, ct).GetAwaiter().GetResult());
                return result;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return CreateAnalysisTimeout(filePath);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return CreateAnalysisError(filePath, $"Failed to open or analyze: {ex.Message}");
            }
        }

        static AudioFileInfo CreateAnalysisTimeout(string filePath)
        {
            var result = CreateAnalysisError(filePath, "Analysis timed out");
            result.AiEvidenceReport.Add(new AiEvidenceRecord
            {
                DetectorId = "analysis",
                Kind = AiEvidenceKind.EmbeddedWatermark,
                Strength = AiEvidenceStrength.Authoritative,
                Outcome = AiEvidenceOutcome.TimedOut,
                Signal = "AI detector scan",
                CheckedAtUtc = DateTime.UtcNow,
                Details = new List<string> { "Analysis exceeded the per-file time limit." }
            });
            return result;
        }

        /// <summary>
        /// Whether a redirected scan prints a progress line now: on crossing the next 10% step,
        /// after 5 s without one (a slow file still shows signs of life), and always for the last file.
        /// </summary>
        /// <summary>Longest gap between redirected progress lines on a slow scan, to show it is still running.</summary>
        const long RedirectedProgressIntervalMs = 30_000;

        static bool ShouldPrintRedirectedProgress(int completed, int total, int lastPrintedPct, long lastPrintTick, long nowTick)
        {
            if (total <= 0 || completed >= total) return true;
            int pct = completed * 100 / total;
            return pct / 10 > lastPrintedPct / 10 || nowTick - lastPrintTick >= RedirectedProgressIntervalMs;
        }

        static AudioFileInfo CreateAnalysisError(string filePath, string message)
        {
            return new AudioFileInfo
            {
                FilePath = filePath,
                FileName = Path.GetFileName(filePath),
                FolderPath = Path.GetDirectoryName(filePath) ?? "",
                Extension = Path.GetExtension(filePath).ToLowerInvariant(),
                Status = AudioStatus.Unknown,
                ErrorMessage = message
            };
        }

        static List<AudioFileInfo> AnalyzeFiles(List<string> files, IAnalysisSettings settings, int threads, bool showProgress, int memoryLimitMb, out bool userStopped,
            Action<AudioFileInfo, long, DateTime>? onCompleted = null, CancellationToken cancellationToken = default,
            Func<AudioFileStamp, AudioFileInfo?>? completedResult = null, bool retainResults = true, Action? onStop = null)
        {
            var analysisSettings = AnalysisSettingsSnapshot.From(settings);
            // Built once per batch: CacheFingerprint is recomputed on every read.
            string cacheFingerprint = analysisSettings.CacheFingerprint;
            var results = new ConcurrentBag<AudioFileInfo>();
            int completed = 0;
            var rng = new Random();
            // Tracks timestamps (TickCount64) of each file completion for rolling ETA
            var completionTimes = new System.Collections.Concurrent.ConcurrentQueue<long>();

            // Show a random tip ~30% of the time (suppressed by --no-tips or --no-fun)
            if (showProgress && !_noTips && !_noFun && !Console.IsOutputRedirected && rng.NextDouble() < 0.3)
            {
                SetColor(ConsoleColor.DarkGray);
                Console.WriteLine($"  {WithProgramName(Tips[rng.Next(Tips.Length)])}  (--no-tips to disable)");
                ResetColor();
            }

            // Pause/cancel primitives
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var animCts = new CancellationTokenSource(); // separate lifetime: keeps anim alive during drain
            using var pauseEvent = new System.Threading.ManualResetEventSlim(true); // set = running
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
                pauseEvent.Set();
            };
            Console.CancelKeyPress += cancelHandler;
            if (_commandInterrupted) cts.Cancel();
            bool isPaused = false;
            int helpVisible = 0;
            object consoleLock = new();
            var startTime = DateTime.Now;

            // ANSI support: used for two-line display and colour — WT, TERM set, or a Windows
            // console that accepted virtual terminal processing
            bool useAnsi = showProgress && !Console.IsOutputRedirected && !_noColor && (
                Environment.GetEnvironmentVariable("WT_SESSION") != null ||
                Environment.GetEnvironmentVariable("TERM") != null ||
                _windowsVirtualTerminal);

            // Static help line — printed once, never redrawn (replaces per-tick "p=pause q=stop" spam)
            if (showProgress && !Console.IsOutputRedirected)
            {
                SetColor(ConsoleColor.DarkGray);
                Console.WriteLine(ShortFooter(OutputWidth(), "scan.help", $"{KeyBindings.Hint("scan.pause")} pause", KeyBindings.Hint("scan.stop") + " stop"));
                ResetColor();
                try { Console.CursorVisible = false; } catch { }
            }

            // Input task — single-key commands, no Enter required. The keys come from KeyBindings
            // (defaults: p pause/resume, r resume, s or q stop).
            Task? inputTask = null;
            if (showProgress && !Console.IsInputRedirected && !Console.IsOutputRedirected)
            {
                inputTask = Task.Run(() =>
                {
                    while (!cts.IsCancellationRequested)
                    {
                        if (!Console.KeyAvailable) { Thread.Sleep(30); continue; }
                        var ki = Console.ReadKey(intercept: true);
                        if (KeyBindings.Is(ki, "scan.help"))
                        {
                            Volatile.Write(ref helpVisible, Volatile.Read(ref helpVisible) == 0 ? 1 : 0);
                            if (!useAnsi) lock (consoleLock) Console.WriteLine(ContextHelpText(KeyBindings.Scan));
                            continue;
                        }
                        if (Volatile.Read(ref helpVisible) != 0 && ki.Key is ConsoleKey.Escape or ConsoleKey.Enter)
                        { Volatile.Write(ref helpVisible, 0); continue; }
                        switch (KeyBindings.Resolve(ki, KeyBindings.Scan))
                        {
                            case "scan.pause":
                                isPaused = !isPaused;
                                if (isPaused) pauseEvent.Reset();
                                else pauseEvent.Set();
                                break;
                            case "scan.resume":
                                isPaused = false;
                                pauseEvent.Set();
                                break;
                            case "scan.stop":
                                cts.Cancel();
                                onStop?.Invoke();
                                pauseEvent.Set(); // unblock any waiting workers
                                break;
                        }
                    }
                });
            }

            // Animation task — redraws the status block under the scan's output every 100 ms. The block is
            // erased by moving up as many rows as it last took, so no absolute cursor position is ever read
            // (on Linux/macOS reading one asks the terminal and races the key-reader thread).
            Task? animTask = null;
            var lastFrame = new List<string>();
            int failedCount = 0;
            int realCount = 0, fakeCount = 0, unknownCount = 0, corruptCount = 0, optimizedCount = 0, aiCount = 0, clipCount = 0;
            var inFlight = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
            var liveLines = new ConcurrentQueue<string>();
            bool streamFlagged = useAnsi && !_noAutoScroll;
            using var terminalProgress = new TerminalProgress(showProgress && AnsiSupported()
                && TerminalSupportsProgress(Environment.GetEnvironmentVariable));
            int lastRedirectedProgress = 0, lastRedirectedPct = 0;
            long lastRedirectedTick = Environment.TickCount64;
            if (showProgress && !Console.IsOutputRedirected)
            {
                animTask = Task.Run(async () =>
                {
                    var animRng = new Random();
                    int tickCount = 0;
                    int wordIdx = animRng.Next(ScanningWords.Length);
                    long wordChangeTick = Environment.TickCount64;
                    long nextWordDelay = 15000 + animRng.Next(10000); // 15–25 s between words
                    string cachedEta = "";
                    double cachedRate = 0;
                    long etaCalcTick = 0;
                    int smoothedRemainSec = -1;
                    bool firstDraw = true;
                    int snapOnPause = -1;
                    int lastMilestone = -1;

                    // Shimmy state — letter-by-letter morph between consecutive words
                    string shimmyFrom = ScanningWords[wordIdx];
                    string shimmyTo   = ScanningWords[wordIdx];
                    int    shimmyPos  = int.MaxValue;   // MaxValue = shimmy complete
                    long   shimmyTickMs = Environment.TickCount64;
                    const int ShimmyLetterMs = 120;     // ms per letter step (~8 letters/sec)

                    while (!animCts.Token.IsCancellationRequested)
                    {
                        int snap = Volatile.Read(ref completed);
                        int total = files.Count;
                        long now = Environment.TickCount64;
                        bool paused = isPaused;
                        bool stopping = cts.Token.IsCancellationRequested;

                        // Kick off a new shimmy every 9–13 s — freeze when paused or stopping
                        if (!_noFun && !_noAnimation && !paused && !stopping && now - wordChangeTick > nextWordDelay
                            && shimmyPos >= Math.Max(shimmyFrom.Length, shimmyTo.Length))
                        {
                            int nextIdx = (wordIdx + 1) % ScanningWords.Length;
                            shimmyFrom   = ScanningWords[wordIdx];
                            shimmyTo     = ScanningWords[nextIdx];
                            shimmyPos    = 0;
                            shimmyTickMs = now;
                            wordIdx      = nextIdx;
                            wordChangeTick = now;
                            nextWordDelay  = 15000 + animRng.Next(10000);
                        }

                        // Advance shimmy position based on elapsed time
                        int maxLen = Math.Max(shimmyFrom.Length, shimmyTo.Length);
                        if (shimmyPos <= maxLen
                            && now - shimmyTickMs >= ShimmyLetterMs)
                        {
                            int steps = Math.Min(1, (int)((now - shimmyTickMs) / ShimmyLetterMs));
                            shimmyPos    += steps;
                            shimmyTickMs += steps * ShimmyLetterMs;
                        }

                        // Build current display word: chars 0..shimmyPos from 'to', rest from 'from'
                        string currentWord;
                        if (!_noFun && !_noAnimation && shimmyPos <= maxLen)
                        {
                            var sb = new System.Text.StringBuilder(maxLen);
                            for (int ci = 0; ci < maxLen; ci++)
                            {
                                if (ci < shimmyPos)
                                    sb.Append(ci < shimmyTo.Length ? shimmyTo[ci] : ' ');
                                else
                                    sb.Append(ci < shimmyFrom.Length ? shimmyFrom[ci] : ' ');
                            }
                            currentWord = sb.ToString().TrimEnd();
                        }
                        else
                        {
                            currentWord = ScanningWords[wordIdx];
                        }

                        // Star frame: one step per 250 ms (a 2 s cycle) whatever the redraw rate
                        string star = _noAnimation || _noFun ? "*" : StarFrames[(int)(now / 250 % StarFrames.Length)];
                        tickCount++;

                        // ETA — rolling 30s window + exponential smoothing (frozen when paused or stopping)
                        // The rate is always shown; the ETA text only with --eta (etaPart below).
                        if (!paused && !stopping && snap > 0 && snap < total && (now - etaCalcTick > 1000 || etaCalcTick == 0))
                        {
                            long oldest = 0;
                            while (completionTimes.TryPeek(out oldest) && now - oldest > 30000)
                                completionTimes.TryDequeue(out _);

                            double rate = 0;
                            int windowCount = completionTimes.Count;
                            if (windowCount >= 3 && completionTimes.TryPeek(out oldest))
                            {
                                long windowSpanMs = now - oldest;
                                if (windowSpanMs > 0)
                                    rate = windowCount / (double)windowSpanMs;
                            }
                            if (rate <= 0)
                            {
                                double elapsedMs = (DateTime.Now - startTime).TotalMilliseconds;
                                if (elapsedMs > 0) rate = snap / elapsedMs;
                            }
                            cachedRate = rate * 1000;
                            if (rate > 0)
                            {
                                int rawRemain = (int)((total - snap) / rate / 1000.0);
                                smoothedRemainSec = smoothedRemainSec < 0
                                    ? rawRemain
                                    : (int)(smoothedRemainSec * 0.75 + rawRemain * 0.25);
                                cachedEta = smoothedRemainSec < 10 ? "  ETA <10s"
                                          : smoothedRemainSec < 60 ? $"  ETA {smoothedRemainSec}s"
                                          : $"  ETA {smoothedRemainSec / 60}m {smoothedRemainSec % 60:D2}s";
                            }
                            etaCalcTick = now;
                        }
                        if (snap == 0 || snap >= total) { cachedEta = ""; smoothedRemainSec = -1; }

                        try
                        {
                            int width = Math.Max(40, Console.WindowWidth - 2);
                            int pct = total > 0 ? snap * 100 / total : 0;
                            terminalProgress.Report(
                                Volatile.Read(ref failedCount) > 0 ? TerminalProgressState.Error
                                : paused || stopping ? TerminalProgressState.Warning
                                : TerminalProgressState.Normal, pct);
                            string etaPart = _noEta ? "" : cachedEta;

                            // Track drain state: how many files were in-flight when pause was pressed
                            if (!paused) snapOnPause = -1;
                            else if (snapOnPause < 0) snapOnPause = snap;

                            // Hide scanning word when paused or stopping — fewer distractions
                            string wordPart = (!_noFun && !_noAnimation && !paused && !stopping) ? $"  {currentWord}..." : "";

                            // Status suffix reflects exact state
                            string pauseSuffix;
                            if (stopping)
                                pauseSuffix = "   [STOPPING...]";
                            else if (paused)
                            {
                                bool draining = snap > snapOnPause;
                                if (draining) snapOnPause = snap; // advance marker as more files complete
                                pauseSuffix = draining ? "   [FINISHING IN-FLIGHT...]" : "   [PAUSED]";
                            }
                            else
                                pauseSuffix = "";

                            string line1Content = $" [{snap}/{total}] {pct}%{etaPart}{wordPart}{pauseSuffix}";
                            if (line1Content.Length > width - 3) line1Content = line1Content[..(width - 3)];
                            string line1Padded = line1Content.PadRight(width - 3); // the non-ANSI fallback line

                            if (_noAutoScroll && Volatile.Read(ref helpVisible) == 0)
                            {
                                if (lastFrame.Count > 0)
                                {
                                    lock (consoleLock) TerminalFrame.Write(TerminalFrame.EraseUp(TerminalFrame.RowsOccupied(lastFrame, Math.Max(20, Console.WindowWidth))));
                                    lastFrame.Clear();
                                }
                                // No cursor moves, so the terminal never snaps back to the bottom: progress goes to the
                                // tab title, the terminal's own progress ring, and a line per 10% step.
                                try { Console.Title = $"AudioAuditorCLI - {snap}/{total} ({pct}%)"; } catch { }
                                int milestone = pct / 10;
                                if (milestone > lastMilestone || firstDraw)
                                {
                                    lastMilestone = milestone;
                                    firstDraw = false;
                                    lock (consoleLock) Console.WriteLine($"  [{snap}/{total}] {pct}%");
                                }
                            }
                            else if (useAnsi)
                            {
                                int windowWidth = Math.Max(20, Console.WindowWidth);
                                int windowHeight;
                                try { windowHeight = Console.WindowHeight; } catch { windowHeight = 24; }
                                var running = inFlight.Select(kv => (Path.GetFileName(kv.Key), (now - kv.Value) / 1000.0)).ToList();
                                var state = new ScanStatusState(snap, total, star, (!_noFun && !_noAnimation && !paused && !stopping) ? currentWord : "",
                                    etaPart, cachedRate, pauseSuffix, paused, stopping,
                                    Volatile.Read(ref realCount), Volatile.Read(ref fakeCount), Volatile.Read(ref unknownCount),
                                    Volatile.Read(ref corruptCount), Volatile.Read(ref optimizedCount), Volatile.Read(ref aiCount),
                                    Volatile.Read(ref clipCount), Volatile.Read(ref failedCount), running);
                                var lines = ScanStatusView.Render(state, windowWidth, windowHeight, PaintRole);
                                if (_ui.Progress == "minimal") lines = lines.Take(1).ToList();
                                if (_ui.Progress == "detailed") lines.Add(Symbols($"  {inFlight.Count} active · {Math.Max(0, total - snap - inFlight.Count)} queued"));
                                if (Volatile.Read(ref helpVisible) != 0)
                                    lines = ContextHelpText(KeyBindings.Scan, "Scan continues. Enter / Esc: close help").Split('\n')
                                        .Where(s => s.Length > 0).Take(Math.Max(1, windowHeight - 3)).ToList();
                                lock (consoleLock)
                                {
                                    // Erase the old block, print files flagged since the last frame above where it was,
                                    // then draw the block again: one write, so the terminal never shows half a frame.
                                    var frame = new System.Text.StringBuilder(TerminalFrame.EraseUp(TerminalFrame.RowsOccupied(lastFrame, windowWidth)));
                                    while (liveLines.TryDequeue(out var live)) frame.Append(TerminalFrame.Clip(live, windowWidth - 1)).Append('\n');
                                    frame.Append(string.Join('\n', lines));
                                    TerminalFrame.Write(frame.ToString());
                                    lastFrame = lines;
                                }
                            }
                            else
                            {
                                // Non-ANSI fallback: single overwrite line
                                Console.Write($"\r  {star}{line1Padded}");
                            }
                        }
                        catch { }

                        try { await Task.Delay(useAnsi && !_noAutoScroll ? 100 : 250, animCts.Token); }
                        catch (OperationCanceledException) { break; }
                    }
                });
            }

            // Analysis — Parallel.ForEach with NoBuffering partitioner for dynamic work-stealing.
            // File analysis uses dedicated threads so decoder hangs do not starve the ThreadPool.
            userStopped = false;
            AudioAnalyzer.PauseEvent = pauseEvent;
            try
            {
                var partitioner = System.Collections.Concurrent.Partitioner.Create(
                    files, System.Collections.Concurrent.EnumerablePartitionerOptions.NoBuffering);
                int physicalConcurrency = threads > 0 ? threads : Environment.ProcessorCount;

                Parallel.ForEach(partitioner,
                    new ParallelOptions { MaxDegreeOfParallelism = physicalConcurrency, CancellationToken = cts.Token },
                    filePath =>
                    {
                        // Block here while paused; unblocks instantly on resume or cancel
                        pauseEvent.Wait(cts.Token);

                        // Memory hint: one quick gen-0 GC if over limit, then continue.
                        // Blocking loops with GC.Collect(2) destroy scan throughput.
                        if (OverMemoryLimit(memoryLimitMb))
                            GC.Collect(0, GCCollectionMode.Optimized, false);

                        // Scan-cache lookup
                        var source = AudioFileStamp.Capture(filePath);
                        AudioFileInfo? result = source is { } stamp ? completedResult?.Invoke(stamp) : null;
                        if (_cliCacheEnabled && result == null && source is { } current)
                            ScanCacheService.TryGet(filePath, current.Length, current.LastWriteUtc, cacheFingerprint, out result);

                        if (result == null)
                        {
                            inFlight[filePath] = Environment.TickCount64;
                            bool completedAnalysis;
                            try { result = AnalyzeFileWithTimeout(filePath, analysisSettings, cts.Token, out completedAnalysis, physicalConcurrency); }
                            finally { inFlight.TryRemove(filePath, out _); }
                            if (_cliCacheEnabled && completedAnalysis && source is { } analyzed && analyzed.IsCurrent())
                                ScanCacheService.Set(result, cacheFingerprint, analyzed.Length, analyzed.LastWriteUtc);
                        }
                        MeasureCliCueRows(result, analysisSettings, physicalConcurrency, cts.Token);
                        if (!string.IsNullOrEmpty(result.ErrorMessage)) Interlocked.Increment(ref failedCount);
                        switch (result.Status)
                        {
                            case AudioStatus.Valid: Interlocked.Increment(ref realCount); break;
                            case AudioStatus.Fake: Interlocked.Increment(ref fakeCount); break;
                            case AudioStatus.Unknown: Interlocked.Increment(ref unknownCount); break;
                            case AudioStatus.Corrupt: Interlocked.Increment(ref corruptCount); break;
                            case AudioStatus.Optimized: Interlocked.Increment(ref optimizedCount); break;
                        }
                        if (result.IsAiPossibleOrYes) Interlocked.Increment(ref aiCount);
                        if (result.HasClipping || result.HasScaledClipping) Interlocked.Increment(ref clipCount);
                        if (streamFlagged && _ui.Progress != "minimal" && (_ui.Progress == "detailed" || IsFlaggedResult(result) || !string.IsNullOrEmpty(result.ErrorMessage)))
                            liveLines.Enqueue(LiveResultLine(result));
                        if (retainResults) results.Add(result);
                        onCompleted?.Invoke(result, source?.Length ?? -1, source?.LastWriteUtc ?? default);
                        int completedNow = Interlocked.Increment(ref completed);
                        completionTimes.Enqueue(Environment.TickCount64);

                        // Fallback plain-text progress for redirected output: a line per 10% step,
                        // or every 30 s on a slow scan, not one per file. It goes to stderr so
                        // `scan > results.txt` keeps the results file free of progress lines.
                        if (showProgress && Console.IsOutputRedirected)
                        {
                            lock (consoleLock)
                            {
                                long nowTick = Environment.TickCount64;
                                if (completedNow > lastRedirectedProgress
                                    && ShouldPrintRedirectedProgress(completedNow, files.Count, lastRedirectedPct, lastRedirectedTick, nowTick))
                                {
                                    lastRedirectedProgress = completedNow;
                                    lastRedirectedPct = completedNow * 100 / files.Count;
                                    lastRedirectedTick = nowTick;
                                    Console.Error.WriteLine($"  [{completedNow}/{files.Count}] {lastRedirectedPct}%");
                                }
                            }
                        }
                    });
            }
            catch (OperationCanceledException)
            {
                userStopped = true;
            }
            catch (AggregateException ex) when (cts.IsCancellationRequested
                && ex.Flatten().InnerExceptions.All(error => error is OperationCanceledException))
            {
                // Per-file timeouts use linked tokens, so Parallel wraps their cancellation.
                userStopped = true;
            }
            finally
            {
                AudioAnalyzer.PauseEvent = null;
                Console.CancelKeyPress -= cancelHandler;
                cts.Cancel();
                pauseEvent.Set();
                animCts.Cancel();
                if (animTask != null) try { animTask.Wait(1000); } catch { }
                if (inputTask != null) try { inputTask.Wait(500); } catch { }
                // Keys typed after the stop key were meant for the scan, not for the next prompt.
                if (inputTask is { IsCompleted: true })
                    try { while (Console.KeyAvailable) Console.ReadKey(intercept: true); } catch (InvalidOperationException) { }
            }

            if (showProgress && !Console.IsOutputRedirected)
            {
                try { Console.CursorVisible = true; } catch { }
                if (_noAutoScroll && lastFrame.Count == 0)
                {
                    // Nothing was drawn in place, so there is nothing to clear.
                }
                else if (useAnsi)
                {
                    lock (consoleLock)
                    {
                        // Remove the status block and print any flagged files that finished after its last frame.
                        int windowWidth;
                        try { windowWidth = Math.Max(20, Console.WindowWidth); } catch { windowWidth = 120; }
                        var frame = new System.Text.StringBuilder(TerminalFrame.EraseUp(TerminalFrame.RowsOccupied(lastFrame, windowWidth)));
                        while (liveLines.TryDequeue(out var live)) frame.Append(TerminalFrame.Clip(live, windowWidth - 1)).Append('\n');
                        TerminalFrame.Write(frame.ToString());
                    }
                }
                else
                    Console.WriteLine();
            }

            if (userStopped && showProgress)
            {
                int c = Volatile.Read(ref completed);
                SetColor(ConsoleColor.Yellow);
                Console.WriteLine($"\n  Scan stopped. {c} of {files.Count} files processed.");
                ResetColor();
            }

            return results.ToList();
        }

        /// <summary>One flagged or failed file as it finishes, printed above the scan's status block.</summary>
        static string LiveResultLine(AudioFileInfo r)
        {
            var detail = new List<string>();
            string folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(ResultFolder(r)));
            if (folder.Length > 0) detail.Add(TerminalFrame.HumanText(folder));
            if (r.EffectiveFrequency > 0) detail.Add(CompactCutoff(r));
            string flags = ShortFlags(r);
            if (flags.Length > 0) detail.Add(flags);
            if (!string.IsNullOrEmpty(r.ErrorMessage)) detail.Add(TerminalFrame.HumanText(r.ErrorMessage));
            return "  " + Paint(StatusColor(r.Status), "[" + StatusTag(r.Status) + "]") + " " + TerminalFrame.HumanText(r.FileName)
                + (detail.Count > 0 ? Paint(ConsoleColor.DarkGray, "  " + string.Join(" · ", detail)) : "");
        }

        static void PrintAnalysisResults(List<AudioFileInfo> results, bool verbose, IEnumerable<string>? inputs = null)
            => WriteScanResults(results, inputs, new(verbose ? "verbose" : "compact", "legacy", !verbose && results.Count > CompactRowLimit));

        static void PrintScanListing(List<AudioFileInfo> results, bool verbose, CommonFlags cf)
            => WriteScanResults(results, cf.Paths, ResolveListing(_ui.Listing, cf.Listing, results.Count,
                Console.IsOutputRedirected, verbose, cf.Columns != null));

        static void WriteScanResults(List<AudioFileInfo> results, IEnumerable<string>? inputs, ListingPlan plan)
        {
            var roots = ResultRoots(inputs, results);
            var listing = PrintGroupedRows(results, roots, plan);
            RememberSession(results, roots, listing);
            PrintResultsSummary(results);
        }

        /// <summary>The detailed multi-line block for one file, as printed with --verbose.</summary>
        static void PrintResultBlock(AudioFileInfo r, bool verbose)
            => WriteResultBlock(r, verbose, "legacy", 0);

        static void WriteResultBlock(AudioFileInfo r, bool verbose, string wrap, int index)
        {
                void HumanLine(string line) => ListingLine(line, wrap);
                {
                    HumanLine(Symbols("───────────────────────────────────────"));
                    SetColor(StatusColor(r.Status));
                    string prefix = index > 0 ? $"  {index} [{StatusTag(r.Status)}]" : $"  [{StatusTag(r.Status)}]";
                    Console.Write(prefix);
                    ResetColor();
                    if (wrap == "legacy") HumanLine($" {TerminalFrame.HumanText(r.FileName)}");
                    else
                    {
                        Console.Write(' ');
                        PrintListingName(r.FileName, prefix.Length + 1, wrap);
                    }

                    if (!string.IsNullOrEmpty(r.Title) || !string.IsNullOrEmpty(r.Artist))
                        HumanLine($"  {TerminalFrame.HumanText(r.Artist)} — {TerminalFrame.HumanText(r.Title)}");

                    SetColor(ConsoleColor.DarkGray);

                    // Audio properties — two columns that fit in ~70 chars
                    string sr = r.SampleRate > 0 ? $"{r.SampleRate:N0} Hz" : "-";
                    string depth = r.BitsPerSampleDisplay;
                    string ch = r.ChannelsDisplay;
                    HumanLine($"  Format:    {r.FormatDisplay}  {sr}  {depth}  {ch}");

                    string duration = r.Duration ?? "-";
                    string size = r.FileSize ?? "-";
                    HumanLine($"  Duration:  {duration,-14} Size: {size}");

                    string reported = r.ReportedBitrate > 0 ? $"{r.ReportedBitrate} kbps" : "-";
                    string actual = r.ActualBitrate > 0 ? $"{r.ActualBitrate} kbps" : "-";
                    HumanLine($"  Bitrate:   {reported,-14} Actual: {actual}");

                    string freq = r.EffectiveFrequency > 0 ? $"{r.EffectiveFrequency:N0} Hz" : "-";
                    string bpm = r.Bpm > 0 ? r.Bpm.ToString() : "-";
                    HumanLine($"  Max Freq:  {freq,-14} BPM: {bpm}");
                    if (r.TempoAnalysis != null)
                        HumanLine($"  Tempo:     reported {r.ReportedBpmDisplay}; detected {r.DetectedBpmDisplay} ({r.TempoAnalysis.Status})");
                    if (r.Integrity != null)
                        HumanLine($"  Integrity: {r.IntegrityDisplay} — {r.IntegrityDetails}");
                    if (r.AudioDefects != null)
                        HumanLine($"  Defects:   {r.AudioDefectsDisplay} ({r.AudioDefects.Sensitivity})");
                    if (r.Resolution is { } resolution && resolution.Summary != "-")
                        HumanLine($"  Resolution: {resolution.Summary}");

                    // Flags on one line
                    var flags = new List<string>();
                    if (r.HasClipping) flags.Add($"Clipping {r.ClippingPercentage:0.0#}%");
                    else if (r.HasScaledClipping) flags.Add($"Scaled Clip {r.ScaledClippingPercentage:0.0#}%");
                    if (r.IsMqa) flags.Add(r.IsMqaStudio ? "MQA Studio" : "MQA");
                    if (r.IsHdcd) flags.Add(r.HdcdDisplay);
                    if (r.Is8D) flags.Add(r.SpatialMotionDisplay);
                    // AiDisplay names the evidence tier ("Yes - watermark (86%)"), so a heuristic
                    // guess never reads like proof. Same string the GUI's AI column shows.
                    if (r.IsAiPossibleOrYes) flags.Add($"AI: {r.AiAssessmentDisplay}");
                    if (r.ExperimentalAiSuspicious) flags.Add($"Spectral AI: {r.ExperimentalAiConfidence:P0}");
                    if (r.HasReplayGain) flags.Add($"RG: {r.ReplayGain:+0.0;-0.0;0.0} dB");
                    if (r.IsFakeStereo) flags.Add($"Fake Stereo: {r.FakeStereoType}");
                    if (r.HasExcessiveSilence) flags.Add("Excessive Silence");
                    if (r.HasAlbumCover) flags.Add("Cover: Yes");
                    if (r.HasTruePeak) flags.Add($"TP: {r.TruePeakDisplay}");
                    if (r.HasLufs) flags.Add($"LUFS: {r.LufsDisplay}");
                    if (r.HasLoudnessRange) flags.Add($"LRA: {r.LraDisplay}");
                    // DR comes out of the same full-file pass as TP and LUFS and was reaching the
                    // JSON, the CSV, `info` and the GUI — but never the scan output, which made
                    // --dynamic-range look like a flag that does nothing.
                    if (r.HasDynamicRange) flags.Add($"DR: {r.DynamicRangeDisplay}");
                    if (r.HasRipLog) flags.Add($"Rip Log: {r.RipLogDisplay}");
                    if (CosmicVerdict(r) is { } cosmicFlag) flags.Add($"COSMIC: {CosmicLabel(cosmicFlag)}");
                    if (r.IsCueVirtualTrack) flags.Add("Cue Track");
                    if (flags.Count > 0)
                        HumanLine($"  Flags:     {string.Join(" | ", flags)}");
                    // `info` always said why a file got its verdict; the scan details never did.
                    if (r.Status != AudioStatus.Valid && r.QualityEvidence?.Summary is { Length: > 0 } why
                        && (verbose || why != r.ErrorMessage))
                        HumanLine($"  Why:       {TerminalFrame.HumanText(why)}");

                    if (verbose)
                    {
                        HumanLine($"  Path:      {TerminalFrame.HumanText(r.FilePath)}");
                        if (r.MaxSampleLevel > 0) HumanLine($"  Peak:      {DisplayText.Decibels(r.MaxSampleLevelDb)} dBFS");
                        // Named spectral checks, printed whenever any fired — not only when they
                        // crossed the suspicious line. A check that fires alone can't reach a
                        // verdict, but it is evidence, and the JSON and GUI tooltip both show it.
                        if (r.ExperimentalAiFlags?.Count > 0)
                            HumanLine($"  Spectral:  {string.Join(", ", r.ExperimentalAiFlags)}");
                        if (CosmicVerdict(r) is { } cosmicLine)
                            HumanLine($"  COSMIC:    {CosmicLabel(cosmicLine)}{(cosmicLine.Model.Length > 0 ? $" [{cosmicLine.Model}]" : "")}");
                        if (r.IsMqa) HumanLine($"  MQA Info:  Original SR: {r.MqaOriginalSampleRate} | Encoder: {TerminalFrame.HumanText(r.MqaEncoder)}");
                        if (r.IsCueVirtualTrack) HumanLine($"  Cue Sheet: {TerminalFrame.HumanText(r.CueSheetPath)} (Track {r.CueTrackNumber})");
                    }
                    if (!string.IsNullOrEmpty(r.ErrorMessage)) HumanLine($"  Error:     {TerminalFrame.HumanText(r.ErrorMessage)}");

                    ResetColor();
                }
        }

        static void PrintResultsSummary(List<AudioFileInfo> results, bool folderHeadersShown = true)
        {
            // One pad for every label, wide enough for the longest ("AI (Possible):").
            static void Line(string label, object value) => Console.WriteLine($"  {label + ":",-15}{value}");

            Console.WriteLine();
            Console.WriteLine(Symbols("═══════════════════════════════════════"));
            Console.WriteLine("            RESULTS SUMMARY            ");
            Console.WriteLine(Symbols("═══════════════════════════════════════"));
            // Each folder header already shows its own status counts. With one folder this box
            // would only repeat them; with several, one line gives the overall totals.
            int folders = results.Select(ResultFolder).Distinct(PathComparer).Count();
            if (folders > 1 || !folderHeadersShown) Line("Total", FolderSummaryText(results).TrimStart('—', ' '));
            else Line("Total", $"{results.Count:N0} {Noun(results.Count, "file")}");
            var integrityChecks = results.Where(row => row.Integrity != null).GroupBy(row => row.Integrity!.Status).ToArray();
            var defectChecks = results.Where(row => row.AudioDefects != null).GroupBy(row => row.AudioDefects!.Status).ToArray();
            if (defectChecks.Length > 0)
                Line("Defects", string.Join(", ", defectChecks.OrderBy(group => group.Key).Select(group => $"{group.Count()} {group.Key}")));
            if (integrityChecks.Length > 0)
                Line("Integrity", string.Join(", ", integrityChecks.OrderBy(group => group.Key).Select(group => $"{group.Count()} {group.Key}")));

            int mqa = results.Count(r => r.IsMqa);
            int aiYes = results.Count(r => r.AiVerdict == "Yes");
            int aiPossible = results.Count(r => r.AiVerdict == "Possible");
            int clipping = results.Count(r => r.HasClipping || r.HasScaledClipping);
            int withReplayGain = results.Count(r => r.HasReplayGain);
            int withCover = results.Count(r => r.HasAlbumCover);
            if (mqa > 0) Line("MQA", mqa);
            if (aiYes > 0) Line("AI (Yes)", aiYes);
            if (aiPossible > 0) Line("AI (Possible)", aiPossible);
            int spectralAi = results.Count(r => r.ExperimentalAiSuspicious);
            if (spectralAi > 0) Line("Spectral", $"{spectralAi} (experimental)");
            int cosmicAi = results.Count(r => CosmicVerdict(r) is { Outcome: AiEvidenceOutcome.Detected });
            if (cosmicAi > 0) Line("COSMIC AI", cosmicAi);
            if (clipping > 0) Line("Clipping", clipping);
            int fakeStereo = results.Count(r => r.IsFakeStereo);
            if (fakeStereo > 0) Line("Fake Stereo", fakeStereo);
            int badRip = results.Count(r => r.HasRipLog && r.RipLogVerdict == "Bad");
            if (badRip > 0) Line("Bad Rip", badRip);
            int cueVirtual = results.Count(r => r.IsCueVirtualTrack);
            if (cueVirtual > 0) Line("Cue Tracks", cueVirtual);
            Line("Has Cover", withCover);
            if (withReplayGain > 0) Line("ReplayGain", withReplayGain);
            var albumChecks = results.GroupBy(ResultFolder, PathComparer)
                .Select(folder => (Folder: folder.Key, Issues: AlbumConsistency.Check(folder)))
                .Where(folder => folder.Issues.Count > 0).OrderBy(folder => folder.Folder, PathComparer).ToList();
            if (albumChecks.Count > 0)
            {
                Console.WriteLine(Symbols("  ⚠ Album checks:"));
                foreach (var (folder, issues) in albumChecks)
                {
                    Console.WriteLine("    " + TerminalFrame.HumanText(Path.GetFileName(folder.TrimEnd('/', '\\')) is { Length: > 0 } name ? name : folder));
                    foreach (string issue in issues) Console.WriteLine("      - " + TerminalFrame.HumanText(issue));
                }
            }
            Console.WriteLine(Symbols("═══════════════════════════════════════"));
        }

        // COSMIC's verdict for a file, when it gave one (failures are listed with the other evidence).
        static AiEvidenceRecord? CosmicVerdict(AudioFileInfo r) => r.AiEvidenceReport.Evidence.FirstOrDefault(e =>
            e.DetectorId == CosmicDetectionService.DetectorId
            && e.Outcome is AiEvidenceOutcome.Detected or AiEvidenceOutcome.NotDetected);

        static string CosmicLabel(AiEvidenceRecord record) =>
            (record.Outcome == AiEvidenceOutcome.Detected ? "AI" : "not detected")
            + (record.Confidence is double p ? $" ({p:P0})" : "");

        static void PrintDetailedInfo(AudioFileInfo r)
            => WriteDetailedInfo(r, "legacy");

        static void WriteDetailedInfo(AudioFileInfo r, string wrap)
        {
            void HumanLine(string line) => ListingLine(line, wrap);
            HumanLine("Quality:          " + r.QualitySummary);
            var statusColor = r.Status switch
            {
                AudioStatus.Valid => ConsoleColor.Green,
                AudioStatus.Fake => ConsoleColor.Red,
                AudioStatus.Unknown => ConsoleColor.Yellow,
                AudioStatus.Corrupt => ConsoleColor.DarkRed,
                AudioStatus.Optimized => ConsoleColor.Cyan,
                _ => ConsoleColor.Gray
            };

            Console.Write("Status:           ");
            SetColor(statusColor);
            HumanLine(r.Status switch
            {
                AudioStatus.Valid => "REAL (Passed supported quality checks)",
                AudioStatus.Fake => "FAKE (Suspected transcode)",
                AudioStatus.Unknown => "UNKNOWN",
                AudioStatus.Corrupt => "CORRUPT",
                AudioStatus.Optimized => "OPTIMIZED",
                _ => r.Status.ToString()
            });
            ResetColor();

            if (wrap == "legacy") HumanLine($"File:             {TerminalFrame.HumanText(r.FileName)}");
            else
            {
                const string label = "File:             ";
                Console.Write(label);
                PrintListingName(r.FileName, label.Length, wrap);
            }
            HumanLine($"Path:             {TerminalFrame.HumanText(r.FilePath)}");
            HumanLine($"Extension:        {TerminalFrame.HumanText(r.Extension)}");
            if (r.ActualFormat.Length > 0) HumanLine($"Actual Format:    {r.ActualFormat}");
            if (r.CodecProfile.Length > 0) HumanLine($"Codec Profile:    {TerminalFrame.HumanText(r.CodecProfile)}");
            if (r.DolbyAudio?.Selected != null) HumanLine($"Surround:         {r.DolbyAudioDisplay}");
            HumanLine($"File Size:        {r.FileSize}");
            Console.WriteLine();
            HumanLine($"Title:            {TerminalFrame.HumanText(r.Title)}");
            HumanLine($"Artist:           {TerminalFrame.HumanText(r.Artist)}");
            Console.WriteLine();
            HumanLine($"Sample Rate:      {r.SampleRateDisplay}");
            HumanLine($"Bit Depth:        {r.BitsPerSampleDisplay}");
            HumanLine($"Channels:         {r.ChannelsDisplay}");
            HumanLine($"Duration:         {r.Duration}");
            HumanLine($"Reported Bitrate: {r.ReportedBitrateDisplay}");
            HumanLine($"Detected Bitrate: {r.ActualBitrateDisplay}");
            HumanLine($"Max Frequency:    {r.EffectiveFrequencyDisplay}");
            if (r.CutoffDropDb > 0)
                HumanLine($"Cutoff Drop:      {r.CutoffDropDb:F1} dB");
            if (r.MdctPeakRatio > 0)
                HumanLine($"MDCT Alignment:   {r.MdctPeakRatio:F2}x ({r.MdctHypothesis})");
            Console.WriteLine();
            HumanLine($"Clipping:         {r.ClippingDisplay}{NotChecked(r.ClippingDisplay)}");
            if (r.HasClipping)
                HumanLine($"Clip Samples:     {r.ClippingSamples:N0} ({r.ClippingPercentage:F3}%)");
            HumanLine($"Peak Level:       {(r.MaxSampleLevel > 0 ? $"{DisplayText.Decibels(r.MaxSampleLevelDb)} dBFS" : "-")}");
            if (r.HasTruePeak) HumanLine($"True Peak:        {r.TruePeakDisplay}");
            if (r.HasLufs) HumanLine($"Integrated LUFS:  {r.LufsDisplay}");
            if (r.HasLoudnessRange) HumanLine($"Loudness Range:   {r.LraDisplay}");
            if (r.HasPeakToLoudness) HumanLine($"Peak/Loudness:    {r.PlrDisplay}");
            HumanLine($"Reported BPM:     {r.ReportedBpmDisplay}");
            HumanLine($"Detected BPM:     {r.DetectedBpmDisplay} — {r.BpmDetails}");
            if (r.TrueHd != null)
                foreach (var line in r.TrueHd.Detail.Split(Environment.NewLine))
                    HumanLine(line);
            HumanLine($"Integrity:        {r.IntegrityDisplay} — {r.IntegrityDetails}");
            if (r.AudioDefects is { } defects)
            {
                HumanLine($"Audio defects:    {defects.Summary} ({defects.Sensitivity}; {defects.CoverageSeconds:F3} seconds analyzed)");
                HumanLine("                  " + defects.Details);
                foreach (var finding in defects.Findings)
                    HumanLine($"  {finding.TimeDisplay} {finding.Label}; channels {finding.ChannelDisplay}; {finding.DurationDisplay}; {finding.Evidence}");
            }
            HumanLine($"Replay Gain:      {(r.HasReplayGain ? $"{r.ReplayGain:F1} dB" : "- — No ReplayGain tags. Write them with: replaygain")}");
            HumanLine($"Dynamic Range:    {r.DynamicRangeDisplay}{(r.HasDynamicRange || r.DynamicRangeDisplay != "-" ? "" : " — Not measured. Use --dynamic-range.")}");
            if (r.HasRipLog) HumanLine($"Rip Log:          {r.RipLogDisplay}");
            HumanLine($"Album Cover:      {(r.HasAlbumCover ? "Yes" : "No")}");
            if (r.IsAlac) HumanLine($"ALAC:             Yes");
            Console.WriteLine();
            HumanLine($"Fake Stereo:      {r.FakeStereoDisplay}{NotChecked(r.FakeStereoDisplay)}");
            if (r.IsFakeStereo)
                HumanLine($"Stereo Corr:      {r.StereoCorrelation:F4}");
            HumanLine($"Silence:          {r.SilenceDisplay}{NotChecked(r.SilenceDisplay, " Use --silence.")}");
            if (r.TotalMidSilenceMs > 0) HumanLine($"Mid Silence:      {r.TotalMidSilenceMs:N0} ms");
            HumanLine($"Date Modified:    {r.DateModifiedDisplay}");
            HumanLine($"Date Created:     {r.DateCreatedDisplay}");
            Console.WriteLine();
            if (r.IsCueVirtualTrack)
            {
                HumanLine($"Cue Sheet:        {TerminalFrame.HumanText(r.CueSheetPath)}");
                HumanLine($"Cue Track:        {r.CueTrackNumber}");
                HumanLine($"Cue Start:        {r.CueStartTime}");
                HumanLine($"Cue End:          {r.CueEndTime}");
                Console.WriteLine();
            }
            HumanLine($"MQA:              {(r.IsMqa ? (r.IsMqaStudio ? "MQA Studio" : "MQA") : r.MqaNotChecked ? "-" + NotChecked("-") : "No")}");
            if (r.IsMqa)
            {
                HumanLine($"MQA Original SR:  {r.MqaOriginalSampleRate}");
                HumanLine($"MQA Encoder:      {TerminalFrame.HumanText(r.MqaEncoder)}");
            }
            if (r.Hdcd != null)
            {
                HumanLine($"HDCD:             {r.HdcdDisplay}");
                foreach (var line in r.HdcdDetails.Split(Environment.NewLine))
                    HumanLine($"                  {line}");
            }
            if (r.SpatialMotion != null)
            {
                HumanLine($"8D:               {r.SpatialMotionDisplay}");
                foreach (var line in r.SpatialMotionDetails.Split(Environment.NewLine))
                    HumanLine($"                  {line}");
            }
            if (r.Resolution is { } resolution && resolution.Summary != "-")
            {
                HumanLine($"Resolution:       {resolution.Summary}");
                foreach (var line in resolution.Details.Split(Environment.NewLine))
                    HumanLine($"                  {line}");
            }
            // Overall verdict combining whichever detectors ran
            var verdictColor = r.AiAssessment switch
            {
                AiAssessment.Confirmed => ConsoleColor.Red,
                AiAssessment.Likely or AiAssessment.Possible => ConsoleColor.Yellow,
                _ => ConsoleColor.Gray
            };
            Console.Write("AI Detection:     ");
            SetColor(verdictColor);
            HumanLine(r.AiAssessmentDisplay);
            ResetColor();
            if (r.IsAiGenerated)
                HumanLine($"  Watermark:     {r.AiSource} ({r.AiConfidence:P0})");
            if (r.AiSources?.Count > 0)
                HumanLine($"  Sources:       {string.Join(", ", r.AiSources)}");
            // "Suspicious" stays gated on the verdict so a lone sub-threshold check never reads as
            // an accusation — but the checks themselves are printed whenever any fired, matching
            // the JSON output and the GUI's tooltip.
            if (r.ExperimentalAiSuspicious)
                HumanLine($"  Spectral:      Suspicious ({r.ExperimentalAiConfidence:P0})");
            if (r.ExperimentalAiFlags?.Count > 0)
                HumanLine($"    Checks:      {string.Join(", ", r.ExperimentalAiFlags)}");
            if (CosmicVerdict(r) is { } cosmicInfo)
            {
                HumanLine($"  COSMIC:        {CosmicLabel(cosmicInfo)}");
                if (cosmicInfo.Model.Length > 0)
                    HumanLine($"    Generator:   {TerminalFrame.HumanText(cosmicInfo.Model)}");
                if (cosmicInfo.ModelVersion.Length > 0)
                    HumanLine($"    Model:       {TerminalFrame.HumanText(cosmicInfo.ModelVersion)}");
            }

            // Everything above reports positives only. This is where a detector that looked and
            // found nothing — or never ran at all — becomes visible, matching the GUI's evidence
            // window and the aiEvidenceReport already present in --json output.
            PrintAiEvidence(r.AiEvidenceReport, r.DurationSeconds);

            if (!string.IsNullOrEmpty(r.ErrorMessage))
            {
                Console.WriteLine();
                HumanLine($"Error:            {TerminalFrame.HumanText(r.ErrorMessage)}");
            }
        }

        /// <summary>Report fields can come from an imported file; never let them drive the terminal.</summary>
        static void HumanLine(string line) => WriteWrapped(Console.Out, TerminalFrame.HumanText(line), Console.IsOutputRedirected);

        static void WriteWrapped(TextWriter writer, string text) => WriteWrapped(writer, text, Console.IsOutputRedirected);

        /// <summary>Wraps text for a terminal; redirected output keeps its lines whole for parsers.</summary>
        static void WriteWrapped(TextWriter writer, string text, bool redirected)
        {
            if (redirected) { writer.WriteLine(text); return; }
            int width = OutputWidth();
            foreach (string line in text.ReplaceLineEndings("\n").Split('\n'))
                foreach (string part in TerminalFrame.WrapHanging(line, width)) writer.WriteLine(part);
        }

        static void PrintCompletionMessage()
        {
            if (Console.IsOutputRedirected) return;
            if (_noFun || _noAnimation) return;
            var rng = new Random();
            if (rng.NextDouble() < 0.25)
            {
                SetColor(ConsoleColor.DarkGray);
                Console.WriteLine($"\n  {CompletionMessages[rng.Next(CompletionMessages.Length)]}");
                ResetColor();
            }
        }

        static TextWriter? _cliStdout;

        static void PrintJson(List<AudioFileInfo> results) => WriteMachineOutput(writer => WriteJsonArray(results, writer));

        /// <summary>
        /// Writes machine-readable output so a closed downstream pipe surfaces as an error. Console.Out
        /// suppresses broken-pipe failures on Windows, which let a truncated result exit 0.
        /// </summary>
        static void WriteMachineOutput(Action<TextWriter> write)
        {
            // Only while stdout is still the writer the CLI started with: output that has been
            // captured or swapped (CaptureOutput, an in-process host) must still receive the text.
            if (_cliStdout == null || !ReferenceEquals(Console.Out, _cliStdout) || !Console.IsOutputRedirected)
            {
                write(Console.Out);
                return;
            }
            Console.Out.Flush();
            using var stdout = CheckedStdout.Open();
            write(stdout);
        }

        // camelCase reaches the nested evidence records too, so one document has one key style.
        static readonly JsonSerializerOptions ScanJsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        static readonly JsonSerializerOptions ScanJsonLineOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        /// <summary>
        /// Writes the same bytes as serializing every projected row as one list, one row at a time:
        /// a large report no longer holds a projected copy of every row plus the whole document as
        /// a single string while it is written.
        /// </summary>
        static void WriteJsonArray(List<AudioFileInfo> results, TextWriter writer)
        {
            const int FlushBytes = 64 * 1024;
            var buffer = new System.Buffers.ArrayBufferWriter<byte>(FlushBytes);
            using var json = new Utf8JsonWriter(buffer, new JsonWriterOptions
            {
                Indented = ScanJsonOptions.WriteIndented, Encoder = ScanJsonOptions.Encoder,
                IndentCharacter = ScanJsonOptions.IndentCharacter, IndentSize = ScanJsonOptions.IndentSize,
                NewLine = ScanJsonOptions.NewLine
            });
            void Drain()
            {
                json.Flush();
                // Drained only between rows, so a multi-byte character is never split.
                writer.Write(System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan));
                buffer.ResetWrittenCount();
            }
            json.WriteStartArray();
            foreach (var row in results)
            {
                JsonSerializer.Serialize(json, CreateJsonResult(row), ScanJsonOptions);
                if (json.BytesPending + buffer.WrittenCount >= FlushBytes) Drain();
            }
            json.WriteEndArray();
            Drain();
            writer.WriteLine();
        }

        private static string NotChecked(string display, string hint = "") => display == "-" ? " — Not checked." + hint : "";

        static object CreateJsonResult(AudioFileInfo r) => new
            {
                fileName = r.FileName,
                filePath = r.FilePath,
                status = r.Status.ToString(),
                qualityEvidence = r.QualityEvidence,
                qualityExplanation = r.QualitySummary,
                errorMessage = r.ErrorMessage,
                artist = r.Artist,
                title = r.Title,
                album = r.Album,
                extension = r.Extension,
                sampleRate = r.SampleRate,
                analysisSampleRate = r.AnalysisSampleRate,
                bitsPerSample = r.BitsPerSample,
                channels = r.Channels,
                duration = r.Duration,
                durationSeconds = Math.Round(r.DurationSeconds, 2),
                fileSize = r.FileSize,
                fileSizeBytes = r.FileSizeBytes,
                reportedBitrate = r.ReportedBitrate,
                actualBitrate = r.ActualBitrate,
                estimatedSourceBitrate = r.EstimatedSourceBitrate,
                effectiveFrequency = r.EffectiveFrequency,
                cutoffDropDb = Math.Round(r.CutoffDropDb, 1),
                mdctPeakRatio = Math.Round(r.MdctPeakRatio, 3),
                mdctHypothesis = r.MdctHypothesis,
                mdctBestOffset = r.MdctBestOffset,
                trueHd = r.TrueHd,
                codecProfile = r.CodecProfile,
                actualFormat = r.ActualFormat.Length > 0 ? r.ActualFormat : null,
                surround = r.DolbyAudio?.Selected != null ? r.DolbyAudioDisplay : null,
                hasClipping = r.HasClipping,
                clippingPercentage = Math.Round(r.ClippingPercentage, 4),
                // hasClipping, hasExcessiveSilence, isFakeStereo and isMqa are false for a check that never ran.
                checksNotRun = r.GetChecksNotRun(),
                hasScaledClipping = r.HasScaledClipping,
                scaledClippingPercentage = Math.Round(r.ScaledClippingPercentage, 4),
                maxSampleLevel = Math.Round(r.MaxSampleLevel, 6),
                maxSampleLevelDb = Math.Round(r.MaxSampleLevelDb, 1),
                frequency = r.Frequency,
                bpm = r.Bpm,
                reportedBpm = r.ReportedBpm,
                detectedBpm = r.DetectedBpm,
                tempoAnalysis = r.TempoAnalysis,
                integrity = r.Integrity,
                audioDefects = r.AudioDefects,
                replayGain = Math.Round(r.ReplayGain, 1),
                hasReplayGain = r.HasReplayGain,
                dynamicRange = Math.Round(r.DynamicRange, 1),
                hasDynamicRange = r.HasDynamicRange,
                isMqa = r.IsMqa,
                isMqaStudio = r.IsMqaStudio,
                mqaOriginalSampleRate = r.MqaOriginalSampleRate,
                mqaEncoder = r.MqaEncoder,
                resolution = r.Resolution,
                resolutionSummary = r.ResolutionDisplay,
                hdcd = r.Hdcd,
                hdcdSummary = r.HdcdDisplay,
                spatialMotion = r.SpatialMotion,
                spatialMotionSummary = r.SpatialMotionDisplay,
                aiAssessment = r.AiAssessment.ToString(),
                aiAssessmentDisplay = r.AiAssessmentDisplay,
                aiEvidenceReport = r.AiEvidenceReport,
                // "No" for a file no AI check ran on reads to a script as "checked and clean".
                aiVerdict = r.AiAssessment == AiAssessment.NotChecked && !r.IsAnyAiDetected ? "NotChecked" : r.AiVerdict,
                aiConfidence = Math.Round(r.AiCombinedConfidence, 1),
                aiEvidence = r.AiEvidenceKind,
                hasVerifiableAiEvidence = r.HasVerifiableAiEvidence,
                isAiGenerated = r.IsAiGenerated,
                aiSource = r.AiSource,
                aiMarkerConfidence = Math.Round(r.AiConfidence, 2),
                experimentalAiSuspicious = r.ExperimentalAiSuspicious,
                experimentalAiConfidence = Math.Round(r.ExperimentalAiConfidence, 2),
                experimentalAiFlags = r.ExperimentalAiFlags ?? new List<string>(),
                aiSources = r.AiSources ?? new List<string>(),
                hasAlbumCover = r.HasAlbumCover,
                isFakeStereo = r.IsFakeStereo,
                fakeStereoType = r.FakeStereoType,
                stereoCorrelation = Math.Round(r.StereoCorrelation, 4),
                hasExcessiveSilence = r.HasExcessiveSilence,
                leadingSilenceMs = Math.Round(r.LeadingSilenceMs),
                trailingSilenceMs = Math.Round(r.TrailingSilenceMs),
                midTrackSilenceGaps = r.MidTrackSilenceGaps,
                totalMidSilenceMs = Math.Round(r.TotalMidSilenceMs),
                truePeakDbTP = Math.Round(r.TruePeakDbTP, 2),
                hasTruePeak = r.HasTruePeak,
                integratedLufs = Math.Round(r.IntegratedLufs, 2),
                hasLufs = r.HasLufs,
                loudnessRange = Math.Round(r.LoudnessRange, 1),
                hasLoudnessRange = r.HasLoudnessRange,
                peakToLoudness = r.HasPeakToLoudness ? r.PeakToLoudness : (double?)null,
                ripLogScore = r.RipLogScore,
                ripLogVerdict = r.RipLogVerdict,
                hasRipLog = r.HasRipLog,
                isAlac = r.IsAlac,
                clippingSamples = r.ClippingSamples,
                cosmicVerdict = CosmicVerdict(r) is { } cj
                    ? (cj.Outcome == AiEvidenceOutcome.Detected ? "ai" : "not_detected") : null,
                cosmicAiProbability = CosmicVerdict(r)?.Confidence is double cp ? Math.Round(cp, 2) : (double?)null,
                cosmicGenerator = CosmicVerdict(r) is { Model.Length: > 0 } cg ? cg.Model : null,
                isCueVirtualTrack = r.IsCueVirtualTrack,
                cueSheetPath = r.CueSheetPath,
                cueSheetFilePath = r.CueSheetFilePath,
                cueTrackNumber = r.CueTrackNumber,
                dateModified = r.DateModifiedDisplay,
                dateCreated = r.DateCreatedDisplay
            };

        static AudioStatus? ParseStatus(string s)
        {
            return s switch
            {
                "real" or "valid" => AudioStatus.Valid,
                "fake" => AudioStatus.Fake,
                "unknown" => AudioStatus.Unknown,
                "corrupt" => AudioStatus.Corrupt,
                "optimized" => AudioStatus.Optimized,
                _ => null
            };
        }

        struct CommonFlags
        {
            public ListingRequest Listing;
            public int Threads;
            public int MemoryLimitMb;
            public bool Recursive;
            public string? StatusFilter;
            public bool RipLog;
            public bool Strict;
            public List<string> Paths;
            // Output options (see Program.OutputOptions.cs); they never change what is analyzed.
            public string? Filter;
            public string[]? Columns;
            public ResultSort? Sort;
            public string[]? FailOn;

            public static CommonFlags Default() => new()
            {
                Threads = Math.Max(1, Environment.ProcessorCount / 2),
                Recursive = true,
                Paths = new List<string>()
            };
        }

        /// <summary>
        /// Tries to parse a common flag (--threads, --cpu, --memory, --recursive, --no-recursive,
        /// --status, --rip-log).
        /// Returns true if the flag was consumed. Advances index i if the flag has a value.
        /// Sets errorMsg if parsing fails (caller should return Error(errorMsg)).
        /// </summary>
        static bool TryParseCommonFlag(string[] args, ref int i, ref CommonFlags flags, out string? errorMsg)
        {
            errorMsg = null;
            switch (args[i].ToLowerInvariant())
            {
                case "--threads" when i + 1 < args.Length:
                    if (int.TryParse(args[++i], out int t) && t is >= 1 and <= 32) flags.Threads = t;
                    else { errorMsg = $"Invalid value for --threads: {args[i]}"; return true; }
                    return true;
                case "--cpu" when i + 1 < args.Length:
                    try { flags.Threads = ParseCpuPreset(args[++i]); }
                    catch (ArgumentException ex) { errorMsg = ex.Message; }
                    return true;
                case "--memory" when i + 1 < args.Length:
                    try { flags.MemoryLimitMb = ParseMemoryPreset(args[++i]); }
                    catch (ArgumentException ex) { errorMsg = ex.Message; }
                    return true;
                case "--no-recursive":
                    flags.Recursive = false;
                    return true;
                case "--strict":
                    flags.Strict = true;
                    return true;
                case "--recursive" or "-r":
                    flags.Recursive = true;
                    return true;
                case "--status" when i + 1 < args.Length:
                    flags.StatusFilter = args[++i].ToLowerInvariant();
                    if (!ParseStatus(flags.StatusFilter).HasValue)
                        errorMsg = $"Unknown status: {args[i]}";
                    return true;
                case "--threads" or "--cpu" or "--memory" or "--status":
                    errorMsg = $"Missing value for {args[i]}.";
                    return true;
                case "--rip-log" or "--riplog":
                    flags.RipLog = true;
                    return true;
                default:
                    if (!args[i].StartsWith("-"))
                    {
                        flags.Paths.Add(args[i]);
                        return true;
                    }
                    return false;
            }
        }

        static int Error(string message)
        {
            SetColor(ConsoleColor.Red);
            WriteWrapped(Console.Error, $"Error: {message}", Console.IsErrorRedirected);
            ResetColor();
            return 1;
        }

        static void SetColor(ConsoleColor color)
        {
            if (_noColor || _theme.Monochrome) return;
            if (UseTrueColor()) Console.Write(RoleFor(_theme, color).Escape);
            else Console.ForegroundColor = NearestConsoleColor(RoleFor(_theme, color));
        }

        static void ResetColor()
        {
            if (_noColor) return;
            // In 24-bit mode colours are escape codes only, so the console's own colour was never
            // changed; skipping ResetColor saves a system call per coloured span.
            if (UseTrueColor()) { Console.Write("[0m"); return; }
            Console.ResetColor();
        }

        static void ColorWrite(ConsoleColor color, string text)
        {
            SetColor(color);
            Console.Write(text);
            ResetColor();
        }

        static void ColorWriteLine(ConsoleColor color, string text)
        {
            SetColor(color);
            Console.WriteLine(text);
            ResetColor();
        }

        static void WriteProgress(string text)
        {
            try
            {
                int width = Console.WindowWidth - 1;
                Console.Write($"\r{text.PadRight(width)}");
            }
            catch
            {
                Console.Write($"\r{text}");
            }
        }

    }
}
