namespace AudioQualityChecker.CLI;

partial class Program
{
    static bool _runningReviewedCommand;

    internal static string FormatInteractiveCommand(IEnumerable<string> args) => string.Join(' ', args.Select(QuoteInteractiveArgument));
    internal static string QuoteInteractiveArgument(string value)
    {
        if (value.Any(c => c is '"' or '\r' or '\n' or '\0')) throw new ArgumentException("Command values cannot contain quotes, line breaks or NUL characters.");
        return value.Length == 0 || value.Any(char.IsWhiteSpace) ? "\"" + value + "\"" : value;
    }

    static string? ReviewCommand(string[] args, string explanation = "")
    {
        string command = FormatInteractiveCommand(args);
        while (true)
        {
            ShowText("Resulting command", WrapCommand(command, Math.Max(10, WindowSize().Width - 2))
                + (explanation.Length == 0 ? "" : "\n\n" + explanation));
            int action = Choose("Review command: " + command, ["Run", "Edit", "Cancel"],
                [explanation.Length == 0 ? "Use existing command validation and confirmations" : explanation.ReplaceLineEndings(" "), "Edit the complete command before running", "Return without running"]);
            if (action is -1 or 2) return null;
            if (action == 0) return command;
            using var screen = new NavigationScreen();
            DrawScreen([" Edit command", " Enter: review · Esc / Ctrl+C: cancel", ""], WindowSize().Width - 1);
            var editor = new LineEditor(null, InteractiveCommands) { InitialText = command, EscapeCancels = true };
            ConfigureLineEditor(editor);
            string? edited = editor.ReadLine("> ", 2, live: true);
            if (edited == null) continue;
            if (edited.Count(c => c == '"') % 2 != 0) { ShowText("Invalid command", "Close the quoted argument before running."); continue; }
            command = edited.Trim();
            if (command.Length == 0) return null;
        }
    }

    static async Task<int> RunReviewedCommand(string command)
    {
        bool previous = _runningReviewedCommand;
        _runningReviewedCommand = true;
        try
        {
            string[] args = SplitInteractiveInput(command);
            if (args.Length == 0) return 0;
            using var cachePolicy = new CliCacheScope(args, inheritCurrent: true);
            args = HasGlobalSwitch(args, "--no-config") || HasGlobalSwitch(args, "--resume") ? args : PrependConfigArgs(args);
            try { args = ApplyGlobalSwitches(args, out _); }
            catch (ArgumentException error) { return Error(error.Message); }
            if (args.Length == 0) return 0;
            using var selection = ParseTrueHdOptions(ref args);
            if (args[0] == "export" && _sessionResults != null && IsSessionExport(args.Skip(1).ToArray())) return ExportSession(args.Skip(1).ToArray());
            return await RunCommandAsync(args);
        }
        finally { _runningReviewedCommand = previous; }
    }

