using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI
{
    partial class Program
    {
        // ═══════════════════════════════════════════
        //  Session results, search and open
        // ═══════════════════════════════════════════

        static bool _interactiveSession;
        static List<AudioFileInfo>? _sessionResults;
        static IReadOnlyList<string> _sessionRoots = Array.Empty<string>();
        static List<AudioFileInfo> _lastListing = new();

        static void RememberSession(List<AudioFileInfo> results, IReadOnlyList<string> roots, List<AudioFileInfo> listing)
        {
            CueVirtualTracks.Clear();
            _sessionResults = results;
            _sessionRoots = roots;
            _lastListing = listing;
        }

        const string NoSessionMessage = "No results yet. Run scan <path> first, or open a saved report with report <file>.";

        /// <summary>ANSI cursor control works: a real terminal, colour allowed, and not TERM=dumb.</summary>
        static bool AnsiSupported() =>
            !Console.IsOutputRedirected && !_noColor
            && Environment.GetEnvironmentVariable("TERM") != "dumb"
            && (Environment.GetEnvironmentVariable("WT_SESSION") != null
                || Environment.GetEnvironmentVariable("TERM") != null
                || _windowsVirtualTerminal);

        static bool CanUseLiveTerminal() => !Console.IsInputRedirected && !Console.IsOutputRedirected
            && Environment.GetEnvironmentVariable("TERM") != "dumb"
            && (Environment.GetEnvironmentVariable("WT_SESSION") != null
                || Environment.GetEnvironmentVariable("TERM") != null
                || _windowsVirtualTerminal);

        // ── Query ────────────────────────────────────

        static string[] ParseQuery(string query) =>
            query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        static readonly Dictionary<string, Func<AudioFileInfo, bool>> QueryFlags = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ai"] = r => r.IsAiPossibleOrYes,
            ["clip"] = r => r.HasClipping || r.HasScaledClipping,
            ["stereo"] = r => r.IsFakeStereo,
            ["silence"] = r => r.HasExcessiveSilence,
            ["error"] = r => !string.IsNullOrEmpty(r.ErrorMessage),
            ["mqa"] = r => r.IsMqa,
            ["hdcd"] = r => r.IsHdcd,
            ["cue"] = r => r.IsCueVirtualTrack,
            ["flagged"] = IsFlaggedResult,
        };

        static readonly string[] TextFilters = { "status", "is", "ext", "folder", "name", "artist", "title", "album" };

        /// <summary>Measured values that can be compared, in the unit they are listed in. Null when a file has none.</summary>
        static readonly Dictionary<string, Func<AudioFileInfo, double?>> NumberFilters = new(StringComparer.OrdinalIgnoreCase)
        {
            ["bitrate"] = r => RowBitrate(r) is > 0 and var kbps ? kbps : null,
            ["rate"] = r => r.SampleRate > 0 ? r.SampleRate / 1000.0 : null,
            ["bits"] = r => r.BitsPerSample > 0 ? r.BitsPerSample : null,
            ["duration"] = r => r.DurationSeconds > 0 ? r.DurationSeconds : null,
            ["cutoff"] = r => r.EffectiveFrequency > 0 ? r.EffectiveFrequency / 1000.0 : null,
            ["lufs"] = r => r.HasLufs ? r.IntegratedLufs : ShownNumber(r.LufsDisplay),
            ["dr"] = r => r.HasDynamicRange ? r.DynamicRange : ShownNumber(r.DynamicRangeDisplay.Replace("DR-", "")),
        };

        // Results read back from a report carry only the text that was exported.
        static double? ShownNumber(string text) =>
            System.Text.RegularExpressions.Regex.Match(text, @"^-?\d+(?:[.,]\d+)?") is { Success: true } match
            && double.TryParse(match.Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : null;

        static readonly System.Text.RegularExpressions.Regex FilterTerm = new(@"^([A-Za-z]{2,})(>=|<=|>|<|:)(.+)$");

        /// <summary>Splits <c>key:value</c> or <c>key&gt;value</c>. Anything else, such as 3:45 or C:\Music, is text.</summary>
        static bool IsFilter(string term, out string key, out string comparison, out string value)
        {
            var match = FilterTerm.Match(term);
            key = match.Groups[1].Value.ToLowerInvariant(); comparison = match.Groups[2].Value; value = match.Groups[3].Value;
            return match.Success && !(comparison == ":" && value[0] is '/' or '\\')
                && (comparison == ":" || NumberFilters.ContainsKey(key) || TextFilters.Contains(key) || char.IsAsciiDigit(value[0]));
        }

        /// <summary>Seconds for 3:45, thousands for 44.1k or 44100 where a value is listed in kilohertz.</summary>
        static bool TryFilterNumber(string key, string text, out double value, out int decimals)
        {
            decimals = 0;
            if (key == "duration" && text.Contains(':'))
            {
                value = 0;
                foreach (string part in text.Split(':'))
                {
                    if (!double.TryParse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double number)) return false;
                    value = value * 60 + number;
                }
                return true;
            }
            bool kilo = key is "rate" or "cutoff";
            string digits = kilo ? text.TrimEnd('z', 'Z', 'h', 'H', 'k', 'K') : text;
            if (!double.TryParse(digits, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)) return false;
            if (digits.IndexOf('.') is >= 0 and var point) decimals = digits.Length - point - 1;
            if (kilo && value >= 1000) { value /= 1000; decimals = 3; }
            return true;
        }

        /// <summary>What is wrong with a query, or null. A misspelled filter would otherwise just match nothing.</summary>
        static string? QueryError(string[] terms)
        {
            foreach (string raw in terms)
            {
                if (!IsFilter(raw.Length > 1 ? raw.TrimStart('-') : raw, out string key, out string comparison, out string value)) continue;
                if (NumberFilters.ContainsKey(key))
                {
                    if (!TryFilterNumber(key, value, out _, out _)) return $"{key}{comparison} needs a number, not \"{value}\".";
                }
                else if (!TextFilters.Contains(key))
                    return $"Unknown filter: {key}{comparison}. Use {string.Join(", ", TextFilters.Select(k => k + ":"))} or compare {string.Join(", ", NumberFilters.Keys)} with :, <, >, <= or >=.";
                else if (comparison != ":") return $"{key} takes a colon, as in {key}:{value}.";
                else if (key == "status" && ParseStatus(value.ToLowerInvariant()) == null)
                    return $"Unknown status: {value}. Use real, fake, unknown, corrupt or optimized.";
                else if (key == "is" && !QueryFlags.ContainsKey(value))
                    return $"Unknown flag: is:{value}. Use {string.Join(", ", QueryFlags.Keys)}.";
            }
            return null;
        }

        /// <summary>
        /// Every term must match, and none that starts with a minus sign. <c>status:</c>, <c>ext:</c>,
        /// <c>is:</c> and the other filters are precise; a bare word matches the name, artist, title,
        /// album or folder, and a bare flag word such as <c>ai</c> also matches files carrying that flag.
        /// </summary>
        static bool MatchesQuery(AudioFileInfo r, string[] terms, string folderDisplay)
        {
            foreach (string raw in terms)
            {
                bool exclude = raw.Length > 1 && raw[0] == '-';
                string term = exclude ? raw[1..] : raw;
                if (!IsFilter(term, out string key, out string comparison, out string value)) key = "";
                if (NumberFilters.TryGetValue(key, out var measure))
                {
                    bool holds = measure(r) is { } actual && TryFilterNumber(key, value, out double wanted, out int decimals)
                        && comparison switch
                        {
                            ">" => actual > wanted, "<" => actual < wanted, ">=" => actual >= wanted, "<=" => actual <= wanted,
                            _ => Math.Abs(Math.Round(actual, Math.Min(decimals, 6), MidpointRounding.AwayFromZero) - wanted) < 1e-6
                        };
                    if (holds == exclude) return false;
                    continue;
                }
                bool ok = key switch
                {
                    "name" => r.FileName.Contains(value, StringComparison.OrdinalIgnoreCase),
                    "artist" => r.Artist.Contains(value, StringComparison.OrdinalIgnoreCase),
                    "title" => r.Title.Contains(value, StringComparison.OrdinalIgnoreCase),
                    "album" => r.Album.Contains(value, StringComparison.OrdinalIgnoreCase),
                    "status" => ParseStatus(value.ToLowerInvariant()) is { } status && r.Status == status,
                    "folder" => folderDisplay.Contains(value, StringComparison.OrdinalIgnoreCase)
                                || ResultFolder(r).Contains(value, StringComparison.OrdinalIgnoreCase),
                    "ext" => string.Equals(r.Extension.TrimStart('.'), value.TrimStart('.'), StringComparison.OrdinalIgnoreCase),
                    "is" => QueryFlags.TryGetValue(value, out var flag) && flag(r),
                    _ => (QueryFlags.TryGetValue(term, out var bare) && bare(r)) || TextMatches(r, term, folderDisplay)
                };
                if (ok == exclude) return false;
            }
            return true;
        }

        static bool TextMatches(AudioFileInfo r, string text, string folderDisplay) =>
            r.FileName.Contains(text, StringComparison.OrdinalIgnoreCase)
            || r.Artist.Contains(text, StringComparison.OrdinalIgnoreCase)
            || r.Title.Contains(text, StringComparison.OrdinalIgnoreCase)
            || r.Album.Contains(text, StringComparison.OrdinalIgnoreCase)
            || folderDisplay.Contains(text, StringComparison.OrdinalIgnoreCase);

        static List<AudioFileInfo> SearchSession(string query)
        {
            var terms = ParseQuery(query);
            if (QueryError(terms) != null) return new();
            var folders = new Dictionary<string, string>(PathComparer);
            return (_sessionResults ?? new()).Where(r =>
            {
                string folder = ResultFolder(r);
                if (!folders.TryGetValue(folder, out var display)) folders[folder] = display = FolderDisplay(folder, _sessionRoots);
                return MatchesQuery(r, terms, display);
            }).ToList();
        }

        // ── Commands ─────────────────────────────────

        static int RunResults(string[] args)
        {
            using var namedOptions = UseNamedOptions("results", ref args);
            if (args.Contains("--help")) { WriteWrapped(Console.Out, "results [-v] [--browse] [--sort name|cutoff|bitrate|status] [--columns list] [--view name]\n[--display adaptive|classic|compact|detailed] [--wrap smart|middle|none] [--no-truncate]\nShow current session results. --browse opens the results browser."); return 0; }
            if (_sessionResults == null) { Console.WriteLine("  " + NoSessionMessage); return 1; }
            _resultSort = ParseResultSort(_ui.Sort) ?? ResultSort.Name;
            _tableColumns = _ui.Columns;
            bool verbose = false, explicitColumns = false;
            ListingRequest request = default;
            for (int i = 0; i < args.Length; i++)
            {
                if (TryListingOption(args, ref i, ref request, out var error))
                {
                    if (error != null) return Error(error);
                    continue;
                }
                switch (args[i].ToLowerInvariant())
                {
                    case "-v" or "--verbose": verbose = true; break;
                    case "--browse": return RunBrowseCurrent(Array.Empty<string>());
                    case "--columns" when i + 1 < args.Length:
                        var columns = SplitList(args[++i]);
                        if (columns.Length == 0) return Error("--columns needs at least one column.");
                        explicitColumns = true;
                        if (columns.Any(c => FindTableColumn(c) == null && !IsAlwaysShownColumn(c))) return Error("Unknown result column.");
                        _tableColumns = columns.Where(c => !IsAlwaysShownColumn(c)).ToArray();
                        break;
                    case "--sort" when i + 1 < args.Length:
                        if (ParseResultSort(args[++i]) is not { } sort)
                            return Error($"Unknown sort: {args[i]}. Use cutoff, bitrate, status or name.");
                        _resultSort = sort;
                        _browserRequestedSort = sort;
                        break;
                    default: return Error($"Unknown results option: {args[i]}. Use results --help to list the options.");
                }
            }
            if (request.Validate(verbose, false) is { } displayError) return Error(displayError);
            _lastListing = PrintGroupedRows(_sessionResults, _sessionRoots, ResolveListing(_ui.Listing,
                request, _sessionResults.Count, Console.IsOutputRedirected, verbose, explicitColumns));
            return 0;
        }

        static int RunSearch(string[] args)
        {
            if (_sessionResults == null) { Console.WriteLine("  " + NoSessionMessage); return 1; }
            string query = string.Join(' ', args);
            if (CanUseLiveTerminal() && (query.Length == 0 || args.Contains("--live")))
            {
                var chosen = LiveSearch(query.Replace("--live", "").Trim());
                if (chosen != null) { Console.WriteLine(); PrintDetailedInfo(chosen); }
                return 0;
            }
            if (query.Length == 0)
            {
                Console.WriteLine("  Usage: search <words>   e.g. search remix status:fake, search is:ai -live, search ext:flac bitrate>900");
                return 1;
            }
            if (QueryError(ParseQuery(query)) is { } problem) return Error(problem);
            var matches = SearchSession(query);
            if (matches.Count == 0) { Console.WriteLine($"  No files match \"{query}\"."); return 0; }
            _lastListing = PrintGroupedRows(matches, _sessionRoots, ResolveListing(_ui.Listing, default,
                matches.Count, Console.IsOutputRedirected, false, false, search: true), searchMatches: true);
            Console.WriteLine();
            ColorWriteLine(ConsoleColor.DarkGray, $"  {matches.Count:N0} of {_sessionResults.Count:N0} files match. Use open <number> for details.");
            return 0;
        }

        static int RunOpen(string[] args)
        {
            if (_sessionResults == null) { Console.WriteLine("  " + NoSessionMessage); return 1; }
            string target = string.Join(' ', args).Trim().Trim('"');
            if (target.Length == 0) { Console.WriteLine("  Usage: open <number|name>"); return 1; }
            AudioFileInfo? row = null;
            if (int.TryParse(target, out int n))
            {
                if (n < 1 || n > _lastListing.Count) { Console.WriteLine($"  There is no row {n} in the last listing (1-{_lastListing.Count})."); return 1; }
                row = _lastListing[n - 1];
            }
            else
            {
                var matches = _sessionResults.Where(r => r.FileName.Contains(target, StringComparison.OrdinalIgnoreCase)).Take(11).ToList();
                if (matches.Count == 0) { Console.WriteLine($"  No file name contains \"{TerminalFrame.HumanText(target)}\"."); return 1; }
                if (matches.Count > 1)
                {
                    Console.WriteLine($"  {(matches.Count > 10 ? "More than 10" : matches.Count.ToString())} files match \"{TerminalFrame.HumanText(target)}\":");
                    foreach (var m in matches.Take(10)) Console.WriteLine("    " + TerminalFrame.HumanText(m.FileName));
                    Console.WriteLine("  Narrow it down, or use search and then open <number>.");
                    return 1;
                }
                row = matches[0];
            }
            Console.WriteLine();
            PrintDetailedInfo(row);
            return 0;
        }

        /// <summary>True for <c>export -o file</c> with no input path: export the session instead of scanning.</summary>
        static bool IsSessionExport(string[] args)
        {
            bool output = false;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "-o" or "--output" when i + 1 < args.Length: output = true; i++; break;
                    case "--format" or "--status" when i + 1 < args.Length: i++; break;
                    default: return false;
                }
            }
            return output;
        }

        static int ExportSession(string[] args)
        {
            string? output = null, format = null, status = null;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "-o" or "--output": output = args[++i]; break;
                    case "--format": format = args[++i].ToLowerInvariant(); break;
                    case "--status": status = args[++i].ToLowerInvariant(); break;
                }
            }
            format ??= Path.GetExtension(output!).TrimStart('.').ToLowerInvariant() is { Length: > 0 } ext ? ext : "csv";
            if (format is not ("csv" or "txt" or "pdf" or "xlsx" or "docx")) return Error($"Unknown export format: {format}. Use csv, txt, pdf, xlsx or docx.");
            // An unknown status would select no rows and replace an existing report with an empty one.
            if (status != null && ParseStatus(status) == null) return Error($"Unknown status: {status}");
            var rows = status == null ? _sessionResults! : _sessionResults!.Where(r => r.Status == ParseStatus(status)).ToList();
            ExportService.ValidateDestination(output!, _sessionResults!.Select(r => r.FilePath));
            ExportService.Export(rows, output!, columns: null, format: format, CancellationToken.None);
            RememberReport(output!);
            Console.WriteLine($"  Exported {rows.Count:N0} results from this session to {output} (no rescan).");
            return 0;
        }

        // ── Live search ──────────────────────────────

        const string Esc = "\x1b";

        static string AnsiColor(ConsoleColor color) => color switch
        {
            ConsoleColor.Green => "32", ConsoleColor.Red => "31", ConsoleColor.Yellow => "33",
            ConsoleColor.DarkRed => "31;2", ConsoleColor.Cyan => "36", ConsoleColor.DarkGray => "90",
            ConsoleColor.Blue => "34", ConsoleColor.Magenta => "35",
            _ => "37"
        };

        /// <summary>
        /// A search bar drawn in place below the prompt. Results filter as you type; Up/Down choose,
        /// Enter returns the chosen file and Esc returns null. The region is redrawn from its first
        /// line on every key, and lines never exceed the window width so the line count stays exact.
        /// </summary>
        static ResultSort NextSort(ResultSort sort) => sort switch
        {
            ResultSort.Name => ResultSort.Cutoff,
            ResultSort.Cutoff => ResultSort.Bitrate,
            ResultSort.Bitrate => ResultSort.Status,
            _ => ResultSort.Name
        };

        /// <summary>"↑↓" while the keys are the arrows, otherwise the bound keys.</summary>
        static string MoveHint(string upId, string downId) =>
            KeyBindings.Hint(upId) == "Up" && KeyBindings.Hint(downId) == "Down" ? "↑↓" : $"{KeyBindings.Hint(upId)}/{KeyBindings.Hint(downId)}";

        /// <summary>The single-key file actions as the hint line shows them, from the current key bindings.</summary>
        static string FileActionHints() =>
            $"{KeyBindings.Hint("files.open")} open · {KeyBindings.Hint("files.reveal")} reveal · {KeyBindings.Hint("files.copyPath")} copy path"
            + $" · {KeyBindings.Hint("files.spectrogram")} spectrogram · {KeyBindings.Hint("files.sort")} sort: {_resultSort.ToString().ToLowerInvariant()}";

        /// <summary>The hint line under the query. The toggle key switches between typing and the single-key actions.</summary>
        static string SearchHint(bool listMode, int matchCount, int total) => ShortFooter(OutputWidth(), "search.help",
            listMode ? $"Enter details · {KeyBindings.Hint("search.toggleActions")} search"
                : $"{matchCount:N0}/{total:N0} · Enter details · {KeyBindings.Hint("search.toggleActions")} actions", "Esc close");

        /// <summary>The letter <see cref="RunFileAction"/> takes for a file action, or '\0' for one it does not run.</summary>
        static char FileActionLetter(string? actionId) => actionId switch
        {
            "files.open" => 'o',
            "files.reveal" => 'r',
            "files.copyPath" => 'c',
            "files.spectrogram" => 's',
            _ => '\0'
        };

        /// <summary>
        /// Rows grouped under folder headers, as the search bar and the browser draw them.
        /// <paramref name="matches"/> must already be in display order; the selected row is shown
        /// inverted and its line index is returned so the caller can scroll to it.
        /// </summary>
        static (List<string> Lines, int SelectedLine) BuildResultLines(List<AudioFileInfo> matches, int width, int selected)
        {
            var lines = new List<string>();
            int selectedLine = 0;
            var layout = LayoutRows(matches, width, 0);
            int index = 0;
            bool colour = ColorEscape(ConsoleColor.Cyan).Length > 0;
            foreach (var group in GroupResultsByFolder(matches, _sessionRoots))
            {
                lines.Add(Paint(ConsoleColor.Cyan, Ellipsize(group.Display, width - 20))
                    + Paint(ConsoleColor.DarkGray, $" — {group.Rows.Count:N0} match{(group.Rows.Count == 1 ? "" : "es")}"));
                foreach (var r in group.Rows)
                {
                    var (lead, tag, rest) = CompactRowParts(r, layout, 0);
                    string text = Ellipsize(lead + tag + rest, width);
                    if (index == selected)
                    {
                        selectedLine = lines.Count;
                        // Reuse the row's two leading spaces so the marker cannot push a cell onto the next line.
                        lines.Add(colour || AnsiSupported() ? $"{Esc}[7m{TerminalFrame.Pad(text, width)}{Esc}[0m" : "> " + text[lead.Length..]);
                    }
                    else
                    {
                        int tagEnd = Math.Min(text.Length, lead.Length + tag.Length);
                        lines.Add(text.Length <= lead.Length ? text
                            : text[..lead.Length] + Paint(StatusColor(r.Status), text[lead.Length..tagEnd]) + text[tagEnd..]);
                    }
                    index++;
                }
            }
            return (lines, selectedLine);
        }

        static AudioFileInfo? LiveSearch(string initialQuery)
        {
            var query = new StringBuilder(initialQuery);
            int selected = 0, scroll = 0;
            bool listMode = false;
            string status = "";
            bool treatCtrlC = Console.TreatControlCAsInput;
            Console.TreatControlCAsInput = true;
            try
            {
                while (true)
                {
                    var found = SearchSession(query.ToString());
                    // Rows in the order they are drawn, so the highlighted row is the one acted on.
                    var matches = GroupResultsByFolder(found, _sessionRoots).SelectMany(g => g.Rows).ToList();
                    selected = Math.Clamp(selected, 0, Math.Max(0, matches.Count - 1));
                    var size = WindowSize();
                    int width = size.Width - 1;
                    int height = Math.Clamp(size.Height - 4, 2, 40);
                    var preview = SelectionPreview(matches.ElementAtOrDefault(selected), width, height, _tableColumns);
                    height -= preview.Count;

                    var (lines, selectedLine) = BuildResultLines(matches, width, selected);
                    if (selectedLine < scroll + 1) scroll = Math.Max(0, selectedLine - 1);
                    if (selectedLine >= scroll + height) scroll = selectedLine - height + 1;
                    scroll = Math.Clamp(scroll, 0, Math.Max(0, lines.Count - height));

                    string prompt = "Search: ";
                    string shownQuery = Ellipsize(query.ToString(), width - prompt.Length - 1);
                    var frame = new List<string>
                    {
                        $"{Esc}[32m{prompt}{Esc}[0m{shownQuery}",
                        $"{Esc}[{(listMode ? "33" : "90")}m{Ellipsize(SearchHint(listMode, matches.Count, _sessionResults!.Count), width)}{Esc}[0m"
                    };
                    if (status.Length > 0) frame.Add($"{Esc}[36m{Ellipsize(status, width)}{Esc}[0m");
                    frame.AddRange(lines.Skip(scroll).Take(height));
                    frame.AddRange(preview.Select(line => Paint(ConsoleColor.Cyan, line)));
                    if (matches.Count == 0) frame.Add($"{Esc}[90m{Ellipsize("  " + (QueryError(ParseQuery(query.ToString())) ?? "No files match."), width)}{Esc}[0m");

                    var sb = new StringBuilder();
                    sb.Append('\r').Append(Esc).Append("[J");
                    sb.Append(string.Join('\n', frame));
                    if (frame.Count > 1) sb.Append(Esc).Append('[').Append(frame.Count - 1).Append('A');
                    sb.Append(Esc).Append('[').Append(prompt.Length + TerminalFrame.VisibleLength(shownQuery) + 1).Append('G');
                    TerminalFrame.Write(sb.ToString());

                    if (ReadKeyOrResize(size) is not { } key) continue;
                    string? action = listMode
                        ? KeyBindings.Resolve(key, KeyBindings.Search, KeyBindings.Files)
                        : KeyBindings.Resolve(key, KeyBindings.Search);
                    bool fileAction = listMode && action?.StartsWith("files.", StringComparison.Ordinal) == true;
                    if (action == "search.help") { ShowContextHelp(KeyBindings.Search, "Enter: inspect selected result\nTab: switch between typing and file actions"); continue; }
                    if (action != "search.toggleActions" && !fileAction) status = "";
                    if (action == "search.toggleActions") { listMode = !listMode; status = ""; continue; }
                    if (fileAction)
                    {
                        if (action == "files.sort")
                        {
                            _resultSort = NextSort(_resultSort);
                            status = "Sorted by " + _resultSort.ToString().ToLowerInvariant();
                        }
                        else status = matches.Count > 0 ? RunFileAction(FileActionLetter(action), matches[selected]) : "No file selected.";
                        continue;
                    }
                    // Any other printable key goes back to typing the query.
                    if (listMode && (!char.IsControl(key.KeyChar) || key.Key == ConsoleKey.Backspace)) listMode = false;
                    switch (action)
                    {
                        case "search.up": selected--; continue;
                        case "search.down": selected++; continue;
                        case "search.pageUp": selected -= height - 1; continue;
                        case "search.pageDown": selected += height - 1; continue;
                        case "search.top" when query.Length == 0: selected = 0; continue;
                        case "search.bottom" when query.Length == 0: selected = int.MaxValue; continue;
                        case "search.clearQuery": query.Clear(); selected = 0; continue;
                    }
                    switch (key.Key)
                    {
                        case ConsoleKey.Escape: TerminalFrame.Write($"\r{Esc}[J"); return null;
                        case ConsoleKey.Enter:
                            TerminalFrame.Write($"\r{Esc}[J");
                            return matches.Count > 0 ? matches[selected] : null;
                        case ConsoleKey.Backspace:
                            if (query.Length > 0) { query.Length--; selected = 0; }
                            break;
                        default:
                            if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.C) { TerminalFrame.Write($"\r{Esc}[J"); return null; }
                            // AltGr characters arrive as Ctrl+Alt with a printable KeyChar, so only the character decides.
                            if (!char.IsControl(key.KeyChar)) { query.Append(key.KeyChar); selected = 0; }
                            break;
                    }
                }
            }
            finally { Console.TreatControlCAsInput = treatCtrlC; }
        }
    }
}
