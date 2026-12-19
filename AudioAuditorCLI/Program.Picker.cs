namespace AudioQualityChecker.CLI;

partial class Program
{
    internal sealed record PickerEntry(string Path, string Label, bool Directory);
    internal static PickerEntry[] ReadPickerEntries(string directory, string query) =>
        Directory.EnumerateFileSystemEntries(directory)
            .Select(p => new PickerEntry(p, Path.GetFileName(p), Directory.Exists(p)))
            .Where(e => e.Directory || SupportedExtensions.Contains(Path.GetExtension(e.Path))
                || ArchiveExtensions.Contains(Path.GetExtension(e.Path))
                || AudioQualityChecker.Services.SupportedFormats.PlaylistExtensions.Contains(Path.GetExtension(e.Path))
                || Path.GetExtension(e.Path).Equals(".cue", StringComparison.OrdinalIgnoreCase))
            .Where(e => e.Label.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.Directory).ThenBy(e => e.Label, PathComparer).ToArray();

    internal static string[] NormalizeTargets(IEnumerable<string> paths) => paths.Select(Path.GetFullPath)
        .Distinct(PathComparer).ToArray();

    internal static (string Text, int Cursor) StageTargets(string text, int cursor, IEnumerable<string> paths)
    {
        // Interactive parsing recognizes double quotes; embedded quotes cannot round-trip on Unix.
        string[] normalized = NormalizeTargets(paths);
        if (normalized.Any(p => p.Contains('"') || p.Contains('\n') || p.Contains('\r')))
            throw new ArgumentException("Paths containing quotes or line breaks cannot be inserted into a command.");
        string insert = string.Join(' ', normalized.Select(p => "\"" + p + "\""));
        if (string.IsNullOrWhiteSpace(text)) return ("scan " + insert, 5 + insert.Length);
        cursor = Math.Clamp(cursor, 0, text.Length);
        string prefix = cursor > 0 && !char.IsWhiteSpace(text[cursor - 1]) ? " " : "";
        string suffix = cursor < text.Length && !char.IsWhiteSpace(text[cursor]) ? " " : "";
        string addition = prefix + insert + suffix;
        return (text.Insert(cursor, addition), cursor + addition.Length);
    }

