using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    private static Task<AvailableUpdate?>? _cliReleaseTask;
    private static Task<SafetyAdvisory[]>? _cliAdvisoryTask;
    private static readonly CancellationTokenSource _cliUpdateCancellation = new();
    private static bool _cliReleaseNoticePrinted, _cliAdvisoriesPrinted, _cliUpdatesSuppressed, _cliNoAuto, _cliNoAdvisories;
    private static StagedUpdate? _manualCliUpdate;

    // A cached advisory feed younger than this is used without a request. A failed or stale fetch
    // is retried at most once an hour, and the release check runs at most once a day, so a script
    // calling the CLI in a loop no longer waits on the network every time.
    static readonly TimeSpan AdvisoryCacheAge = TimeSpan.FromHours(6);
    static readonly TimeSpan AdvisoryRetryInterval = TimeSpan.FromHours(1);
    static readonly TimeSpan ReleaseCheckInterval = TimeSpan.FromHours(24);
    static readonly TimeSpan UpdateWaitBudget = TimeSpan.FromSeconds(2);
    private static bool _cliUpdateFetchStarted;

    static string UpdateStampPath => AppPaths.AppDataPath("cli-update-check.txt");

    /// <summary>True when the last attempt is missing, older than <paramref name="interval"/>, or in the future (clock change).</summary>
    internal static bool UpdateCheckDue(DateTime? last, DateTime now, TimeSpan interval) =>
        last is not { } at || at > now || now - at >= interval;

    internal static DateTime? ReadUpdateStamp(string path, string key)
    {
        try
        {
            if (!File.Exists(path)) return null;
            foreach (string line in File.ReadLines(path))
            {
                int eq = line.IndexOf('=');
                if (eq > 0 && line[..eq].Trim() == key
                    && long.TryParse(line[(eq + 1)..].Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long ticks)
                    && ticks > 0 && ticks <= DateTime.MaxValue.Ticks)
                    return new DateTime(ticks, DateTimeKind.Utc);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    internal static void WriteUpdateStamp(string path, string key, DateTime when)
    {
        try
        {
            var lines = File.Exists(path) ? File.ReadAllLines(path).Where(l => !l.StartsWith(key + "=", StringComparison.Ordinal)).ToList() : new List<string>();
            lines.Add(key + "=" + when.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + ".tmp";
            File.WriteAllLines(temp, lines);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Starts the release and advisory checks without waiting for them; <see cref="FinishCliUpdatesAsync"/>
    /// collects them after the command.
    /// </summary>
    private static Task StartCliUpdatesAsync(string[] args) => StartCliUpdatesCoreAsync(args, force: false);

    /// <summary>The updates command: skips the throttle and waits, so its status reflects a fresh answer.</summary>
    private static Task ForceCliUpdateCheckAsync() => StartCliUpdatesCoreAsync([], force: true);

    private static async Task StartCliUpdatesCoreAsync(string[] args, bool force)
    {
        _cliUpdatesSuppressed |= HasGlobalSwitch(args, "--no-update-check") || HasGlobalSwitch(args, "--offline") || UpdatePreferences.Read().Offline;
        _cliNoAuto |= HasGlobalSwitch(args, "--no-auto-update");
        _cliNoAdvisories |= HasGlobalSwitch(args, "--no-advisories");
        if (_cliUpdatesSuppressed) return;
        UpdatePreferences.Initialize();
        var policy = UpdatePreferences.Read();
        var now = DateTime.UtcNow;
        string stamps = UpdateStampPath;

        if (_cliReleaseTask == null)
        {
            bool eligible = policy.CheckForUpdates && OperatingSystem.IsWindows()
                && UpdateInstallation.IsProductExecutable("cli", Environment.ProcessPath ?? "");
            if (eligible && (force || UpdateCheckDue(ReadUpdateStamp(stamps, "release"), now, ReleaseCheckInterval)))
            {
                _cliUpdateFetchStarted = true;
                _cliReleaseTask = Task.Run(async () =>
                {
                    var found = await UpdateCoordinator.FindAsync("cli", Environment.ProcessPath!, _cliUpdateCancellation.Token);
                    // FindAsync returns null for both "nothing newer" and "failed"; only a completed
                    // check without cancellation counts, so a killed request is retried next run.
                    if (!_cliUpdateCancellation.IsCancellationRequested) WriteUpdateStamp(stamps, "release", DateTime.UtcNow);
                    return found;
                });
            }
            else _cliReleaseTask = Task.FromResult<AvailableUpdate?>(null);
        }

        if (_cliAdvisoryTask == null)
        {
            if (_cliNoAdvisories || !policy.Advisories)
                _cliAdvisoryTask = Task.FromResult<SafetyAdvisory[]>([]);
            else if (!force && UpdateCoordinator.CachedAdvisories("cli", GetVersion(), AdvisoryCacheAge) is { } cached)
                _cliAdvisoryTask = Task.FromResult(cached);
            else if (force || UpdateCheckDue(ReadUpdateStamp(stamps, "advisories"), now, AdvisoryRetryInterval))
            {
                _cliUpdateFetchStarted = true;
                WriteUpdateStamp(stamps, "advisories", now);
                _cliAdvisoryTask = Task.Run(() => UpdateCoordinator.AdvisoriesAsync("cli", GetVersion(), _cliUpdateCancellation.Token));
            }
            // Retried recently and still no fresh feed: show what the last day's cache holds, as AdvisoriesAsync does on failure.
            else _cliAdvisoryTask = Task.FromResult(UpdateCoordinator.CachedAdvisories("cli", GetVersion(), TimeSpan.FromDays(1)) ?? []);
        }

        if (force) await WaitForCliUpdatesAsync();
        PrintCliUpdateNotices();
    }

    private static async Task WaitForCliUpdatesAsync()
    {
        if (!_cliUpdateFetchStarted || _cliReleaseTask == null || _cliAdvisoryTask == null) return;
        try { await Task.WhenAll(_cliReleaseTask, _cliAdvisoryTask).WaitAsync(UpdateWaitBudget); } catch { }
    }

    private static void PrintCliUpdateNotices()
    {
        var policy = UpdatePreferences.Read();
        if (!_cliReleaseNoticePrinted && _cliReleaseTask?.IsCompletedSuccessfully == true)
        {
            _cliReleaseNoticePrinted = true;
            if (policy is { CheckForUpdates: true, Offline: false }
                && UpdateMetadata.VersionOf(UpdateChecker.LatestVersion) > UpdateMetadata.VersionOf(GetVersion()))
                WriteUpdateAnnouncement(Console.Error, UpdateChecker.LatestVersion!, GetVersion(), UpdateChecker.LatestAnnouncement);
        }
        if (!_cliAdvisoriesPrinted && _cliAdvisoryTask?.IsCompletedSuccessfully == true)
        {
            _cliAdvisoriesPrinted = true;
            if (!_cliNoAdvisories && policy is { Advisories: true, Offline: false })
            foreach (var notice in _cliAdvisoryTask.Result)
            {
                Console.Error.WriteLine($"[{notice.Category.ToUpperInvariant()}] {notice.Title}");
                Console.Error.WriteLine(notice.Message); Console.Error.WriteLine(notice.Action);
                Console.Error.WriteLine("Update information: " + UpdateMetadata.ReleasesUrl);
            }
        }
    }

    private static async Task FinishCliUpdatesAsync()
    {
        try
        {
            // Only a run that actually started a request waits, and only after its own output.
            await WaitForCliUpdatesAsync();
            PrintCliUpdateNotices();
            if (!OperatingSystem.IsWindows() || (_cliUpdatesSuppressed && _manualCliUpdate == null)) return;
            var staged = _manualCliUpdate;
            bool manual = staged != null;
            if (!manual && !_cliNoAuto && UpdatePreferences.Read() is { AutomaticUpdates: true, Offline: false })
            {
                staged = UpdateCoordinator.ReadStaged("cli", Environment.ProcessPath!);
                if (staged == null && _cliReleaseTask?.IsCompletedSuccessfully == true && _cliReleaseTask.Result is { } available)
                    staged = UpdateCoordinator.QueueForDownload(available, "cli", Environment.ProcessPath!);
            }
            if (staged != null && UpdateInstallation.TryStart(staged, false, [], manual && !Console.IsInputRedirected && !Console.IsErrorRedirected,
                    manual: manual, downloadPending: !manual))
                Console.Error.WriteLine("AudioAuditor will apply the verified update after active CLI commands exit.");
            else if (staged != null && !manual) Console.Error.WriteLine("A verified update is staged. It will be retried when it can be applied safely.");
            var result = UpdateInstallation.TakeResult("cli");
            if (result != null) Console.Error.WriteLine(result.Message);
        }
        catch { }
        finally { _cliUpdateCancellation.Cancel(); }
    }

    private static async Task<int> RunUpdateCommand(string[] args, bool install)
    {
        if (args.Contains("--help") || args.Contains("-h"))
        {
            Console.WriteLine("audioauditor updates [status | auto on|off | advisories on|off]");
            Console.WriteLine("audioauditor update [--yes]   Download and apply a signed Windows update after this command exits.");
            WriteWrapped(Console.Out, "Automatic updates are optional. --no-auto-update skips automatic installation; --no-advisories skips safety notices.");
            Console.WriteLine("--no-update-check suppresses background update services; --offline also prevents manual update downloads.");
            return 0;
        }
        if (!install)
        {
            if (args.Length == 2 && args[1] is "on" or "off" && args[0] is "auto" or "advisories")
            {
                if (args[0] == "auto") UpdatePreferences.SetAutomatic(args[1] == "on");
                else UpdatePreferences.SetAdvisories(args[1] == "on");
            }
            else if (args.Length > 0 && (args.Length != 1 || args[0] != "status"))
            { Console.Error.WriteLine("Use updates status, updates auto on|off, or updates advisories on|off."); return 1; }
            UpdatePreferences.Initialize();
            var policy = UpdatePreferences.Read();
            Console.WriteLine($"Update checks: {policy.CheckForUpdates}; automatic updates: {policy.AutomaticUpdates}; safety advisories: {policy.Advisories}; offline: {policy.Offline}");
            if (!OperatingSystem.IsWindows()) Console.WriteLine("Automatic installation is currently available on Windows. Linux portable downloads remain available.");
            if (args is ["auto", "on"]) { _cliReleaseTask = null; _cliReleaseNoticePrinted = false; await ForceCliUpdateCheckAsync(); }
            if (args is ["advisories", "on"]) { _cliAdvisoryTask = null; _cliAdvisoriesPrinted = false; await ForceCliUpdateCheckAsync(); }
            return 0;
        }
        if (args.Any(arg => arg != "--yes")) { Console.Error.WriteLine("Use audioauditor update [--yes]."); return 1; }
        if (!UpdateInstallation.CanRunHelper) { Console.Error.WriteLine("Automatic installation requires a published Windows single-file build. " + UpdateMetadata.ReleasesUrl); return 1; }
        if (UpdatePreferences.Read().Offline) { Console.Error.WriteLine("Offline mode is enabled. Change it before downloading an update."); return 1; }
        var available = await UpdateCoordinator.FindAsync("cli", Environment.ProcessPath!, manual: true);
        if (available == null) { Console.WriteLine("No newer signed Windows CLI update is available. " + UpdateMetadata.ReleasesUrl); return 0; }
        if (!args.Contains("--yes"))
        {
            if (Console.IsInputRedirected) { Console.Error.WriteLine("Use --yes to authorize this update in an unattended command."); return 1; }
            Console.Error.Write($"Download AudioAuditor CLI {available.Manifest.Version} and apply it after exit? [y/N] ");
            if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase)) return 0;
        }
        _manualCliUpdate = await UpdateCoordinator.StageAsync(available, "cli", Environment.ProcessPath!, manual: true);
        if (_manualCliUpdate == null) { Console.Error.WriteLine("The update could not be downloaded and verified."); return 1; }
        Console.Error.WriteLine("The signed update is ready and will apply after this command exits."); return 0;
    }
}