    internal static bool MissingGuidedChoices(string[] command)
    {
        if (command.Length == 0 || command.Any(a => a.ToLowerInvariant() is "--help" or "-h" or "--json" or "--jsonl")) return false;
        string cmd = command[0].ToLowerInvariant();
        var args = command.Skip(1).ToArray();
        bool input = false, output = false, format = false;
        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i].ToLowerInvariant();
            if (flag is "-o" or "--output") output = i + 1 < args.Length && !IsFlagToken(args[i + 1]);
            if (flag == "--format") format = i + 1 < args.Length && !IsFlagToken(args[i + 1]);
            if (flag == "--from-report") input = i + 1 < args.Length && !IsFlagToken(args[i + 1]);
            if (OptionTakesValue(flag)) { i++; continue; }
            if (!IsFlagToken(flag)) input = true;
        }
        return cmd switch { "export" => !input || !output, "convert" => !input || !format, "rename" => !input, _ => false };
    }

    static string? GuidedCommand(string[] command, bool explicitGuide)
    {
        if (!RequireNavigationTerminal()) return null;
        string cmd = command.FirstOrDefault()?.ToLowerInvariant() ?? "";
        if (cmd is not ("export" or "convert" or "rename")) throw new ArgumentException("Use guide export, guide convert or guide rename.");
        var args = command.Skip(1).ToList();
        if (ValidateOptionValues(args.ToArray()) is { } error) throw new ArgumentException(error);
        var known = OptionsForCommand(cmd)!;
        for (int i = 0; i < args.Count; i++)
        {
            if (IsFlagToken(args[i]) && !known.Contains(args[i].ToLowerInvariant()) && args[i] is not ("-o" or "-y" or "-h" or "-v"))
                throw new ArgumentException("Unknown option: " + args[i]);
            if (OptionTakesValue(args[i])) i++;
        }
        string? Value(string flag)
        {
            for (int i = 0; i < args.Count; i++) { if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase)) return args.ElementAtOrDefault(i + 1); if (OptionTakesValue(args[i])) i++; }
            return null;
        }
        bool HasInput()
        {
            for (int i = 0; i < args.Count; i++) { if (OptionTakesValue(args[i])) { i++; continue; } if (!IsFlagToken(args[i])) return true; }
            return Value("--from-report") != null;
        }
        string? Text(string title, string description) => ReadScreenInput(title, description)?.Trim().Trim('"');
        string? Pick(string title, string[] labels) { int selected = Choose(title, labels); return selected < 0 ? null : labels[selected]; }
        if (!HasInput())
        {
            if (cmd == "export")
            {
                string? source = Pick("Export source", _sessionResults == null ? ["Audio files or folders", "Saved report"] : ["Current results", "Audio files or folders", "Saved report"]);
                if (source == null) return null;
                if (source == "Saved report")
                {
                    string? path = Text("Input report", "Path to a saved report; audio will not be scanned");
                    if (string.IsNullOrEmpty(path)) return null;
                    args.AddRange(["--from-report", Path.GetFullPath(path)]);
                }
                else if (source != "Current results") { var targets = PickTargets(null); if (targets == null) return null; args.AddRange(targets); }
            }
            else { var targets = PickTargets(null); if (targets == null) return null; args.AddRange(targets); }
        }
        if (cmd == "export")
        {
            if (Value("--output") == null && Value("-o") == null)
            {
                string? path = Text("Output report", "Destination file, e.g. results.csv");
                if (string.IsNullOrEmpty(path)) return null;
                args.AddRange(["--output", Path.GetFullPath(path)]);
            }
            string extension = Path.GetExtension(Value("--output") ?? Value("-o")!).TrimStart('.').ToLowerInvariant();
            if (Value("--format") == null && (explicitGuide || extension is not ("csv" or "txt" or "pdf" or "xlsx" or "docx")))
            {
                string? format = Pick("Report format", ["csv", "txt", "pdf", "xlsx", "docx"]);
                if (format == null) return null;
                args.AddRange(["--format", format]);
            }
        }
        if (cmd == "convert")
        {
            string? format = Value("--format");
            if (format == null)
            {
                format = Pick("Conversion format", ["flac", "wav", "mp3", "aac", "ogg", "opus", "wma", "aiff"]);
                if (format == null) return null;
                args.AddRange(["--format", format]);
            }
            if (Value("--output") == null && Value("-o") == null)
            {
                string? location = Pick("Output location", ["Beside each source", "Choose a folder"]);
                if (location == null) return null;
                if (location == "Choose a folder")
                {
                    string? folder = Text("Output folder", "Conversion keeps originals by default");
                    if (string.IsNullOrEmpty(folder)) return null;
                    args.AddRange(["--output", Path.GetFullPath(folder)]);
                }
            }
            if (format is "mp3" or "ogg" && Value("--quality") == null)
            {
                string? quality = Text("Quality", format == "mp3" ? "MP3 VBR 0–9 (empty uses 2)" : "Vorbis 0–10 (empty uses 6)");
                if (quality == null) return null;
                if (quality.Length > 0) args.AddRange(["--quality", quality]);
            }
            if (format is "aac" or "opus" or "wma" && Value("--bitrate") == null)
            {
                string? bitrate = Text("Bitrate", "kbps (empty uses 256)");
                if (bitrate == null) return null;
                if (bitrate.Length > 0) args.AddRange(["--bitrate", bitrate]);
            }
        }
        if (cmd == "rename")
        {
            if (Value("--style") == null && Value("--pattern") == null)
            {
                string? style = Pick("Naming style", ["AlbumSafe", "ArtistTitle", "TitleArtist", "TrackArtistTitle", "AlbumArtistTitle", "Custom"]);
                if (style == null) return null;
                if (style == "Custom")
                {
                    string? pattern = Text("Name pattern", "Example: {artist} - {title}");
                    if (string.IsNullOrEmpty(pattern)) return null;
                    args.AddRange(["--pattern", pattern]);
                }
                else args.AddRange(["--style", style]);
            }
            if (Value("--folder-mode") == null && Value("--folder-pattern") == null)
            {
                string? mode = Pick("Folder layout", ["KeepCurrent", "ArtistAlbum", "Album", "Custom"]);
                if (mode == null) return null;
                if (mode == "Custom")
                {
                    string? pattern = Text("Folder pattern", "Example: {artist}/{album}");
                    if (string.IsNullOrEmpty(pattern)) return null;
                    args.AddRange(["--folder-pattern", pattern]);
                }
                else args.AddRange(["--folder-mode", mode]);
            }
            if (Value("--conflict") == null)
            {
                string? conflict = Pick("Existing filenames", ["skip", "number"]);
                if (conflict == null) return null;
                args.AddRange(["--conflict", conflict]);
            }
        }
        return ReviewCommand(new[] { cmd }.Concat(args).ToArray());
    }

    static async Task<int> RunGuide(string[] args, bool explicitGuide = true)
    {
        if (args.Length == 0 || args.Contains("--help"))
        { WriteWrapped(Console.Out, "guide export|convert|rename [existing arguments]\nChoose missing options, review the command, then run, edit or cancel. File operations keep their normal previews and confirmations."); return 0; }
        if (!RequireNavigationTerminal()) return 1;
        string? command = GuidedCommand(args, explicitGuide);
        return command == null ? 0 : await RunReviewedCommand(command);
    }

    internal static string WrapCommand(string command, int width) => string.Join('\n', Enumerable.Range(0, (command.Length + width - 1) / width)
        .Select(i => command.Substring(i * width, Math.Min(width, command.Length - i * width))));
}
