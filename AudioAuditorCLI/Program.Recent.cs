using System.Text.Json;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    internal sealed record CheckpointRecord(string Path, bool Managed, bool Finished, DateTime UpdatedUtc, ScanJournal.Header Header);
    internal sealed record LastScan(ScanJournal.Header Header, string[] Controls);
    internal sealed record WorkHistory
    {
        public int Version { get; init; } = 1;
        public string[] Reports { get; init; } = [];
        public CheckpointRecord[] Checkpoints { get; init; } = [];
        public LastScan? LastScan { get; init; }
    }
    static string WorkPath => AppPaths.AppDataPath("cli-work.json");
    static string RecoveryDirectory => AppPaths.AppDataPath("cli-checkpoints");
    static readonly object WorkLock = new();

    internal static WorkHistory ReadWorkHistory(string path)
    {
        if (!File.Exists(path)) return new();
        var work = JsonSerializer.Deserialize<WorkHistory>(File.ReadAllText(path)) ?? throw new InvalidDataException("Recent work is empty.");
        if (work.Version != 1 || work.Reports == null || work.Checkpoints == null
            || work.Reports.Any(string.IsNullOrWhiteSpace)
            || work.Checkpoints.Any(c => c == null || string.IsNullOrWhiteSpace(c.Path) || c.Header == null))
            throw new InvalidDataException("Recent work contains unsupported values.");
        foreach (var checkpoint in work.Checkpoints) ScanJournal.ValidateHeader(checkpoint.Header);
        if (work.LastScan is { } last)
        {
            if (last.Header == null || last.Controls == null) throw new InvalidDataException("The previous scan settings are incomplete.");
            ScanJournal.ValidateHeader(last.Header);
            if (ValidateOptionValues(last.Controls) is { } error) throw new InvalidDataException(error);
            var flags = CommonFlags.Default();
            for (int i = 0; i < last.Controls.Length; i++)
            {
                if (last.Controls[i] is not ("--threads" or "--memory")
                    || !TryParseCommonFlag(last.Controls, ref i, ref flags, out error) || error != null)
                    throw new InvalidDataException("The previous scan resource settings are unsupported.");
            }
        }
        return work;
    }

    static void UpdateWork(Func<WorkHistory, WorkHistory> update)
    {
        try
        {
            lock (WorkLock) AtomicWriteText(WorkPath, JsonSerializer.Serialize(update(ReadWorkHistory(WorkPath)), PreferenceJson));
        }
        catch (Exception e) when (IsPreferenceReadError(e))
        { Console.Error.WriteLine("Could not save recent work: " + e.Message); }
    }

    static void RememberReport(string path) => UpdateWork(w => w with
    { Reports = new[] { Path.GetFullPath(path) }.Concat(w.Reports).Distinct(PathComparer).Take(10).ToArray() });

    static void RememberScanTargets(IEnumerable<string> paths)
    {
        var targets = paths.Select(Path.GetFullPath).Concat(_ui.RecentTargets).Distinct(PathComparer).Take(10).ToArray();
        _ui = _ui with { RecentTargets = targets };
        if (_ignoreSavedUi || _uiLoadError != null) return;
        try { SaveRecentTargets(UiPath, targets); }
        catch (Exception e) when (IsPreferenceReadError(e))
        { Console.Error.WriteLine("Could not save recent targets: " + e.Message); }
    }

    static ScanJournal.Header ScanHeader(CommonFlags cf, AnalysisSettingsSnapshot settings, bool cosmic, bool openAi = false, bool resemble = false) => new()
    {
        Schema = openAi || resemble ? 3 : 2,
        Inputs = cf.Paths.Select(Path.GetFullPath).ToArray(), Settings = settings, Cosmic = cosmic, OpenAi = openAi, Resemble = resemble,
        Recursive = cf.Recursive, RipLog = cf.RipLog, Strict = cf.Strict,
        TrueHdSelection = new(TrueHdAudio.ScopeSelection.TrackIndex, TrueHdAudio.ScopeSelection.Presentation ?? 3),
        Fingerprint = settings.CacheFingerprint + "|cosmic=" + cosmic + "|ripLog=" + cf.RipLog
            + (ScanCacheService.DetectorRulesRevision > 0 ? "|rules=" + ScanCacheService.DetectorRulesRevision : "")
            + (openAi || resemble ? "|openai=" + openAi + "|resemble=" + resemble : "")
    };

    static void RememberScan(ScanJournal.Header header, CommonFlags cf)
    {
        RememberScanTargets(header.Inputs);
        UpdateWork(w => w with { LastScan = new(header, ["--threads", cf.Threads.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--memory", cf.MemoryLimitMb > 0 ? cf.MemoryLimitMb.ToString(System.Globalization.CultureInfo.InvariantCulture) : "auto"]) });
    }

    static void TrackCheckpoint(string path, ScanJournal.Header header, bool managed, bool finished)
    {
        string full = Path.GetFullPath(path);
        UpdateWork(w => w with { Checkpoints = new[] { new CheckpointRecord(full, managed, finished, DateTime.UtcNow, header) }
            .Concat(w.Checkpoints.Where(c => !PathComparer.Equals(c.Path, full))).ToArray() });
    }

    static bool KnownManagedCheckpoint(string path)
    {
        try { return ReadWorkHistory(WorkPath).Checkpoints.Any(c => c.Managed && PathComparer.Equals(c.Path, Path.GetFullPath(path))); }
        catch (Exception e) when (IsPreferenceReadError(e)) { return false; }
    }

    internal static CheckpointRecord[] ExpiredCheckpoints(IEnumerable<CheckpointRecord> checkpoints) => checkpoints
        .Where(c => c.Managed && c.Finished).OrderByDescending(c => c.UpdatedUtc).Skip(10).ToArray();

    internal static bool IsManagedCheckpointPath(string path, string directory)
    {
        string full = Path.GetFullPath(path);
        return PathComparer.Equals(Path.GetDirectoryName(full), Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)))
            && Path.GetFileName(full).StartsWith("scan-", StringComparison.Ordinal) && full.EndsWith(".jsonl", StringComparison.Ordinal);
    }

    static void PruneCheckpoints()
    {
        foreach (var checkpoint in ExpiredCheckpoints(ReadWorkHistory(WorkPath).Checkpoints))
        {
            if (!IsManagedCheckpointPath(checkpoint.Path, RecoveryDirectory)) continue;
            try
            {
                File.Delete(checkpoint.Path);
                UpdateWork(w => w with { Checkpoints = w.Checkpoints.Where(c => !PathComparer.Equals(c.Path, checkpoint.Path)).ToArray() });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine("Could not remove old checkpoint: " + e.Message); }
        }
    }

    sealed class AutomaticCheckpoint : IDisposable
    {
        readonly object gate = new();
        readonly string path;
        readonly ScanJournal.Header header;
        ScanJournal? journal;
        bool failed;
        AutomaticCheckpoint(string path, ScanJournal.Header header) { this.path = path; this.header = header; journal = new ScanJournal(path, header); }
        internal static AutomaticCheckpoint? Create(ScanJournal.Header header)
        {
            try
            {
                Directory.CreateDirectory(RecoveryDirectory);
                string path = Path.Combine(RecoveryDirectory, "scan-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".jsonl");
                var checkpoint = new AutomaticCheckpoint(path, header);
                TrackCheckpoint(path, header, true, false);
                return checkpoint;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { Console.Error.WriteLine("Recovery is unavailable for this scan: " + e.Message); return null; }
        }
        internal void Append(AudioQualityChecker.Models.AudioFileInfo row, long length, DateTime written)
            => Append(row, length, written, header.Fingerprint);
        internal void AppendLocal(AudioQualityChecker.Models.AudioFileInfo row, long length, DateTime written)
            => Append(row, length, written, header.Cosmic || header.RipLog ? header.Fingerprint + "|pending-finalization" : header.Fingerprint);
        void Append(AudioQualityChecker.Models.AudioFileInfo row, long length, DateTime written, string fingerprint)
        {
            lock (gate)
            {
                if (journal == null || failed) return;
                try { journal.Append(row, length, written, fingerprint); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { failed = true; Console.Error.WriteLine("Recovery checkpoint could not be updated: " + e.Message); }
            }
        }
        internal void Finish(bool finished)
        {
            lock (gate)
            {
                try { journal?.Dispose(); journal = null; }
                catch (IOException e) { failed = true; Console.Error.WriteLine("Recovery checkpoint could not be finalized: " + e.Message); }
                TrackCheckpoint(path, header, true, finished && !failed);
                // A finished scan needs no recovery; only an interrupted one names its checkpoint.
                if (!finished && !failed) Console.Error.WriteLine("Recovery checkpoint: " + path + " (Recent work → checkpoints)");
                if (finished && !failed)
                    try { PruneCheckpoints(); }
                    catch (Exception e) when (IsPreferenceReadError(e)) { Console.Error.WriteLine("Checkpoint cleanup failed: " + e.Message); }
            }
        }
        public void Dispose() { if (journal != null) Finish(false); }
    }

    static bool AutomaticRecovery(string[] args) => CanUseLiveTerminal() && !args.Any(a => a is "--json" or "--jsonl" or "--help" or "-h");

    static string? RecentWorkScreen()
    {
        if (!RequireNavigationTerminal()) return null;
        while (true)
        {
            var work = ReadWorkHistory(WorkPath);
            var targets = _ui.RecentTargets;
            var labels = new List<string> { "Rerun last scan", "Open another checkpoint…", "Clear recent folders and reports" };
            labels.AddRange(targets.Select(p => "Scan / " + p + (!File.Exists(p) && !Directory.Exists(p) ? " (missing)" : "")));
            labels.AddRange(work.Reports.Select(p => "Report / " + p + (!File.Exists(p) ? " (missing)" : "")));
            labels.AddRange(work.Checkpoints.Select(c => "Checkpoint / " + (c.Finished ? "finished" : "interrupted or active") + " / " + c.Path + (!File.Exists(c.Path) ? " (missing)" : "")));
            int choice = Choose("Recent work", labels);
            if (choice < 0) return null;
            if (choice == 0)
            {
                if (work.LastScan == null) { ShowText("No previous scan", "Run a scan first."); continue; }
                return ReviewCommand(["recent", "rerun"], JsonSerializer.Serialize(work.LastScan.Header.Settings, PreferenceJson));
            }
            if (choice == 1)
            {
                string? path = ReadScreenInput("Open checkpoint", "Path to a scan journal created with --checkpoint");
                if (string.IsNullOrWhiteSpace(path)) continue;
                var header = ScanJournal.Inspect(path);
                TrackCheckpoint(path, header, false, false);
                return ReviewCommand(["scan", "--resume", Path.GetFullPath(path)]);
            }
            if (choice == 2)
            {
                if (Choose("Clear history? Checkpoint files will be kept.", ["Cancel", "Clear history"]) == 1)
                {
                    if (!_ignoreSavedUi && _uiLoadError == null)
                    {
                        try { SaveRecentTargets(UiPath, []); }
                        catch (Exception e) when (IsPreferenceReadError(e))
                        { Console.Error.WriteLine("Could not clear saved recent targets: " + e.Message); }
                    }
                    _ui = _ui with { RecentTargets = [] };
                    UpdateWork(w => w with { Reports = [] });
                }
                continue;
            }
            choice -= 3;
            if (choice < targets.Length) return ReviewCommand(["scan", targets[choice]]);
            choice -= targets.Length;
            if (choice < work.Reports.Length) return ReviewCommand(["report", work.Reports[choice]]);
            var checkpoint = work.Checkpoints[choice - work.Reports.Length];
            int action = Choose("Checkpoint", ["Resume", "Show scan settings", "Remove from history", "Delete automatic checkpoint file"]);
            if (action == 0) { _ = ScanJournal.Inspect(checkpoint.Path); return ReviewCommand(["scan", "--resume", checkpoint.Path]); }
            if (action == 1) ShowText("Checkpoint settings", JsonSerializer.Serialize(ScanJournal.Inspect(checkpoint.Path), PreferenceJson));
            if (action == 2) UpdateWork(w => w with { Checkpoints = w.Checkpoints.Where(c => c.Path != checkpoint.Path).ToArray() });
            if (action == 3)
            {
                if (!checkpoint.Managed || !IsManagedCheckpointPath(checkpoint.Path, RecoveryDirectory))
                { ShowText("User-created checkpoint", "Remove its history entry or manage the file outside AudioAuditor."); continue; }
                if (Choose("Delete checkpoint? This removes recovery data.", ["Cancel", "Delete file"]) == 1)
                {
                    using (File.Open(checkpoint.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                    File.Delete(checkpoint.Path);
                    UpdateWork(w => w with { Checkpoints = w.Checkpoints.Where(c => c.Path != checkpoint.Path).ToArray() });
                }
            }
        }
    }

    static async Task<int> RunRecent(string[] args)
    {
        if (args.Contains("--help")) { WriteWrapped(Console.Out, "recent [list | rerun]\nBrowse recent targets, reports and checkpoints. rerun repeats the last local scan settings; repeat remote flags explicitly to authorize uploads."); return 0; }
        if (args.FirstOrDefault() == "rerun")
        {
            if (args.Skip(1).Any(a => a is not ("--cosmic" or "--openai" or "--resemble"))) return Error("Use recent rerun [--cosmic] [--openai] [--resemble].");
            var last = ReadWorkHistory(WorkPath).LastScan;
            if (last == null) return Error("No previous scan is available.");
            var header = last.Header;
            var previous = _profileSnapshot;
            _profileSnapshot = header.Settings;
            using var selection = TrueHdAudio.BeginScope(header.TrueHdSelection?.TrackIndex, header.TrueHdSelection?.Presentation);
            try
            {
                var scanArgs = header.Inputs.Concat(last.Controls).Concat(new[] { header.Recursive ? "--recursive" : "--no-recursive" })
                    .Concat(header.RipLog ? new[] { "--rip-log" } : []).Concat(header.Strict ? new[] { "--strict" } : []).Concat(args.Skip(1)).ToArray();
                var ui = _ui; _ui = _ui with { ScanProfile = null };
                try { return await RunAnalyze(scanArgs); }
                finally { _ui = ui with { RecentTargets = _ui.RecentTargets }; }
            }
            finally { _profileSnapshot = previous; }
        }
        if (args.Length == 0 && CanUseLiveTerminal())
        {
            string? command = RecentWorkScreen();
            return command == null ? 0 : await RunReviewedCommand(command);
        }
        if (args.Length > 0 && args[0] != "list") return Error("Use recent [list | rerun].");
        var work = ReadWorkHistory(WorkPath);
        foreach (string target in _ui.RecentTargets) Console.WriteLine("Target: " + target);
        foreach (string report in work.Reports) Console.WriteLine("Report: " + report);
        foreach (var checkpoint in work.Checkpoints) Console.WriteLine("Checkpoint (" + (checkpoint.Finished ? "finished" : "interrupted or active") + "): " + checkpoint.Path);
        return 0;
    }
}
