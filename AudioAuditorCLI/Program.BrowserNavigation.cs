using AudioQualityChecker.Models;

namespace AudioQualityChecker.CLI;

partial class Program
{
    internal sealed record BrowserItem(string Id, string Folder, AudioFileInfo? File, int Count = 0);
    static List<AudioFileInfo>? _browserSession;
    static readonly HashSet<string> _collapsedFolders = new(PathComparer);
    static string? _browserSelection;
    static ResultSort? _browserRequestedSort;

    internal static string BrowserFileId(AudioFileInfo file) => file.FilePath + "\0" + file.CueTrackNumber;

    internal static List<AudioFileInfo> SortBrowserRows(IEnumerable<AudioFileInfo> rows, ResultSort sort, bool descending)
    {
        double? Measurement(AudioFileInfo r) => sort switch
        {
            ResultSort.Cutoff => r.EffectiveFrequency > 0 ? r.EffectiveFrequency : null,
            ResultSort.Bitrate => RowBitrate(r) > 0 ? RowBitrate(r) : null,
            ResultSort.Status => StatusRank(r.Status),
            _ => 0
        };
        var presentFirst = rows.OrderBy(r => Measurement(r) == null);
        IOrderedEnumerable<AudioFileInfo> ordered;
        if (sort == ResultSort.Name)
            ordered = descending ? presentFirst.ThenByDescending(r => r.FileName, StringComparer.OrdinalIgnoreCase)
                : presentFirst.ThenBy(r => r.FileName, StringComparer.OrdinalIgnoreCase);
        else ordered = descending ? presentFirst.ThenByDescending(Measurement) : presentFirst.ThenBy(Measurement);
        return ordered.ThenBy(r => r.FileName, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.CueTrackNumber)
            .ThenBy(r => r.FilePath, PathComparer).ToList();
    }

    internal static List<BrowserItem> BrowserItems(IEnumerable<AudioFileInfo> rows, ResultSort sort, bool descending,
        bool grouped, HashSet<string> collapsed, bool searching)
    {
        if (!grouped) return SortBrowserRows(rows, sort, descending).Select(r => new BrowserItem("file:" + BrowserFileId(r), ResultFolder(r), r)).ToList();
        var result = new List<BrowserItem>();
        foreach (var group in rows.GroupBy(ResultFolder, PathComparer).OrderBy(g => g.Key, PathComparer))
        {
            result.Add(new("folder:" + group.Key, group.Key, null, group.Count()));
            if (searching || !collapsed.Contains(group.Key))
                result.AddRange(SortBrowserRows(group, sort, descending).Select(r => new BrowserItem("file:" + BrowserFileId(r), group.Key, r)));
        }
        return result;
    }

    internal static int RestoreBrowserSelection(IReadOnlyList<BrowserItem> items, string? identity, int previous)
    {
        for (int i = 0; i < items.Count; i++) if (items[i].Id == identity) return i;
        return Math.Clamp(previous, 0, Math.Max(0, items.Count - 1));
    }

    internal static bool CanSplitBrowser(int terminalWidth, bool requested) => requested && terminalWidth >= 120;

    static List<string> BrowserDetails(AudioFileInfo file, int width) => CaptureOutput(() => WriteDetailedInfo(file, "none"))
        .Replace("\t", "    ").Split('\n').Select(l => l.TrimEnd('\r')).SkipWhile(string.IsNullOrWhiteSpace)
        .SelectMany(line => TerminalFrame.WrapHanging(StripColor(line), width)).ToList();

    static RowLayout BrowserLayout(IReadOnlyCollection<AudioFileInfo> rows, int width, string[]? columns)
    {
        var previous = _tableColumns;
        try { _tableColumns = columns; return LayoutRows(rows, width, 0); }
        finally { _tableColumns = previous; }
    }

