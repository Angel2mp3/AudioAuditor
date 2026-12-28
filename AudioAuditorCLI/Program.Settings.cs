namespace AudioQualityChecker.CLI;

partial class Program
{
    internal sealed record EverydaySettings(UiPreferences Ui, string Theme, bool Tips, bool Animation, bool Eta,
        bool Follow, string Cpu, string Memory, string Depth, bool Cache = true);

    static readonly HashSet<string> EverydayFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--theme", "--no-tips", "--tips", "--no-fun", "--no-animation", "--animation", "--eta", "--no-eta",
        "--no-autoscroll", "--autoscroll", "--no-banner", "--banner", "--cpu", "--memory", "--fast", "--thorough", "--cache", "--no-cache"
    };

    internal static string[] MergeEverydayLines(IEnumerable<string> source, IEnumerable<string> changes)
    {
        var result = new List<string>();
        foreach (string line in source)
        {
            if (line.TrimStart().StartsWith('#')) { result.Add(line); continue; }
            var tokens = SplitInteractiveInput(line);
            var kept = new List<string>();
            bool changed = false;
            for (int i = 0; i < tokens.Length; i++)
            {
                bool owned = EverydayFlags.Contains(tokens[i]);
                if (!owned) kept.Add(tokens[i]);
                else changed = true;
                if (OptionTakesValue(tokens[i]) && i + 1 < tokens.Length)
                { if (!owned) kept.Add(tokens[i + 1]); i++; }
            }
            if (!changed) result.Add(line);
            else if (kept.Count > 0) result.Add(FormatInteractiveCommand(kept));
        }
        return result.Concat(changes).ToArray();
    }

    static string[] EverydayLines(EverydaySettings s) =>
    [
        "--theme " + s.Theme, s.Tips ? "--tips" : "--no-tips", s.Animation ? "--animation" : "--no-animation",
        s.Eta ? "--eta" : "--no-eta", s.Follow ? "--autoscroll" : "--no-autoscroll",
        s.Ui.Banner ? "--banner" : "--no-banner", "--cpu " + s.Cpu, "--memory " + s.Memory,
        s.Cache ? "--cache" : "--no-cache",
        .. s.Depth == "default" ? Array.Empty<string>() : new[] { "--" + s.Depth }
    ];

    static string[] EffectiveDefaultLines()
    {
        var lines = !_ignoreSavedUi && File.Exists(_configPath) ? File.ReadAllLines(_configPath) : [];
        return _sessionDefaultLines == null ? lines : MergeEverydayLines(lines, _sessionDefaultLines);
    }

    static EverydaySettings CurrentEverydaySettings()
    {
        string cpu = "auto", memory = "auto", depth = "default";
        foreach (var line in EffectiveDefaultLines())
        {
            var args = SplitInteractiveInput(line.Trim());
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--cpu" && i + 1 < args.Length) cpu = args[++i];
                else if (args[i] == "--memory" && i + 1 < args.Length) memory = args[++i];
                else if (args[i] == "--fast") depth = "fast";
                else if (args[i] == "--thorough") depth = "thorough";
            }
        }
        return new(_ui with { Banner = !_noBanner }, _theme.Name, !_noTips, !_noAnimation && !_noFun,
            !_noEta, !_noAutoScroll, cpu, memory, depth, _cliCacheEnabled);
    }

    static void ApplyEverydaySettings(EverydaySettings value)
    {
        _ui = value.Ui;
        _lastBrowserView = null;
        _sessionUiApplied = true;
        _theme = FindTheme(value.Theme)!;
        _noTips = !value.Tips;
        _noAnimation = !value.Animation;
        _noFun = false;
        _noEta = !value.Eta;
        _noAutoScroll = !value.Follow;
        _noBanner = !value.Ui.Banner;
        _cliSessionCache = value.Cache;
        _cliCacheEnabled = value.Cache;
        _sessionDefaultLines = EverydayLines(value);
        if (_lineEditor != null) ConfigureLineEditor(_lineEditor);
    }

    internal static void SaveEverydaySettings(string configPath, string uiPath, string[] lines, UiPreferences ui)
    {
        _ = ReadUiPreferences(uiPath);
        string? original = File.Exists(configPath) ? File.ReadAllText(configPath) : null;
        var existing = original == null ? [] : File.ReadAllLines(configPath);
        // A broken managed option must be repaired explicitly in Advanced, never silently discarded.
        foreach (string line in existing)
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith('#')) continue;
            if (trimmed.Count(c => c == '"') % 2 != 0) throw new InvalidDataException("Unclosed quote in CLI configuration. Repair it in Advanced first.");
            var args = SplitInteractiveInput(trimmed);
            if (ValidateOptionValues(args) is { } error)
                throw new InvalidDataException(error + " Repair it in Advanced first.");
            for (int i = 0; i < args.Length; i++)
            {
                string flag = args[i].ToLowerInvariant();
                if (!OptionTakesValue(flag)) continue;
                string value = args[++i];
                try
                {
                    if (flag == "--cpu") _ = ParseCpuPreset(value);
                    if (flag == "--memory") _ = ParseMemoryPreset(value);
                    if (flag == "--theme" && FindTheme(value) == null) throw new ArgumentException("Unknown theme: " + value);
                }
                catch (ArgumentException e) { throw new InvalidDataException(e.Message + " Repair it in Advanced first.", e); }
            }
        }
        string replacement = string.Join(Environment.NewLine, MergeEverydayLines(existing, lines)) + Environment.NewLine;
        AtomicWriteText(configPath, replacement);
        try { AtomicWriteText(uiPath, System.Text.Json.JsonSerializer.Serialize(ui, new System.Text.Json.JsonSerializerOptions { WriteIndented = true })); }
        catch
        {
            if (original != null) AtomicWriteText(configPath, original);
            else File.Delete(configPath);
            throw;
        }
    }

    static void RunSettings()
    {
        if (!RequireNavigationTerminal()) return;
        using var screen = new NavigationScreen();
        EverydaySettings original;
        try { original = CurrentEverydaySettings(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { ShowText("Settings unavailable", e.Message); return; }
        var draft = original;
        var previousTheme = _theme;
        var previousUi = _ui;
        var previousKeys = KeyBindings.Snapshot();
        bool previousDefer = KeyBindings.DeferSave;
        KeyBindings.DeferSave = true;
        _settingsPreview = true;
        bool applied = false, dirty = false;
        int selectedSetting = 0;
        string message = "Changes apply to this session unless saved as defaults.";
        try
        {
            while (true)
            {
                string[] labels =
                [
                    "Appearance / Theme: " + draft.Theme, "Appearance / Startup banner: " + OnOff(draft.Ui.Banner),
                    "Interaction / Key bindings", "Progress / ETA: " + OnOff(draft.Eta), "Progress / Follow scroll: " + OnOff(draft.Follow),
                    "Progress / Tips: " + OnOff(draft.Tips), "Progress / Playful animation: " + OnOff(draft.Animation),
                    "Results / Sort: " + draft.Ui.Sort, "Results / Direction: " + (draft.Ui.Descending ? "descending" : "ascending"),
                    "Results / Columns: " + (draft.Ui.Columns == null ? "automatic" : string.Join(", ", draft.Ui.Columns)),
                    "Results / Group folders: " + OnOff(draft.Ui.GroupFolders), "Results / Details pane: " + OnOff(draft.Ui.DetailsPane),
                    "Scanning / CPU: " + draft.Cpu, "Scanning / Memory: " + draft.Memory, "Scanning / Depth: " + draft.Depth,
                    "Apply for session", "Save as default", "Reset category", "Advanced / Edit raw configuration", "Cancel",
                    "Appearance / Custom colors, spacing and symbols", "Interaction / Suggestions and highlighting",
                    "Noise / Progress detail: " + draft.Ui.Progress, "Results / Open browser after scan: " + OnOff(draft.Ui.BrowseAfterScan),
                    "Scanning / Selected profile: " + (draft.Ui.ScanProfile ?? "none"), "Results / Selected view: " + (draft.Ui.View ?? "none"),
                    "Scanning / Remember previous scan results: " + OnOff(draft.Cache),
                    "Results / Display: " + draft.Ui.Listing.Display,
                    "Results / Long rows: " + draft.Ui.Listing.Wrap,
                    $"Results / Adaptive limits: {draft.Ui.Listing.DetailedLimit}, {draft.Ui.Listing.ClassicLimit}, {draft.Ui.Listing.CompactLimit}"
                ];
                string[] descriptions =
                [
                    "Preview an existing color theme", "Show the startup artwork", "Preview shortcuts; apply for session or save with these settings",
                    "Estimate time remaining", "Keep scan progress in view", "Show occasional scan tips", "Animate scan annotations and playful completion messages",
                    "Default browser sort within folders", "Order measured values; missing values stay last", "Choose and reorder measurement columns; filename and status stay visible",
                    "Organize the browser by folder", "Optional side pane on terminals at least 120 columns wide", "Limit scan concurrency using existing presets",
                    "Use an existing memory preset", "Choose default, fast or thorough analysis", "Keep changes until exit", "Keep changes for future sessions",
                    "Reset a category in this draft", "Edit cli-config.txt; no draft changes are applied", "Discard unapplied changes",
                    "Fonts, font size and transparency belong in terminal settings", "Control command editing feedback", "Choose minimal, normal or detailed progress",
                    "Open the CLI results browser after a finished interactive scan", "Keep scan choices separate from display settings", "Choose a saved results layout",
                    "CLI preference only; reports and recovery are separate. Shared cached data is kept when off",
                    "Choose how printed results appear in the terminal", "Wrap long fields or shorten filenames",
                    "Maximum matches for detailed, classic and compact output before showing only issues"
                ];
                int[] order = [0, 1, 20, 2, 21, 4, 3, 22, 5, 6, 27, 29, 28, 7, 8, 9, 10, 11, 23, 25, 24, 12, 13, 14, 26, 15, 16, 17, 18, 19];
                int choice = Choose("Settings" + (dirty ? " *" : "") + " — " + message, order.Select(i => labels[i]).ToArray(),
                    order.Select(i => descriptions[i]).ToArray(), Array.IndexOf(order, selectedSetting));
                int action = choice < 0 ? -1 : order[choice];
                if (action >= 0) selectedSetting = action;
                if (action is -1 or 19)
                {
                    if (!dirty || Choose("Discard unapplied settings?", new[] { "Keep editing", "Discard changes" }) == 1) return;
                    continue;
                }
                if (action == 2) { RunKeys([]); dirty = true; continue; }
                if (action == 26) { draft = draft with { Cache = !draft.Cache }; dirty = true; continue; }
                if (action >= 27)
                {
                    var listing = EditListing(draft.Ui.Listing, action);
                    if (listing == draft.Ui.Listing) continue;
                    draft = draft with { Ui = draft.Ui with { Listing = listing } };
                    _ui = draft.Ui;
                    dirty = true;
                    continue;
                }
                if (action >= 20)
                {
                    draft = draft with { Ui = action == 23 ? draft.Ui with { BrowseAfterScan = !draft.Ui.BrowseAfterScan }
                        : EditMorePreferences(draft.Ui, action switch { 20 => "Appearance", 21 => "Interaction", 22 => "Progress", 24 => "profile", _ => "view" }) };
                    _ui = draft.Ui;
                    dirty = true;
                    continue;
                }
                if (action == 18)
                {
                    if (dirty && Choose("Discard draft and edit raw configuration?", new[] { "Keep editing", "Discard and edit" }) != 1) continue;
                    Console.Out.Write(AltScreenOff);
                    try { RunConfigInteractive(); }
                    finally { Console.Out.Write(AltScreenOn); }
                    return;
                }
                if (action is 15 or 16)
                {
                    try
                    {
                        if (action == 16)
                        {
                            if (_uiLoadError != null) throw new InvalidDataException("Repair cli-ui.json before saving: " + _uiLoadError);
                            SaveSettingsAndKeys(draft);
                        }
                        ApplyEverydaySettings(draft); applied = true; return;
                    }
                    catch (Exception e) when (IsPreferenceReadError(e))
                    { message = "Could not save; see error details."; ShowText("Settings were not saved", e.Message); continue; }
                }
                if (action == 17)
                {
                    int category = Choose("Reset category", new[] { "Appearance", "Progress", "Results", "Scanning" });
                    draft = category switch
                    {
                        0 => draft with { Theme = "default", Ui = draft.Ui with { Banner = true, Accent = null, Success = null, Warning = null, Error = null, Spacing = "comfortable", Symbols = "unicode" } },
                        1 => draft with { Tips = true, Animation = true, Eta = false, Follow = true, Ui = draft.Ui with { Progress = "normal" } },
                        2 => draft with { Ui = ApplyResultView(draft.Ui, new ResultView()) with { View = null, BrowseAfterScan = false, Listing = new() } },
                        3 => draft with { Cpu = "auto", Memory = "auto", Depth = "default", Cache = true, Ui = draft.Ui with { ScanProfile = null } },
                        _ => draft
                    };
                }
                else switch (action)
                {
                    case 0:
                        int theme = Choose("Theme", Themes.Select(t => t.Name).ToArray(), Themes.Select(t => t.Description).ToArray());
                        if (theme >= 0) draft = draft with { Theme = Themes[theme].Name };
                        break;
                    case 1: draft = draft with { Ui = draft.Ui with { Banner = !draft.Ui.Banner } }; break;
                    case 3: draft = draft with { Eta = !draft.Eta }; break;
                    case 4: draft = draft with { Follow = !draft.Follow }; break;
                    case 5: draft = draft with { Tips = !draft.Tips }; break;
                    case 6: draft = draft with { Animation = !draft.Animation }; break;
                    case 7:
                        var sorts = new[] { "name", "cutoff", "bitrate", "status" };
                        int sort = Choose("Default browser sort", sorts);
                        if (sort >= 0) draft = draft with { Ui = draft.Ui with { Sort = sorts[sort], View = null } };
                        break;
                    case 8: draft = draft with { Ui = draft.Ui with { Descending = !draft.Ui.Descending, View = null } }; break;
                    case 9:
                        var columns = EditColumns(draft.Ui.Columns);
                        if (columns.Accepted) draft = draft with { Ui = draft.Ui with { Columns = columns.Columns, View = null } };
                        break;
                    case 10: draft = draft with { Ui = draft.Ui with { GroupFolders = !draft.Ui.GroupFolders, View = null } }; break;
                    case 11: draft = draft with { Ui = draft.Ui with { DetailsPane = !draft.Ui.DetailsPane, View = null } }; break;
                    case 12:
                    case 13:
                        var presets = action == 12 ? new[] { "auto", "low", "medium", "high", "max" } : new[] { "auto", "low", "medium", "high", "very-high", "max" };
                        int preset = Choose(action == 12 ? "CPU preset" : "Memory preset", presets);
                        if (preset >= 0) draft = action == 12 ? draft with { Cpu = presets[preset] } : draft with { Memory = presets[preset] };
                        break;
                    case 14:
                        var depths = new[] { "default", "fast", "thorough" };
                        int depth = Choose("Scan depth", depths);
                        if (depth >= 0) draft = draft with { Depth = depths[depth] };
                        break;
                }
                _theme = FindTheme(draft.Theme)!;
                _ui = draft.Ui;
                dirty = System.Text.Json.JsonSerializer.Serialize(draft) != System.Text.Json.JsonSerializer.Serialize(original)
                    || System.Text.Json.JsonSerializer.Serialize(previousKeys) != System.Text.Json.JsonSerializer.Serialize(KeyBindings.Snapshot());
            }
        }
        finally
        {
            _settingsPreview = false;
            KeyBindings.DeferSave = previousDefer;
            if (!applied) { _theme = previousTheme; _ui = previousUi; KeyBindings.Restore(previousKeys); }
        }
    }

    static string OnOff(bool value) => value ? "on" : "off";

    static (bool Accepted, string[]? Columns) EditColumns(string[]? initial)
    {
        using var screen = new NavigationScreen();
        var enabled = (initial ?? DefaultTableColumns).ToList();
        var order = enabled.Concat(TableColumns.Select(c => c.Key)).Distinct().ToList();
        bool automatic = initial == null;
        int selected = 0;
        while (true)
        {
            var size = WindowSize();
            int height = Math.Max(1, size.Height - 4);
            string[] rows = new[] { "Use these columns", "Automatic columns: " + OnOff(automatic) }
                .Concat(order.Select(c => (enabled.Contains(c) ? "[x] " : "[ ] ") + c)).ToArray();
            selected = Math.Clamp(selected, 0, rows.Length - 1);
            int top = Math.Max(0, selected - height + 1);
            var lines = new List<string> { " Columns — filename and status always visible" };
            lines.AddRange(rows.Skip(top).Take(height).Select((s, i) => i + top == selected ? "\x1b[7m " + s + "\x1b[0m" : " " + s));
            while (lines.Count < height + 1) lines.Add("");
            lines.Add(ShortFooter(size.Width - 1, "columns.help", "Space toggle · Left/Right reorder · Enter select"));
            DrawScreen(lines, size.Width - 1);
            if (ReadKeyOrResize(size) is not { } key) continue;
            if (KeyBindings.Is(key, "columns.help")) { ShowContextHelp(KeyBindings.Columns, "Space: toggle a column\nLeft/Right: reorder\nEnter: use columns\nUp/Down, Home/End, PgUp/PgDn: choose\nFilename and status remain visible."); continue; }
            if (CancelKey(key)) return (false, initial);
            if (key.Key == ConsoleKey.Enter && selected == 0)
                return (true, automatic ? null : order.Where(enabled.Contains).ToArray());
            switch (key.Key)
            {
                case ConsoleKey.UpArrow: selected--; break;
                case ConsoleKey.DownArrow: selected++; break;
                case ConsoleKey.Home: selected = 0; break;
                case ConsoleKey.End: selected = rows.Length - 1; break;
                case ConsoleKey.PageUp: selected -= height; break;
                case ConsoleKey.PageDown: selected += height; break;
                case ConsoleKey.Enter:
                case ConsoleKey.Spacebar:
                    if (selected == 1) automatic = !automatic;
                    else if (selected >= 2) { automatic = false; string c = order[selected - 2]; if (!enabled.Remove(c)) enabled.Add(c); }
                    break;
                case ConsoleKey.LeftArrow:
                case ConsoleKey.RightArrow:
                    int from = selected - 2, to = from + (key.Key == ConsoleKey.LeftArrow ? -1 : 1);
                    if (from >= 0 && to >= 0 && to < order.Count) { (order[from], order[to]) = (order[to], order[from]); selected = to + 2; automatic = false; }
                    break;
            }
        }
    }
}
