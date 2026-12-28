using System.Threading.Channels;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    // ═══════════════════════════════════════════
    //  watch <folder>: scan audio as it lands
    // ═══════════════════════════════════════════

    const string WatchHelp = """
USAGE: audioauditorcli watch <folder> [options]
Keep running and scan each audio file that appears in the folder, printing one line per file.
Downloads are picked up once they finish (a .part or .crdownload file renamed to its final name).
In a terminal, press / to search everything scanned so far, or q to stop. Ctrl+C also stops.

OPTIONS:
  --no-recursive    Watch only the folder itself, not its subfolders
  --threads <n>     Threads per file (default: auto)
  Analysis toggles such as --thorough, --fast, --no-ai and --defects work as they do for scan.
""";

    internal sealed class WatchQueue(int capacity)
    {
        internal const string Rescan = "";
        readonly object _gate = new();
        readonly HashSet<string> _queued = new(PathComparer);
        readonly Channel<string> _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.Wait
        });
        bool _rescanPending, _rescanQueued, _changed;
        string? _active;

        internal void Enqueue(string path)
        {
            lock (_gate)
            {
                if (PathComparer.Equals(_active, path)) { _changed = true; return; }
                if (_queued.Contains(path)) return;
                if (_channel.Writer.TryWrite(path)) _queued.Add(path);
                else RequestRescan();
            }
        }

        internal void RequestRescan()
        {
            lock (_gate)
            {
                _rescanPending = true;
                QueueRescan();
            }
        }

        void QueueRescan()
        {
            if (_rescanPending && !_rescanQueued)
                _rescanQueued = _channel.Writer.TryWrite(Rescan);
        }

        internal async IAsyncEnumerable<string> ReadAllAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await foreach (string path in _channel.Reader.ReadAllAsync(token))
            {
                lock (_gate)
                {
                    if (path == Rescan) _rescanPending = _rescanQueued = false;
                    else QueueRescan();
                }
                yield return path;
            }
        }

        internal void BeginAudio(string path)
        {
            lock (_gate) { _active = path; _changed = false; }
        }

        internal bool FinishAudio(string path, bool wasQueued)
        {
            lock (_gate)
            {
                _active = null;
                if (wasQueued) _queued.Remove(path);
                return _changed;
            }
        }

        internal void FinishDirectory(string path)
        {
            lock (_gate) _queued.Remove(path);
        }

        internal void Complete() => _channel.Writer.TryComplete();
    }

    internal static bool IsWatchStage(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path.AsSpan());
        const string edit = ".audioauditor-edit-";
        if (stem.StartsWith(edit, StringComparison.Ordinal) && Guid.TryParseExact(stem[edit.Length..], "N", out _)) return true;
        int gain = stem.LastIndexOf(".aa-gain-", StringComparison.Ordinal);
        if (gain > 0 && Guid.TryParseExact(stem[(gain + 9)..], "N", out _)) return true;
        int partial = stem.LastIndexOf(".aa-partial-", StringComparison.Ordinal);
        return partial > 0 && stem.Length == partial + 20 && stem[^8..].IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
    }

    static async Task<int> RunWatch(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help")) { WriteHelp(WatchHelp); return 0; }
        if (ValidateOptionValues(args) is { } invalid) return Error(invalid);
        var flags = CommonFlags.Default();
        var settings = CreateAnalysisSettingsSnapshot();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].ToLowerInvariant() is "--memory" or "--strict" or "--status" or "--rip-log" or "--riplog")
                return Error($"watch does not support {args[i]}. Use scan for this option.");
            if (TryParseCommonFlag(args, ref i, ref flags, out var flagError)) { if (flagError != null) return Error(flagError); continue; }
            if (TryParseDefectSensitivity(args, ref i, ref settings, out var defectError)) { if (defectError != null) return Error(defectError); continue; }
            if (TryApplyAnalysisToggle(args[i], ref settings, out bool cosmic))
            {
                if (cosmic) return Error("watch does not upload files. Use scan --cosmic on the folder instead.");
                continue;
            }
            return Error("Unknown watch option: " + args[i]);
        }
        if (flags.Paths.Count != 1) return Error("Specify one folder to watch.");
        string folder = Path.GetFullPath(flags.Paths[0].Trim('"'));
        if (!Directory.Exists(folder)) return Error("Folder not found: " + folder);

        LoadCliCache();
        var scanned = new List<AudioFileInfo>();
        RememberSession(scanned, new[] { folder }, scanned);
        var deferred = new List<AudioFileInfo>();
        var printed = new Dictionary<string, (long Length, DateTime Written)>(PathComparer);
        var printLock = new object();
        bool searchOpen = false;

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += cancel;
        var queue = new WatchQueue(1024);
        var retryGate = new SemaphoreSlim(4);
        var retrying = new HashSet<string>(PathComparer);
        var retryTasks = new List<Task>();
        var retryLock = new object();
        void Enqueue(string path, bool changed = false)
        {
            bool isDirectory = Directory.Exists(path);
            if (isDirectory && (changed || !flags.Recursive)) return;
            if (!isDirectory && (IsWatchStage(path) || !SupportedExtensions.Contains(Path.GetExtension(path)))) return;
            queue.Enqueue(path);
        }

        using var watcher = new FileSystemWatcher(folder)
        {
            IncludeSubdirectories = flags.Recursive,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
            InternalBufferSize = 64 * 1024
        };
        watcher.Created += (_, e) => Enqueue(e.FullPath);
        watcher.Changed += (_, e) => Enqueue(e.FullPath, changed: true);
        watcher.Renamed += (_, e) => Enqueue(e.FullPath);
        // The event buffer overflowed and some names were lost: walk the folder once. Files already
        // scanned are cache hits and are not printed again.
        watcher.Error += (_, _) => queue.RequestRescan();
        watcher.EnableRaisingEvents = true;

        void Show(AudioFileInfo row)
        {
            scanned.Add(row);
            var layout = LayoutRows(new[] { row }, OutputWidth(), _interactiveSession ? Math.Max(scanned.Count, 10) : 0);
            ColorWrite(ConsoleColor.DarkGray, DateTime.Now.ToString("HH:mm:ss"));
            PrintCompactRow(row, layout, scanned.Count);
        }

        bool IsUnchangedSincePrinted(string path)
        {
            try
            {
                var stat = new FileInfo(path);
                lock (printLock)
                    return stat.Exists && printed.TryGetValue(path, out var seen) && seen == (stat.Length, stat.LastWriteTimeUtc);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }

        void RetryWarning(string path, string message)
        {
            lock (printLock) Console.Error.WriteLine($"Warning: {TerminalFrame.HumanText(path)}: {message}");
        }

        void ScheduleRetry(string path)
        {
            lock (retryLock)
            {
                if (retrying.Contains(path)) return;
                if (!retryGate.Wait(0))
                {
                    RetryWarning(path, "the retry backlog is full; the file will be retried on its next change.");
                    return;
                }
                retrying.Add(path);
                retryTasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        if (await WaitUntilStable(path, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2),
                            TimeSpan.FromMinutes(10), cts.Token)) queue.Enqueue(path);
                        else if (File.Exists(path)) RetryWarning(path, "the file did not become readable within ten minutes.");
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
                    catch (Exception ex) { RetryWarning(path, "retry failed: " + ex.Message); }
                    finally
                    {
                        lock (retryLock)
                        {
                            retrying.Remove(path);
                            PruneCompletedRetries(retryTasks);
                        }
                        retryGate.Release();
                    }
                }, cts.Token));
            }
        }

        var worker = Task.Run(async () =>
        {
            long lastSave = Environment.TickCount64;
            async Task ProcessAudio(string path, bool wasQueued)
            {
                queue.BeginAudio(path);
                try
                {
                    // The rescan can find recordings that were already shown or still queued.
                    if (IsWatchStage(path) || IsUnchangedSincePrinted(path)) return;
                    if (!await WaitUntilStable(path, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(8), cts.Token))
                    {
                        if (File.Exists(path))
                        {
                            RetryWarning(path, "the file is still being written or cannot be read; retrying in the background.");
                            ScheduleRetry(path);
                        }
                        return;
                    }
                    if (AudioFileStamp.Capture(path) is not { } source || IsUnchangedSincePrinted(path)) return;

                    var results = AnalyzeFiles(new List<string> { path }, settings, flags.Threads, false, 0, out _, cancellationToken: cts.Token);
                    if (!source.IsCurrent()) { queue.Enqueue(path); return; }
                    lock (printLock)
                    {
                        printed[path] = (source.Length, source.LastWriteUtc);
                        foreach (var row in results.SelectMany(ExpandCliCueRows))
                        {
                            // The search bar reads the session list, so it is only changed while search is closed.
                            if (searchOpen) deferred.Add(row);
                            else Show(row);
                        }
                    }
                    if (Environment.TickCount64 - lastSave > 5 * 60_000) { SaveCliCache(); lastSave = Environment.TickCount64; }
                }
                finally
                {
                    if (queue.FinishAudio(path, wasQueued) && !cts.IsCancellationRequested
                        && File.Exists(path) && !IsUnchangedSincePrinted(path))
                        queue.Enqueue(path);
                }
            }

            await foreach (string path in queue.ReadAllAsync(cts.Token))
            {
                if (path == WatchQueue.Rescan || Directory.Exists(path))
                {
                    try
                    {
                        string directory = path == WatchQueue.Rescan ? folder : path;
                        foreach (string file in CollectFiles(new List<string> { directory }, flags.Recursive))
                        {
                            cts.Token.ThrowIfCancellationRequested();
                            await ProcessAudio(file, wasQueued: false);
                        }
                    }
                    finally { if (path != WatchQueue.Rescan) queue.FinishDirectory(path); }
                }
                else await ProcessAudio(path, wasQueued: true);
            }
        }, cts.Token);

        bool live = CanUseLiveTerminal();
        Console.WriteLine($"Watching {folder}{(flags.Recursive ? " and its subfolders" : "")} for new audio files.");
        ColorWriteLine(ConsoleColor.DarkGray, live
            ? ShortFooter(OutputWidth(), "watch.help", KeyBindings.Hint("watch.search") + " search", KeyBindings.Hint("watch.stop") + " stop")
            : "  Ctrl+C to stop.");
        try
        {
            while (!cts.IsCancellationRequested && !worker.IsCompleted)
            {
                if (!live || !Console.KeyAvailable) { await Task.Delay(50); continue; }
                var key = Console.ReadKey(intercept: true);
                string? action = KeyBindings.Resolve(key, KeyBindings.Watch);
                if (action == "watch.help")
                {
                    lock (printLock) searchOpen = true;
                    try { ShowContextHelp(KeyBindings.Watch, "New files continue scanning while help is open."); }
                    finally { lock (printLock) { searchOpen = false; foreach (var row in deferred) Show(row); deferred.Clear(); } }
                    continue;
                }
                if (key.Key == ConsoleKey.Escape || action == "watch.stop") break;
                if (action != "watch.search") continue;
                lock (printLock)
                {
                    if (scanned.Count == 0) { ColorWriteLine(ConsoleColor.DarkGray, "  Nothing scanned yet."); continue; }
                    searchOpen = true;
                }
                AudioFileInfo? chosen;
                try { chosen = LiveSearch(""); }
                finally
                {
                    lock (printLock)
                    {
                        searchOpen = false;
                        foreach (var row in deferred) Show(row);
                        deferred.Clear();
                    }
                }
                if (chosen != null) { Console.WriteLine(); PrintDetailedInfo(chosen); }
            }
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
            watcher.EnableRaisingEvents = false;
            cts.Cancel();
            queue.Complete();
            // A failure is read from worker.Exception below; it must not skip saving the cache.
            try { await worker; } catch (Exception) { }
            Task[] retries;
            lock (retryLock) retries = retryTasks.ToArray();
            try { await Task.WhenAll(retries); } catch (OperationCanceledException) { }
            retryGate.Dispose();
            SaveCliCache();
        }
        if (worker.Exception is { } failure) return Error("Watching stopped: " + failure.GetBaseException().Message);
        Console.WriteLine();
        Console.WriteLine($"Stopped watching. Scanned {scanned.Count:N0} file{(scanned.Count == 1 ? "" : "s")}.");
        if (scanned.Count > 0) PrintResultsSummary(scanned, folderHeadersShown: false);
        return 0;
    }

    internal static void PruneCompletedRetries(List<Task> tasks) => tasks.RemoveAll(task => task.IsCompleted);

    /// <summary>
    /// True once the file has kept the same size and modification time for <paramref name="quiet"/>
    /// and no other program still has it open for writing. False if it disappears or never settles.
    /// </summary>
    static async Task<bool> WaitUntilStable(string path, TimeSpan poll, TimeSpan quiet, TimeSpan giveUp, CancellationToken token)
    {
        var deadline = DateTime.UtcNow + giveUp;
        long length = -1;
        DateTime written = default, since = DateTime.UtcNow;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var stat = new FileInfo(path);
                if (!stat.Exists) return false;
                if (stat.Length != length || stat.LastWriteTimeUtc != written)
                {
                    (length, written, since) = (stat.Length, stat.LastWriteTimeUtc, DateTime.UtcNow);
                }
                else if (DateTime.UtcNow - since >= quiet)
                {
                    // FileShare.Read refuses the open while a writer still holds the file.
                    using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) { }
                    return true;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            await Task.Delay(poll, token);
        }
        return false;
    }
}