    static string[]? PickTargets(string? initialDirectory)
    {
        if (!RequireNavigationTerminal()) return null;
        using var screen = new NavigationScreen();
        string directory = Directory.GetCurrentDirectory(), filter = "", status = "";
        if (initialDirectory != null)
        {
            try { directory = Path.GetFullPath(initialDirectory); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException) { status = e.Message; }
        }
        var marked = new HashSet<string>(PathComparer);
        int selected = 0;
        bool filtering = false;
        while (true)
        {
            var size = WindowSize();
            int height = Math.Max(1, size.Height - 6), width = size.Width - 1;
            PickerEntry[] entries = [];
            try { entries = ReadPickerEntries(directory, filter); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { status = e.Message; }
            var labels = new List<string> { "[Use selection]", "[Select this folder]", "[.. Parent directory]", "[Location / paste path]", "[Recent targets]" };
            labels.AddRange(entries.Select(e => (marked.Contains(e.Path) ? "[x] " : "[ ] ") + e.Label + (e.Directory ? Path.DirectorySeparatorChar : "")));
            labels[1] = (marked.Contains(directory) ? "[x] " : "[ ] ") + "Select this folder";
            selected = Math.Clamp(selected, 0, labels.Count - 1);
            int top = Math.Max(0, selected - height + 1);
            var lines = new List<string> { Paint(ConsoleColor.Cyan, " Choose scan targets"), " " + directory,
                Symbols($" {marked.Count} selected · Filter: ") + filter + (filtering ? Symbols("▏") : "") };
            foreach (int i in Enumerable.Range(top, Math.Min(height, labels.Count - top)))
                lines.Add(i == selected ? "\x1b[7m " + TerminalFrame.Clip(labels[i], width - 1) + "\x1b[0m" : " " + labels[i]);
            while (lines.Count < height + 3) lines.Add("");
            lines.Add(status);
            lines.Add(filtering ? " Type filter · Enter finish · Esc cancel filter"
                : ShortFooter(width, "picker.help", $"{KeyBindings.Hint("picker.confirm")} use · Space mark · Enter open"));
            DrawScreen(lines, width);
            if (ReadKeyOrResize(size) is not { } key) continue;
            if (KeyBindings.Is(key, "picker.help") && (!filtering || key.KeyChar == '\0')) { ShowContextHelp(KeyBindings.Picker, "Space: mark file or folder\nEnter: open folder\n/: filter\nBackspace: parent folder\nUp/Down, Home/End, PgUp/PgDn: choose"); continue; }
            if (filtering)
            {
                if (CancelKey(key) || key.Key == ConsoleKey.Enter) filtering = false;
                else if (key.Key == ConsoleKey.Backspace) { if (filter.Length > 0) filter = filter[..^1]; selected = 0; }
                else if (!char.IsControl(key.KeyChar)) { filter += key.KeyChar; selected = 0; }
                continue;
            }
            if (CancelKey(key)) return null;
            if (KeyBindings.Is(key, "picker.confirm") || key.Key == ConsoleKey.Enter && selected == 0)
            {
                if (marked.Count == 0) { status = "Mark a file or folder with Space first."; continue; }
                var missing = marked.Where(p => !Directory.Exists(p) && !File.Exists(p)).ToArray();
                if (missing.Length > 0) { status = "A selected target no longer exists: " + missing[0]; continue; }
                string[] result = NormalizeTargets(marked);
                if (result.Any(p => p.Contains('"') || p.Contains('\r') || p.Contains('\n')))
                { status = "A selected path contains quotes or line breaks and cannot be inserted."; continue; }
                _ui = _ui with { RecentTargets = result.Concat(_ui.RecentTargets).Distinct(PathComparer).Take(10).ToArray() };
                if (!_ignoreSavedUi && _uiLoadError == null)
                {
                    try { SaveRecentTargets(UiPath, _ui.RecentTargets); }
                    catch (Exception e) when (IsPreferenceReadError(e))
                    { ShowText("Recent targets were not saved", e.Message + "\nThe selected targets are still available for this command."); }
                }
                return result;
            }
            void Toggle(string path) { if (!marked.Remove(path)) marked.Add(path); }
            void Go(string path) { directory = path; filter = ""; selected = 0; status = ""; }
            switch (key.Key)
            {
                case ConsoleKey.UpArrow: selected--; break;
                case ConsoleKey.DownArrow: selected++; break;
                case ConsoleKey.PageUp: selected -= height; break;
                case ConsoleKey.PageDown: selected += height; break;
                case ConsoleKey.Home: selected = 0; break;
                case ConsoleKey.End: selected = labels.Count - 1; break;
                case ConsoleKey.Backspace: Go(Directory.GetParent(directory)?.FullName ?? directory); break;
                case ConsoleKey.Spacebar:
                    if (selected == 1) Toggle(directory);
                    else if (selected >= 5) Toggle(entries[selected - 5].Path);
                    break;
                case ConsoleKey.Enter:
                    if (selected == 1) Toggle(directory);
                    else if (selected == 2) Go(Directory.GetParent(directory)?.FullName ?? directory);
                    else if (selected == 3)
                    {
                        string? path = ReadScreenInput("Location", "Paste a directory or supported file path");
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            try
                            {
                                string full = Path.GetFullPath(path.Trim().Trim('"'), directory);
                                if (Directory.Exists(full)) Go(full);
                                else if (File.Exists(full))
                                {
                                    if (ReadPickerEntries(Path.GetDirectoryName(full)!, "").Any(e => PathComparer.Equals(e.Path, full)))
                                    { marked.Add(full); Go(Path.GetDirectoryName(full)!); }
                                    else status = "This file type is not supported.";
                                }
                                else status = "Path not found.";
                            }
                            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { status = e.Message; }
                        }
                    }
                    else if (selected == 4)
                    {
                        int recent = Choose("Recent targets", _ui.RecentTargets.Concat(new[] { "Clear recent targets" }).ToArray());
                        if (recent == _ui.RecentTargets.Length)
                        {
                            var cleared = _ui with { RecentTargets = [] };
                            try { if (!_ignoreSavedUi && _uiLoadError == null) SaveRecentTargets(UiPath, []); _ui = cleared; }
                            catch (Exception e) when (IsPreferenceReadError(e)) { status = e.Message; }
                        }
                        else if (recent >= 0)
                        {
                            string target = _ui.RecentTargets[recent];
                            if (Directory.Exists(target)) Go(target);
                            else if (File.Exists(target)) { marked.Add(target); Go(Path.GetDirectoryName(target)!); }
                            else status = "That recent target no longer exists.";
                        }
                    }
                    else if (entries[selected - 5] is { } entry)
                    { if (entry.Directory) Go(entry.Path); else Toggle(entry.Path); }
                    break;
                default: if (key.KeyChar == '/') { filtering = true; } break;
            }
        }
    }

    static string? ReadScreenInput(string title, string description)
    {
        using var screen = new NavigationScreen();
        string text = "";
        while (true)
        {
            var size = WindowSize();
            DrawScreen(new[] { " " + title, " " + description, " > " + text + Symbols("▏"), ShortFooter(size.Width - 1, "navigation.help", "Enter accept") }, size.Width - 1);
            if (ReadKeyOrResize(size) is not { } key) continue;
            if (KeyBindings.Is(key, "navigation.help")) { ShowContextHelp(KeyBindings.Navigation, description + "\nEnter: accept\nBackspace: delete a character"); continue; }
            if (CancelKey(key)) return null;
            if (key.Key == ConsoleKey.Enter) return text;
            if (key.Key == ConsoleKey.Backspace) { if (text.Length > 0) text = text[..^1]; }
            else if (!char.IsControl(key.KeyChar)) text += key.KeyChar;
        }
    }
}
