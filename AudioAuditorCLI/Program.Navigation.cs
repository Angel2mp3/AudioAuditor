using System.Text.Json;

namespace AudioQualityChecker.CLI;

partial class Program
{
    internal sealed record UiPreferences
    {
        public int Version { get; init; } = 1;
        public bool Banner { get; init; } = true;
        public bool GroupFolders { get; init; } = true;
        public bool DetailsPane { get; init; }
        public string Sort { get; init; } = "name";
        public bool Descending { get; init; }
        public string[]? Columns { get; init; }
        public string[] RecentTargets { get; init; } = [];
        public string? ScanProfile { get; init; }
        public string? View { get; init; }
        public string? Accent { get; init; }
        public string? Success { get; init; }
        public string? Warning { get; init; }
        public string? Error { get; init; }
        public string Spacing { get; init; } = "comfortable";
        public string Symbols { get; init; } = "unicode";
        public string Progress { get; init; } = "normal";
        public bool Suggestions { get; init; } = true;
        public bool Highlighting { get; init; } = true;
        public bool BrowseAfterScan { get; init; }
        public ListingPreferences Listing { get; init; } = new();
    }

    static UiPreferences _ui = new();
    static string UiPath => AudioQualityChecker.Services.AppPaths.AppDataPath("cli-ui.json");
    static string[]? _sessionDefaultLines;
    static bool _ignoreSavedUi;
    static string? _uiLoadError;
    static bool _noAnimation;
    static bool _noBanner;
    static bool _sessionUiApplied;
    static int _screenDepth;

    sealed class CommandUiDefaults : IDisposable
    {
        readonly UiPreferences _previous = _ui;
        readonly bool _restore;
        public CommandUiDefaults(bool skipSaved)
        {
            _restore = skipSaved && !_sessionUiApplied;
            if (_restore) _ui = new();
        }
        public void Dispose() { if (_restore && !_sessionUiApplied) _ui = _previous; }
    }

    internal static UiPreferences ReadUiPreferences(string path)
    {
        if (!File.Exists(path)) return new();
        var value = JsonSerializer.Deserialize<UiPreferences>(File.ReadAllText(path))
            ?? throw new InvalidDataException("The CLI preferences file is empty.");
        if (value.Version != 1 || ParseResultSort(value.Sort ?? "") == null
            || value.Columns?.Any(c => c == null || FindTableColumn(c) == null) == true
            || value.RecentTargets == null || value.RecentTargets.Any(p => string.IsNullOrWhiteSpace(p)))
            throw new InvalidDataException("The CLI preferences contain unsupported values.");
        ValidateExtendedPreferences(value);
        return value with { RecentTargets = value.RecentTargets.Distinct(PathComparer).Take(10).ToArray() };
    }

    static void LoadUiPreferences(bool ignore)
    {
        _ignoreSavedUi = ignore;
        _uiLoadError = null;
        _ui = new();
        _noBanner = false;
        _sessionUiApplied = false;
        if (ignore) return;
        try { _ui = ReadUiPreferences(UiPath); _noBanner = !_ui.Banner; }
        catch (Exception e) when (IsPreferenceReadError(e))
        {
            _uiLoadError = e.Message;
            Console.Error.WriteLine($"Using default CLI preferences. Repair cli-ui.json: {e.Message}");
        }
    }

    static bool IsPreferenceReadError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;

