using System.Globalization;
using System.Text.Json;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    internal sealed record ScanProfile(AnalysisSettingsSnapshot Settings, string[] Options);
    internal sealed record ResultView(string Sort = "name", bool Descending = false, bool GroupFolders = true,
        bool DetailsPane = false, string[]? Columns = null);
    internal sealed record NamedStore<T>(int Version, Dictionary<string, T> Entries);
    static AnalysisSettingsSnapshot? _profileSnapshot;
    static ResultView? _lastBrowserView;
    static string ProfilePath => AppPaths.AppDataPath("cli-profiles.json");
    static string ViewPath => AppPaths.AppDataPath("cli-views.json");
    static readonly JsonSerializerOptions PreferenceJson = new() { WriteIndented = true, IgnoreReadOnlyProperties = true };

    internal static Dictionary<string, T> ReadNamedStore<T>(string path)
    {
        if (!File.Exists(path)) return new(StringComparer.OrdinalIgnoreCase);
        var store = JsonSerializer.Deserialize<NamedStore<T>>(File.ReadAllText(path))
            ?? throw new InvalidDataException("The saved profile file is empty.");
        if (store.Version != 1 || store.Entries == null || store.Entries.Any(e => !ValidProfileName(e.Key) || e.Value == null))
            throw new InvalidDataException("The saved profile file contains unsupported values.");
        return new(store.Entries, StringComparer.OrdinalIgnoreCase);
    }

    internal static bool ValidProfileName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 64
        && name.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or ' ');

    static void WriteNamedStore<T>(string path, Dictionary<string, T> entries) =>
        AtomicWriteText(path, JsonSerializer.Serialize(new NamedStore<T>(1, entries), PreferenceJson));

    static void ClearSavedSelection(string kind, string name)
    {
        var persisted = ReadUiPreferences(UiPath);
        bool selected = string.Equals(kind == "profile" ? persisted.ScanProfile : persisted.View, name, StringComparison.OrdinalIgnoreCase);
        if (selected) AtomicWriteText(UiPath, JsonSerializer.Serialize(kind == "profile" ? persisted with { ScanProfile = null }
            : persisted with { View = null }, PreferenceJson));
    }

    static bool IsProfileScanOption(string option) => IsAnalysisOption(option)
        || option.ToLowerInvariant() is "--cpu" or "--memory" or "--threads" or "--recursive" or "-r" or "--no-recursive"
            or "--rip-log" or "--riplog" or "--truehd-track" or "--truehd-presentation";

    static ScanProfile BuildScanProfile(string[] args)
    {
        if (ValidateOptionValues(args) is { } missing) throw new ArgumentException(missing);
        var settings = CreateBaseAnalysisSettingsSnapshot();
        var flags = CommonFlags.Default();
        var operational = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i].ToLowerInvariant();
            if (!IsProfileScanOption(flag) || flag is "--cosmic" or "--shlabs")
                throw new ArgumentException("Profiles only accept local scan settings: " + args[i]);
            if (TryParseDefectSensitivity(args, ref i, ref settings, out string? error))
            { if (error != null) throw new ArgumentException(error); continue; }
            if (TryApplyAnalysisToggle(flag, ref settings, out _)) continue;
            if (flag == "--cutoff-allow")
            {
                if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hz) || hz <= 0)
                    throw new ArgumentException("Invalid frequency cutoff allowance.");
                settings = settings with { FrequencyCutoffAllowEnabled = true, FrequencyCutoffAllowHz = hz };
                continue;
            }
            int start = i;
            if (flag is "--truehd-track" or "--truehd-presentation")
            {
                if (!int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out int n)
                    || n < 0 || flag == "--truehd-presentation" && n > 3) throw new ArgumentException("Invalid TrueHD selection.");
            }
            else if (!TryParseCommonFlag(args, ref i, ref flags, out error)) throw new ArgumentException("Unsupported profile setting: " + flag);
            else if (error != null) throw new ArgumentException(error);
            operational.AddRange(args.Skip(start).Take(i - start + 1));
        }
        return new(settings, operational.ToArray());
    }

    static ScanProfile FindScanProfile(string name)
    {
        if (name.Equals("standard", StringComparison.OrdinalIgnoreCase)) return BuildScanProfile([]);
        if (name.Equals("thorough", StringComparison.OrdinalIgnoreCase)) return BuildScanProfile(["--thorough"]);
        var entries = ReadNamedStore<ScanProfile>(ProfilePath);
        if (!entries.TryGetValue(name, out var profile)) throw new ArgumentException("Unknown scan profile: " + name);
        if (profile.Settings == null || profile.Options == null || profile.Settings.Silence == null
            || !Enum.IsDefined(profile.Settings.AiDetectionMode) || !Enum.IsDefined(profile.Settings.AudioDefectSensitivity))
            throw new InvalidDataException("The scan profile contains unsupported values.");
        _ = BuildScanProfile(profile.Options);
        return profile;
    }

    static ResultView CurrentResultView() => _lastBrowserView ?? new(_ui.Sort, _ui.Descending, _ui.GroupFolders, _ui.DetailsPane, _ui.Columns);
    internal static UiPreferences ApplyResultView(UiPreferences ui, ResultView view)
    {
        if (ParseResultSort(view.Sort) == null || view.Columns?.Any(c => c == null || FindTableColumn(c) == null) == true)
            throw new InvalidDataException("The saved view contains unsupported values.");
        return ui with { Sort = view.Sort, Descending = view.Descending, GroupFolders = view.GroupFolders,
            DetailsPane = view.DetailsPane, Columns = view.Columns };
    }

    sealed class NamedOptionsScope : IDisposable
    {
        readonly UiPreferences previousUi = _ui;
        readonly AnalysisSettingsSnapshot? previousProfile = _profileSnapshot;
        readonly ResultSort? previousSort = _browserRequestedSort;
        readonly string[]? previousColumns = _tableColumns;
        bool restoreListing;
        IDisposable? selection;
        internal void SetSelection(IDisposable value) => selection = value;
        internal void UseViewListing()
        { restoreListing = true; _browserRequestedSort = null; _tableColumns = _ui.Columns; }
        public void Dispose()
        {
            selection?.Dispose();
            _ui = previousUi with { RecentTargets = _ui.RecentTargets }; _profileSnapshot = previousProfile;
            if (restoreListing) { _browserRequestedSort = previousSort; _tableColumns = previousColumns; }
        }
    }

    static IDisposable UseNamedOptions(string command, ref string[] args)
    {
        var scope = new NamedOptionsScope();
        try
        {
            if (args.Contains("--help") || args.Contains("-h")) return scope;
            string? profile = command is "scan" or "export" && !HasGlobalSwitch(args, "--from-report") ? _ui.ScanProfile : null;
            string? view = _ui.View;
            bool explicitProfile = HasGlobalSwitch(args, "--profile");
            bool explicitView = HasGlobalSwitch(args, "--view");
            var rest = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].ToLowerInvariant() is "--profile" or "--view")
                {
                    string option = args[i].ToLowerInvariant();
                    if (++i == args.Length || IsFlagToken(args[i])) throw new ArgumentException("Missing value for " + option);
                    if (option == "--profile") profile = args[i]; else view = args[i];
                }
                else rest.Add(args[i]);
            }
            if (HasGlobalSwitch(args, "--resume"))
            {
                if (explicitProfile) throw new ArgumentException("--resume uses checkpoint settings; omit --profile.");
                profile = null;
            }
            if (profile != null)
            {
                if (command is not ("scan" or "export") || HasGlobalSwitch(args, "--from-report"))
                    throw new ArgumentException("--profile requires scan or export from audio.");
                var selected = ReadNamedOption(() => FindScanProfile(profile), explicitProfile);
                if (selected != null)
                {
                    _profileSnapshot = selected.Settings;
                    rest.InsertRange(0, selected.Options);
                    var selection = TrueHdAudio.ScopeSelection;
                    if (selected.Options.Any(a => a is "--truehd-track" or "--truehd-presentation"))
                    {
                        if (selection.TrackIndex is { } track) rest.AddRange(["--truehd-track", track.ToString(CultureInfo.InvariantCulture)]);
                        if (selection.Presentation is { } presentation) rest.AddRange(["--truehd-presentation", presentation.ToString(CultureInfo.InvariantCulture)]);
                    }
                }
            }
            if (view != null)
            {
                var selectedUi = ReadNamedOption(() =>
                {
                    var entries = ReadNamedStore<ResultView>(ViewPath);
                    if (!entries.TryGetValue(view, out var selected)) throw new ArgumentException("Unknown display view: " + view);
                    return ApplyResultView(_ui, selected) with { View = view };
                }, explicitView);
                if (selectedUi != null)
                {
                    _ui = selectedUi;
                    if (command is "browse" or "results") scope.UseViewListing();
                }
            }
            args = rest.ToArray();
            if (args.Any(a => a is "--truehd-track" or "--truehd-presentation")) scope.SetSelection(ParseTrueHdOptions(ref args));
            return scope;
        }
        catch { scope.Dispose(); throw; }
    }

    static T? ReadNamedOption<T>(Func<T> read, bool explicitOption) where T : class
    {
        try { return read(); }
        catch (Exception e) when (!explicitOption && (IsPreferenceReadError(e) || e is ArgumentException))
        {
            if (_uiLoadError == null)
            {
                _uiLoadError = e.Message;
                Console.Error.WriteLine($"Ignoring a saved CLI profile or view. Repair cli-ui.json: {e.Message}");
            }
            return null;
        }
    }

    static int RunProfiles(string kind, string[] args)
    {
        if (args.Contains("--help") || args.Contains("-h"))
        {
            Console.WriteLine($"{kind} [list | show <name> | save <name> | use <name> | delete <name>]\n"
                + (kind == "profile" ? "save <name> [local scan options]; scan --profile <name> selects a profile.\n" : "save captures the current result layout; --view <name> selects it.\n")
                + "use applies for this session. Settings can save the selection as default.");
            return 0;
        }
        if (args.Length == 0 && CanUseLiveTerminal())
        {
            var names = kind == "profile" ? new[] { "standard", "thorough" }.Concat(ReadNamedStore<ScanProfile>(ProfilePath).Keys).ToArray()
                : ReadNamedStore<ResultView>(ViewPath).Keys.ToArray();
            int action = Choose(kind == "profile" ? "Scan profiles" : "Display views", ["Use", "Show", "Save current as…", "Delete"]);
            if (action < 0) return 0;
            if (action != 2 && names.Length == 0)
            {
                Console.WriteLine($"No saved {kind}s yet. Choose \"Save current as…\" first.");
                return 0;
            }
            string? name;
            if (action == 2) name = ReadScreenInput("Save " + kind, "Name (up to 64 letters, numbers, spaces, - or _)");
            else { int choice = Choose("Choose " + kind, names); name = choice < 0 ? null : names[choice]; }
            if (name == null) return 0;
            return RunProfiles(kind, [new[] { "use", "show", "save", "delete" }[action], name]);
        }
        string sub = args.FirstOrDefault()?.ToLowerInvariant() ?? "list";
        string nameArg = args.ElementAtOrDefault(1) ?? "";
        if (sub != "list" && !ValidProfileName(nameArg)) return Error("Specify a valid profile or view name.");
        if (kind == "profile")
        {
            var entries = ReadNamedStore<ScanProfile>(ProfilePath);
            switch (sub)
            {
                case "list": foreach (string n in new[] { "standard", "thorough" }.Concat(entries.Keys)) Console.WriteLine(n); return 0;
                case "show": Console.WriteLine(JsonSerializer.Serialize(FindScanProfile(nameArg), PreferenceJson)); return 0;
                case "use": _ = FindScanProfile(nameArg); _ui = _ui with { ScanProfile = nameArg }; break;
                case "save":
                    if (nameArg.Equals("standard", StringComparison.OrdinalIgnoreCase) || nameArg.Equals("thorough", StringComparison.OrdinalIgnoreCase)) return Error("Built-in profiles are read-only.");
                    entries[nameArg] = args.Length > 2 ? BuildScanProfile(args.Skip(2).ToArray())
                        : _ui.ScanProfile == null ? BuildScanProfile(LocalDefaultOptions()) : FindScanProfile(_ui.ScanProfile);
                    WriteNamedStore(ProfilePath, entries); break;
                case "delete": if (!entries.Remove(nameArg)) return Error("Unknown or built-in profile: " + nameArg); ClearSavedSelection(kind, nameArg); WriteNamedStore(ProfilePath, entries); if (string.Equals(_ui.ScanProfile, nameArg, StringComparison.OrdinalIgnoreCase)) _ui = _ui with { ScanProfile = null }; break;
                default: return Error("Unknown profile action. Use profile --help.");
            }
        }
        else
        {
            var entries = ReadNamedStore<ResultView>(ViewPath);
            switch (sub)
            {
                case "list":
                    foreach (string n in entries.Keys) Console.WriteLine(n);
                    // Scripts reading the list still get empty output.
                    if (entries.Count == 0 && !Console.IsOutputRedirected) Console.WriteLine("No saved views. Save the current layout with: view save <name>");
                    return 0;
                case "show": if (!entries.TryGetValue(nameArg, out var shown)) return Error("Unknown view: " + nameArg); Console.WriteLine(JsonSerializer.Serialize(shown, PreferenceJson)); return 0;
                case "use": if (!entries.TryGetValue(nameArg, out var view)) return Error("Unknown view: " + nameArg); _ui = ApplyResultView(_ui, view) with { View = nameArg }; _lastBrowserView = null; break;
                case "save": entries[nameArg] = CurrentResultView(); WriteNamedStore(ViewPath, entries); break;
                case "delete": if (!entries.Remove(nameArg)) return Error("Unknown view: " + nameArg); ClearSavedSelection(kind, nameArg); WriteNamedStore(ViewPath, entries); if (string.Equals(_ui.View, nameArg, StringComparison.OrdinalIgnoreCase)) _ui = _ui with { View = null }; break;
                default: return Error("Unknown view action. Use view --help.");
            }
        }
        if (sub == "use") _sessionUiApplied = true;
        Console.WriteLine(sub == "use" ? "Applied for this session. Use Settings to save as default." : "Saved " + kind + " changes.");
        return 0;
    }

    static string[] LocalDefaultOptions()
    {
        var result = new List<string>();
        foreach (string line in EffectiveDefaultLines().Where(l => !l.TrimStart().StartsWith('#')))
        {
            var tokens = SplitInteractiveInput(line);
            for (int i = 0; i < tokens.Length; i++)
            {
                bool keep = IsProfileScanOption(tokens[i]) && tokens[i] is not ("--cosmic" or "--shlabs");
                if (keep) result.Add(tokens[i]);
                if (OptionTakesValue(tokens[i]) && i + 1 < tokens.Length) { if (keep) result.Add(tokens[i + 1]); i++; }
            }
        }
        return result.ToArray();
    }
}