    static void BrowseEnhanced(string initialFilter)
    {
        if (!ReferenceEquals(_browserSession, _sessionResults))
        { _browserSession = _sessionResults; _collapsedFolders.Clear(); _browserSelection = null; }
        using var screen = new NavigationScreen();
        string filter = initialFilter, editBuffer = "", status = "";
        bool flaggedOnly = false, editing = false, grouped = _ui.GroupFolders, pane = _ui.DetailsPane, detailsFocus = false;
        bool descending = _ui.Descending;
        ResultSort sort = _browserRequestedSort ?? ParseResultSort(_ui.Sort) ?? ResultSort.Name;
        string[]? columns = _tableColumns ?? _ui.Columns;
        string? identity = _browserSelection, detailsId = null;
        int selected = 0, scroll = 0, detailsTop = 0, detailsWidth = 0;
        var details = new List<string>();
        while (true)
        {
            _lastBrowserView = new(sort.ToString().ToLowerInvariant(), descending, grouped, pane, columns);
            var size = WindowSize();
            int width = size.Width - 1, height = Math.Max(1, size.Height - (_ui.Spacing == "compact" ? 4 : 5));
            bool split = CanSplitBrowser(size.Width, pane);
            if (!split) detailsFocus = false;
            int listWidth = split ? Math.Max(60, (width - 3) * 55 / 100) : width;
            string query = editing ? editBuffer : filter;
            var found = SearchSession(query);
            if (flaggedOnly) found = found.Where(r => IsFlaggedResult(r) || !string.IsNullOrEmpty(r.ErrorMessage)).ToList();
            var items = BrowserItems(found, sort, descending, grouped, _collapsedFolders, query.Length > 0);
            selected = RestoreBrowserSelection(items, identity, selected);
            BrowserItem? current = items.Count > 0 ? items[selected] : null;
            identity = current?.Id;
            _browserSelection = identity;
            List<string> preview = split ? [] : SelectionPreview(current?.File, width, height, columns);
            height -= preview.Count;
            if (selected < scroll) scroll = selected;
            if (selected >= scroll + height) scroll = selected - height + 1;
            scroll = Math.Clamp(scroll, 0, Math.Max(0, items.Count - height));
            var layout = BrowserLayout(found, listWidth, columns);
            if (split && current?.File is { } detailFile)
            {
                int rightWidth = width - listWidth - 3;
                if (detailsId != current.Id || detailsWidth != rightWidth)
                {
                    detailsWidth = rightWidth;
                    details = BrowserDetails(detailFile, rightWidth);
                    detailsId = current.Id;
                    detailsTop = 0;
                }
            }
            else { detailsId = null; details = []; detailsTop = 0; }
            detailsTop = Math.Clamp(detailsTop, 0, Math.Max(0, details.Count - height));
            var lines = new List<string>
            {
                Paint(ConsoleColor.Cyan, " AudioAuditor results ") + $"{found.Count:N0} of {_sessionResults!.Count:N0} files",
                $" Filter: {(query.Length > 0 ? TerminalFrame.HumanText(query) : "none")} · {sort.ToString().ToLowerInvariant()} {(descending ? "descending" : "ascending")}" + (flaggedOnly ? " · flagged only" : "")
                    + (split ? detailsFocus ? " · details focused" : " · list focused" : "")
            };
            for (int row = 0; row < height; row++)
            {
                int index = scroll + row;
                string left = "";
                if (index < items.Count)
                {
                    var item = items[index];
                    if (item.File is { } file)
                    {
                        var parts = CompactRowParts(file, layout, 0);
                        left = parts.Lead + Paint(StatusColor(file.Status), parts.Tag) + parts.Tail;
                    }
                    else left = Paint(ConsoleColor.Cyan, Symbols(" " + (_collapsedFolders.Contains(item.Folder) && query.Length == 0 ? "▸" : "▾"))
                        + " " + TerminalFrame.HumanText(FolderDisplay(item.Folder, _sessionRoots)) + Symbols($" — {item.Count} file{(item.Count == 1 ? "" : "s")}"));
                    if (index == selected) left = "\x1b[7m" + TerminalFrame.Pad(TerminalFrame.Clip(StripColor(left), listWidth), listWidth) + "\x1b[0m";
                }
                else if (items.Count == 0 && row == 0) left = " No files match.";
                if (split)
                {
                    left = TerminalFrame.Pad(TerminalFrame.Clip(left, listWidth), listWidth);
                    string right = current?.File == null ? row == 0 ? " Select a file to see details." : ""
                        : details.ElementAtOrDefault(detailsTop + row) ?? "";
                    lines.Add(left + Symbols(" │ ") + right);
                }
                else lines.Add(left);
            }
            lines.AddRange(preview.Select(line => Paint(ConsoleColor.Cyan, line)));
            if (_ui.Spacing == "comfortable" || status.Length > 0) lines.Add(TerminalFrame.HumanText(status));
            lines.Add(editing ? " Filter: " + editBuffer + "▏  Enter apply · Esc cancel"
                : ShortFooter(width, "browser.help", $"Enter details · {KeyBindings.Hint("browser.filter")} filter · {KeyBindings.Hint("files.sort")} sort", "Esc close"));
            DrawScreen(lines, width);
            if (ReadKeyOrResize(size) is not { } key) continue;
            if (KeyBindings.Is(key, "browser.help") && (!editing || key.KeyChar == '\0')) { ShowBrowserHelp(); continue; }
            if (editing)
            {
                if (CancelKey(key)) editing = false;
                else if (key.Key == ConsoleKey.Enter) { filter = editBuffer; editing = false; }
                else if (key.Key == ConsoleKey.Backspace) { if (editBuffer.Length > 0) editBuffer = editBuffer[..^1]; }
                else if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.U) editBuffer = "";
                else if (!char.IsControl(key.KeyChar)) editBuffer += key.KeyChar;
                continue;
            }
            if (CancelKey(key)) return;
            string? action = KeyBindings.Resolve(key, KeyBindings.Browser, KeyBindings.Files);
            status = "";
            if (action == "browser.focusPane") { if (split) detailsFocus = !detailsFocus; continue; }
            if (action == "browser.help") { ShowBrowserHelp(); continue; }
            if (action == "browser.detailsPane") { pane = !pane; status = pane && size.Width < 120 ? "Details pane appears at 120 columns or wider." : ""; continue; }
            if (detailsFocus && (action is "browser.up" or "browser.down" or "browser.pageUp" or "browser.pageDown" or "browser.top" or "browser.bottom"))
            {
                detailsTop = action switch { "browser.up" => detailsTop - 1, "browser.down" => detailsTop + 1, "browser.pageUp" => detailsTop - height,
                    "browser.pageDown" => detailsTop + height, "browser.top" => 0, _ => details.Count };
                continue;
            }
            if (key.Key == ConsoleKey.Enter)
            {
                if (current?.File is { } file) ShowDetailsPager(file);
                else if (current != null) { if (!_collapsedFolders.Remove(current.Folder)) _collapsedFolders.Add(current.Folder); }
                continue;
            }
            if (key.Key == ConsoleKey.LeftArrow && current != null && grouped)
            {
                _collapsedFolders.Add(current.Folder);
                identity = "folder:" + current.Folder;
                continue;
            }
            if (key.Key == ConsoleKey.RightArrow && current != null && grouped) { _collapsedFolders.Remove(current.Folder); continue; }
            switch (action)
            {
                case "browser.up": selected--; identity = null; break;
                case "browser.down": selected++; identity = null; break;
                case "browser.pageUp": selected -= height; identity = null; break;
                case "browser.pageDown": selected += height; identity = null; break;
                case "browser.top": selected = 0; identity = null; break;
                case "browser.bottom": selected = items.Count - 1; identity = null; break;
                case "browser.filter": editing = true; editBuffer = filter; break;
                case "browser.flaggedOnly": flaggedOnly = !flaggedOnly; break;
                case "browser.quit": return;
                case "files.sort":
                    string[] choices = ["Name ascending", "Name descending", "Cutoff ascending", "Cutoff descending", "Bitrate ascending", "Bitrate descending", "Status ascending", "Status descending"];
                    int choice = Choose("Sort results", choices);
                    if (choice >= 0) { sort = new[] { ResultSort.Name, ResultSort.Cutoff, ResultSort.Bitrate, ResultSort.Status }[choice / 2]; descending = choice % 2 == 1; }
                    break;
                case "browser.columns": var edited = EditColumns(columns); if (edited.Accepted) columns = edited.Columns; break;
                case { } fileAction when FileActionLetter(fileAction) != '\0':
                    status = current?.File is { } file ? RunFileAction(FileActionLetter(fileAction), file) : "Select a file first.";
                    break;
            }
        }
    }

    static void ShowBrowserHelp() => ShowText("Results browser shortcuts", "Enter: open file details or toggle folder\nLeft: collapse folder / go to folder header\nRight: expand folder\nEsc / Ctrl+C: close\n\n"
        + string.Join('\n', KeyBindings.Actions.Where(a => a.Context is KeyBindings.Browser or KeyBindings.Files)
            .Select(a => KeyBindings.Describe(a.Id) + ": " + a.Label)));
}