    internal static void AtomicWriteText(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, text, new System.Text.UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static void SaveRecentTargets(string path, string[] targets)
    {
        // Recent navigation must never promote session-only display preferences to saved defaults.
        var persisted = ReadUiPreferences(path);
        AtomicWriteText(path, JsonSerializer.Serialize(persisted with { RecentTargets = targets }, new JsonSerializerOptions { WriteIndented = true }));
    }

    sealed class NavigationScreen : IDisposable
    {
        readonly bool _previous = Console.TreatControlCAsInput;
        public NavigationScreen()
        {
            Console.TreatControlCAsInput = true;
            if (_screenDepth++ == 0) Console.Out.Write(AltScreenOn);
        }
        public void Dispose()
        {
            if (--_screenDepth == 0) { Console.Out.Write(AltScreenOff); Console.Out.Flush(); }
            Console.TreatControlCAsInput = _previous;
        }
    }

    static bool CancelKey(ConsoleKeyInfo key) => key.Key == ConsoleKey.Escape
        || key.Key == ConsoleKey.C && key.Modifiers.HasFlag(ConsoleModifiers.Control);

    static bool RequireNavigationTerminal()
    {
        if (CanUseLiveTerminal()) return true;
        Console.Error.WriteLine("This screen needs an interactive terminal. Use --help for command options.");
        return false;
    }

    // Return the chosen index in the original list, even while a filter hides other rows.
    internal static List<int> FindChoices(IReadOnlyList<string> labels, IReadOnlyList<string>? descriptions, string query) =>
        Enumerable.Range(0, labels.Count).Where(i => (labels[i] + " " + descriptions?.ElementAtOrDefault(i))
            .Contains(query, StringComparison.OrdinalIgnoreCase))
        .OrderBy(i => query.Length == 0 ? 0 : labels[i].Equals(query, StringComparison.OrdinalIgnoreCase) ? 0
            : labels[i].StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 1
            : labels[i].Contains(query, StringComparison.OrdinalIgnoreCase) ? 2 : 3).ToList();

    static int Choose(string title, IReadOnlyList<string> labels, IReadOnlyList<string>? descriptions = null, int initial = 0)
    {
        using var screen = new NavigationScreen();
        string query = "";
        int selected = initial;
        while (true)
        {
            var size = WindowSize();
            var preview = _settingsPreview && size.Height >= 14 ? SettingsPreviewLines().ToArray() : [];
            int height = Math.Max(1, size.Height - 5 - preview.Length), width = size.Width - 1;
            var matches = FindChoices(labels, descriptions, query);
            selected = Math.Clamp(selected, 0, Math.Max(0, matches.Count - 1));
            int top = Math.Max(0, selected - height + 1);
            var lines = new List<string> { Paint(ConsoleColor.Cyan, " " + title), " Search: " + query };
            lines.AddRange(preview.Select(Symbols));
            foreach (int i in matches.Skip(top).Take(height))
            {
                string label = " " + labels[i];
                if (descriptions != null) label += Symbols(" — ") + descriptions[i];
                lines.Add(i == matches.ElementAtOrDefault(selected) ? "\x1b[7m" + TerminalFrame.Clip(label, width) + "\x1b[0m" : label);
            }
            if (matches.Count == 0) lines.Add(" No matches.");
            while (lines.Count < height + 2 + preview.Length) lines.Add("");
            lines.Add(ShortFooter(width, "navigation.help", "Enter select · type to search"));
            DrawScreen(lines, width);
            if (ReadKeyOrResize(size) is not { } key) continue;
            if (KeyBindings.Is(key, "navigation.help")) { ShowContextHelp(KeyBindings.Navigation, title + "\nType: filter choices\nUp/Down, Home/End, PgUp/PgDn: choose\nEnter: select"); continue; }
            if (CancelKey(key)) return -1;
            switch (key.Key)
            {
                case ConsoleKey.UpArrow: selected--; break;
                case ConsoleKey.DownArrow: selected++; break;
                case ConsoleKey.PageUp: selected -= height; break;
                case ConsoleKey.PageDown: selected += height; break;
                case ConsoleKey.Home: selected = 0; break;
                case ConsoleKey.End: selected = matches.Count - 1; break;
                case ConsoleKey.Enter: if (matches.Count > 0) return matches[selected]; break;
                case ConsoleKey.Backspace: if (query.Length > 0) query = query[..^1]; selected = 0; break;
                default: if (!char.IsControl(key.KeyChar)) { query += key.KeyChar; selected = 0; } break;
            }
        }
    }

    internal sealed record MenuEntry(string Command, string Category, string Description, string Keywords = "", bool Direct = false, string? Label = null);
    internal static readonly MenuEntry[] MenuEntries =
    [
        new("profile", "Preferences", "Save and switch scan profiles", "everyday thorough", true),
        new("view", "Preferences", "Save and switch results layouts", "columns display", true),
        new("recent", "Navigation", "Recent folders, reports and recovery checkpoints", "resume rerun", true),
        new("guide export", "Results", "Build an export command", "wizard"),
        new("guide convert", "Files", "Build a conversion command", "wizard"),
        new("guide rename", "Files", "Build a rename command", "wizard"),
        new("pick", "Scan", "Choose files and folders to scan", "scan analyze folder directory recent", true),
        new("scan", "Scan", "Analyze audio quality", "analyze fast thorough"),
        new("info", "Scan", "Inspect one audio file"),
        new("watch", "Scan", "Scan incoming files in a folder"),
        new("browse", "Results", "Browse the current results", "results search filter details", true),
        new("search", "Results", "Search the current results", "find", true),
        new("report", "Results", "Read a saved report"),
        new("export", "Results", "Export analysis results"),
        new("stats", "Results", "View saved listening statistics"),
        new("files", "Files", "Copy, move or save a playlist"),
        new("compare", "Files", "Compare two audio files"),
        new("metadata", "Files", "Read or edit tags", "meta tags"),
        new("rename", "Files", "Preview batch renaming"),
        new("convert", "Files", "Preview audio conversion"),
        new("replaygain", "Files", "Measure or write loudness tags"),
        new("spectrogram", "Files", "Render frequency images", "spectro"),
        new("duplicates", "Files", "Find duplicate tracks", "dupes dupe"),
        new("baseline", "Files", "Check whether audio has changed", "fingerprint corruption bit rot verify"),
        new("identify", "Files", "Identify a track", "id acoustid"),
        new("checklog", "Files", "Inspect a CD rip log", "riplog"),
        new("favorites", "Library", "Manage favorite locations"),
        new("lookup", "Library", "Find music-service links"),
        new("sheetmusic", "Library", "Find sheet-music links"),
        new("settings", "Preferences", "Change everyday settings", "config theme appearance cpu memory", true),
        new("cache", "Preferences", "Control CLI caching or clear shared results", "remember saved scan results"),
        new("keys", "Preferences", "Change keyboard shortcuts", "bindings", true),
        new("history", "Navigation", "Show command history"),
        new("cd", "Navigation", "Change working directory"),
        new("ls", "Navigation", "List the working directory", "dir"),
        new("clear", "Navigation", "Clear terminal output", "cls"),
        new("truehd", "Tools", "Inspect managed TrueHD streams"),
        new("ffmpeg", "Tools", "Manage extended format support"),
        new("ai-capabilities", "Tools", "Inspect installed AI capabilities", "ai-caps capabilities"),
        new("updates", "Tools", "Inspect update settings"),
        new("path", "Tools", "Manage the terminal command installation"),
        new("completion", "Tools", "Print shell completion"),
        new("version", "Help", "Show version information"),
        new("credits", "Help", "Show credits and license notices"),
        new("user-guide", "Help", "User Guide: checks, verdicts and measurements", "manual learning reading", true),
        new("whats-new", "Help", "Read CLI changes and find familiar actions", "upgrade moved new features", true),
        new("help", "Help", "Browse command help", "?", true),
        new("exit", "Navigation", "Leave AudioAuditor", "quit q")
    ];

    internal static MenuEntry[] FindMenuEntries(string query) => MenuEntries
        .Where(e => query.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
            $"{e.Command} {e.Category} {e.Description} {e.Keywords}".Contains(word, StringComparison.OrdinalIgnoreCase)))
        .OrderBy(e => e.Command.Equals(CanonicalCommand(query), StringComparison.OrdinalIgnoreCase) ? 0
            : e.Command.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
        .ThenBy(e => e.Command, StringComparer.OrdinalIgnoreCase).ToArray();

    static string? RunMenu()
    {
        if (!RequireNavigationTerminal()) return null;
        using var screen = new NavigationScreen();
        string query = "", status = "";
        bool allTools = false;
        int selected = 0;
        while (true)
        {
            var size = WindowSize();
            int width = size.Width - 1;
            bool home = !allTools && string.IsNullOrWhiteSpace(query);
            int height = Math.Max(1, size.Height - 5);
            var matches = MenuChoices(query, allTools);
            selected = Math.Clamp(selected, 0, Math.Max(0, matches.Length - 1));
            var lines = new List<string> { Paint(ConsoleColor.Cyan, allTools ? " More tools" : " AudioAuditor"), " Search all commands: " + query };
            int listStart = lines.Count;
            foreach (var e in matches.Skip(Math.Max(0, selected - height + 1)).Take(height))
            {
                bool active = e == matches[selected];
                bool needsResults = NeedsResults(e.Command) && _sessionResults == null;
                string label = e.Label ?? $"{e.Category} / {e.Command}";
                if (home)
                {
                    label = (active ? " > " : "   ") + (size.Width >= 64
                        ? label.PadRight(HomeLabelWidth) + "  " + (needsResults ? "No results yet" : e.Description)
                        : label);
                }
                else
                    label = " " + label + Symbols(" — ") + e.Description + (needsResults ? " (no results yet)" : "");
                lines.Add(active && (!home || AnsiSupported() && !_theme.Monochrome)
                    ? "\x1b[7m" + TerminalFrame.Clip(label, width) + "\x1b[0m" : label);
            }
            if (matches.Length == 0) lines.Add(" No actions match.");
            while (lines.Count < listStart + height) lines.Add("");
            lines.Add(status);
            string footerActions = home && size.Width < 64 ? "Enter select" : "Enter select · type to search";
            lines.Add(ShortFooter(width, "navigation.help", footerActions, home ? "Esc prompt" : "Esc back"));
            DrawScreen(lines, width);
            if (ReadKeyOrResize(size) is not { } key) continue;
            if (KeyBindings.Is(key, "navigation.help")) { ShowContextHelp(KeyBindings.Navigation, "Type: filter commands\nEnter: select\nUp/Down: choose"); continue; }
            if (CancelKey(key))
            {
                if (query.Length > 0) { query = ""; selected = 0; continue; }
                if (allTools) { allTools = false; selected = 0; continue; }
                return null;
            }
            switch (key.Key)
            {
                case ConsoleKey.UpArrow: selected--; break;
                case ConsoleKey.DownArrow: selected++; break;
                case ConsoleKey.PageUp: selected -= height; break;
                case ConsoleKey.PageDown: selected += height; break;
                case ConsoleKey.Home: selected = 0; break;
                case ConsoleKey.End: selected = matches.Length - 1; break;
                case ConsoleKey.Backspace: if (query.Length > 0) query = query[..^1]; selected = 0; break;
                case ConsoleKey.Enter when matches.Length > 0:
                    var entry = matches[selected];
                    if (NeedsResults(entry.Command) && _sessionResults == null) { status = NoSessionMessage; break; }
                    if (entry.Command == "@more") { allTools = true; query = ""; selected = 0; break; }
                    if (entry.Command == "@help") { RunHelpMenu(); break; }
                    if (entry.Command == "@prompt") return null;
                    if (entry.Command == "@report")
                    {
                        if (PickReportCommand() is { } report) return report;
                        break;
                    }
                    if (entry.Direct)
                    {
                        if (DispatchMenu(entry.Command) is { } staged) return staged;
                        break;
                    }
                    return entry.Command;
                default: if (!char.IsControl(key.KeyChar)) { query += key.KeyChar; selected = 0; status = ""; } break;
            }
        }
    }

    static bool NeedsResults(string command) => command is "browse" or "search";

    static int NavigationCommand(string command, string[] args)
    {
        if (!args.Contains("--help") && !args.Contains("-h"))
            return Error("This command is available at the interactive prompt. Start audioauditor without a command first.");
        Console.WriteLine(command switch
        {
            "menu" => "menu: everyday actions first; More tools lists every command. Type to search all actions. F2 opens it from the prompt.",
            "pick" => "pick [directory]: mark files/folders with Space, then use the selection to stage a scan. F4 opens the picker.",
            _ => "settings: change appearance, progress, results and scan defaults. Apply for this session or save defaults."
        });
        return 0;
    }

    static string? DispatchMenu(string? command)
    {
        switch (command)
        {
            case null: return null;
            case "settings": RunSettings(); return null;
            case "keys": RunKeys([]); return null;
            case "profile": case "view": RunProfiles(command, []); return null;
            case "recent": return RecentWorkScreen();
            case "pick": var paths = PickTargets(null); return paths == null ? null : StageTargets("", 0, paths).Text;
            case "browse": RunBrowse([]); return null;
            case "search": RunSearch([]); return null;
            case "user-guide": RunUserGuide([]); return null;
            case "whats-new": RunWhatsNew([]); return null;
            case "help":
                int index = Choose("Command help", MenuEntries.Select(e => e.Command).ToArray(), MenuEntries.Select(e => e.Description).ToArray());
                if (index >= 0) ShowText("Help: " + MenuEntries[index].Command, CaptureHelp(MenuEntries[index].Command) is { Length: > 0 } help ? help : CaptureHelp(null));
                return null;
            default: return command + " ";
        }
    }

    static void ShowText(string title, string text, bool wrap = false)
    {
        using var screen = new NavigationScreen();
        var lines = text.Replace("\r", "").Split('\n');
        int wrappedWidth = 0;
        int top = 0;
        while (true)
        {
            var size = WindowSize();
            if (wrap && size.Width != wrappedWidth)
            {
                lines = WrapGuideText(text, Math.Max(1, size.Width - 1));
                wrappedWidth = size.Width;
            }
            int height = Math.Max(1, size.Height - 3);
            top = Math.Clamp(top, 0, Math.Max(0, lines.Length - height));
            var frame = new List<string> { Paint(ConsoleColor.Cyan, " " + title) };
            frame.AddRange(lines.Skip(top).Take(height));
            while (frame.Count < height + 1) frame.Add("");
            frame.Add(ShortFooter(size.Width - 1, "pager.help", MoveHint("pager.up", "pager.down") + " scroll"));
            DrawScreen(frame, size.Width - 1);
            if (ReadKeyOrResize(size) is not { } key) continue;
            if (KeyBindings.Is(key, "pager.help"))
            { if (!title.EndsWith(" help", StringComparison.OrdinalIgnoreCase)) ShowContextHelp(KeyBindings.Pager, "Enter: return"); continue; }
            if (CancelKey(key) || key.Key == ConsoleKey.Enter || KeyBindings.Is(key, "pager.close")) return;
            switch (KeyBindings.Resolve(key, KeyBindings.Pager))
            {
                case "pager.up": top--; break;
                case "pager.down": top++; break;
                case "pager.pageUp": top -= height; break;
                case "pager.pageDown": top += height; break;
                case "pager.top": top = 0; break;
                case "pager.bottom": top = lines.Length; break;
            }
        }
    }
}
