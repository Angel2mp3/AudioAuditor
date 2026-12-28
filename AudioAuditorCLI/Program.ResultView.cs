using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI
{
    partial class Program
    {
        // ═══════════════════════════════════════════
        //  Folder-grouped result view
        // ═══════════════════════════════════════════

        /// <summary>Above this many rows the plain listing shows only flagged and failed files.</summary>
        const int CompactRowLimit = 200;

        sealed record ResultGroup(string Folder, string Display, List<AudioFileInfo> Rows);

        static bool IsFlaggedResult(AudioFileInfo r) =>
            r.Status is AudioStatus.Fake or AudioStatus.Corrupt || r.IsAiPossibleOrYes || r.HasClipping
            || r.HasScaledClipping || r.IsFakeStereo || r.HasExcessiveSilence || (r.HasRipLog && r.RipLogVerdict == "Bad");

        static string ResultFolder(AudioFileInfo r) => !string.IsNullOrEmpty(r.FolderPath)
            ? r.FolderPath
            : Path.GetDirectoryName(CueVirtualTracks.AudioPath(r)) ?? "";

        /// <summary>
        /// Scan roots as full directory paths. A file argument contributes its folder. Without
        /// usable roots (saved reports, stdin lists), the deepest folder shared by every row is used.
        /// </summary>
        static List<string> ResultRoots(IEnumerable<string>? inputs, IReadOnlyCollection<AudioFileInfo> results)
        {
            var roots = new List<string>();
            foreach (string input in inputs ?? Array.Empty<string>())
            {
                try
                {
                    string full = Path.GetFullPath(input.Trim('"'));
                    if (File.Exists(full)) full = Path.GetDirectoryName(full) ?? full;
                    if (Directory.Exists(full)) roots.Add(Path.TrimEndingDirectorySeparator(full));
                }
                catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { }
            }
            if (roots.Count > 0) return roots;

            string? common = null;
            foreach (string folder in results.Select(ResultFolder).Where(f => f.Length > 0).Distinct(PathComparer))
            {
                common = common == null ? folder : CommonDirectory(common, folder);
                if (common.Length == 0) break;
            }
            return string.IsNullOrEmpty(common) ? roots : new List<string> { common };
        }

        static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        static string CommonDirectory(string a, string b)
        {
            var left = a.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var right = b.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            int n = 0;
            while (n < left.Length && n < right.Length && string.Equals(left[n], right[n], PathComparison)) n++;
            if (n == 0) return "";
            string joined = string.Join(Path.DirectorySeparatorChar, left.Take(n));
            // "C:" alone is the drive's current directory, not its root.
            return joined.EndsWith(':') ? joined + Path.DirectorySeparatorChar : joined;
        }

        /// <summary>The folder as shown in headers: the scan root's name followed by the path below it.</summary>
        static string FolderDisplay(string folder, IReadOnlyList<string> roots)
        {
            string? root = roots
                .Where(r => string.Equals(folder, r, PathComparison)
                            || folder.StartsWith(r.EndsWith(Path.DirectorySeparatorChar) ? r : r + Path.DirectorySeparatorChar, PathComparison))
                .OrderByDescending(r => r.Length).FirstOrDefault();
            if (root == null) return folder.Length > 0 ? folder : "(no folder)";
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
            if (name.Length == 0) name = root;
            string relative = Path.GetRelativePath(root, folder);
            return relative == "." ? name : Path.Combine(name, relative);
        }

        internal enum ResultSort { Name, Cutoff, Bitrate, Status }

        /// <summary>How listings order rows inside each folder. Set by <c>results --sort</c> and the search bar.</summary>
        static ResultSort _resultSort = ResultSort.Name;

        static ResultSort? ParseResultSort(string value) => value.ToLowerInvariant() switch
        {
            "name" => ResultSort.Name,
            "cutoff" => ResultSort.Cutoff,
            "bitrate" => ResultSort.Bitrate,
            "status" => ResultSort.Status,
            _ => null
        };

        // Worst first, so a sorted folder leads with what needs attention.
        static int StatusRank(AudioStatus status) => status switch
        {
            AudioStatus.Fake => 0,
            AudioStatus.Corrupt => 1,
            AudioStatus.Unknown => 2,
            AudioStatus.Optimized => 3,
            AudioStatus.Valid => 4,
            _ => 5
        };

        static int RowBitrate(AudioFileInfo r) => r.ActualBitrate > 0 ? r.ActualBitrate : r.ReportedBitrate;

        static IOrderedEnumerable<AudioFileInfo> SortRows(IEnumerable<AudioFileInfo> rows, ResultSort sort)
        {
            // Unknown measurements (0) sort last rather than looking like the lowest cutoff or bitrate.
            var primary = sort switch
            {
                ResultSort.Cutoff => rows.OrderBy(r => r.EffectiveFrequency > 0 ? r.EffectiveFrequency : int.MaxValue),
                ResultSort.Bitrate => rows.OrderBy(r => RowBitrate(r) > 0 ? RowBitrate(r) : int.MaxValue),
                ResultSort.Status => rows.OrderBy(r => StatusRank(r.Status)),
                _ => rows.OrderBy(_ => 0)
            };
            return primary
                .ThenBy(r => r.IsCueVirtualTrack ? Path.GetFileName(CueVirtualTracks.AudioPath(r)) : r.FileName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.IsCueVirtualTrack ? r.CueTrackNumber : 0)
                .ThenBy(r => r.FileName, StringComparer.OrdinalIgnoreCase);
        }

        static List<ResultGroup> GroupResultsByFolder(IEnumerable<AudioFileInfo> results, IReadOnlyList<string> roots) =>
            results.GroupBy(ResultFolder, PathComparer)
                .OrderBy(g => g.Key, PathComparer)
                .Select(g => new ResultGroup(g.Key, FolderDisplay(g.Key, roots), SortRows(g, _resultSort).ToList()))
                .ToList();

        /// <summary>The desktop app's folder header text, so both builds describe a folder the same way.</summary>
        static string FolderSummaryText(IReadOnlyCollection<AudioFileInfo> rows)
        {
            int Count(AudioStatus status) => rows.Count(r => r.Status == status);
            string text = $"— {rows.Count:N0} {Noun(rows.Count, "file")} · {Count(AudioStatus.Valid):N0} real · {Count(AudioStatus.Fake):N0} fake"
                + $" · {Count(AudioStatus.Unknown):N0} unknown · {Count(AudioStatus.Corrupt):N0} corrupted";
            int optimized = Count(AudioStatus.Optimized);
            if (optimized > 0) text += $" · {optimized:N0} optimized";
            int mqa = rows.Count(r => r.IsMqa);
            if (mqa > 0) text += $" · {mqa:N0} MQA";
            int trueHd = rows.Count(r => r.TrueHd?.Codec == "TrueHD" || r.DolbyAudio?.Selected?.Codec == "TrueHD");
            if (trueHd > 0) text += $" · {trueHd:N0} TrueHD";
            bool Immersive(AudioFileInfo r) => r.DolbyAudio is { DetectorRevision: DolbyAudioAnalysis.CurrentRevision, Selected.AtmosStatus: AtmosDetectionStatus.Present };
            int atmos = rows.Count(r => Immersive(r) && r.DolbyAudio?.Selected?.IsDts != true);
            if (atmos > 0) text += $" · {atmos:N0} Atmos";
            int dtsX = rows.Count(r => Immersive(r) && r.DolbyAudio?.Selected?.IsDts == true);
            if (dtsX > 0) text += $" · {dtsX:N0} DTS:X";
            return text;
        }

        static string StatusTag(AudioStatus status) => status switch
        {
            AudioStatus.Valid => "REAL",
            AudioStatus.Fake => "FAKE",
            AudioStatus.Unknown => "UNKNOWN",
            AudioStatus.Corrupt => "CORRUPT",
            AudioStatus.Optimized => "OPTIMIZED",
            AudioStatus.Analyzing => "...",
            _ => "?"
        };

        static ConsoleColor StatusColor(AudioStatus status) => status switch
        {
            AudioStatus.Valid => ConsoleColor.Green,
            AudioStatus.Fake => ConsoleColor.Red,
            AudioStatus.Unknown => ConsoleColor.Yellow,
            AudioStatus.Corrupt => ConsoleColor.DarkRed,
            AudioStatus.Optimized => ConsoleColor.Cyan,
            _ => ConsoleColor.Gray
        };

        static string ShortFlags(AudioFileInfo r)
        {
            var flags = new List<string>(4);
            if (!string.IsNullOrEmpty(r.ErrorMessage)) flags.Add("ERR");
            if (r.IsAiPossibleOrYes) flags.Add("AI");
            if (r.HasClipping) flags.Add("CLIP");
            else if (r.HasScaledClipping) flags.Add("SCALE");
            if (r.IsFakeStereo) flags.Add("STEREO");
            if (r.HasExcessiveSilence) flags.Add("SILENCE");
            if (r.HasRipLog && r.RipLogVerdict == "Bad") flags.Add("RIP");
            if (r.IsMqa) flags.Add("MQA");
            if (r.IsHdcd) flags.Add("HDCD");
            if (r.IsCueVirtualTrack) flags.Add("CUE");
            return string.Join(' ', flags);
        }

        static string CompactFormat(AudioFileInfo r)
        {
            string ext = r.Extension.TrimStart('.').ToUpperInvariant();
            if (r.SampleRate <= 0) return ext;
            string rate = (r.SampleRate / 1000.0).ToString(r.SampleRate % 1000 == 0 ? "0" : "0.#") + "k";
            return r.BitsPerSample > 0 ? $"{ext} {rate}/{r.BitsPerSample}" : $"{ext} {rate}";
        }

        static string CompactBitrate(AudioFileInfo r) =>
            r.ActualBitrate > 0 ? $"{r.ActualBitrate}k" : r.ReportedBitrate > 0 ? $"{r.ReportedBitrate}k" : "-";

        static string CompactCutoff(AudioFileInfo r) =>
            r.EffectiveFrequency > 0 ? $"{r.EffectiveFrequency / 1000.0:0.0} kHz" : "-";

        static string Ellipsize(string text, int width) => TerminalFrame.Clip(TerminalFrame.HumanText(text), width);

        /// <summary>Usable output width: the window less one column (a full-width line auto-wraps).</summary>
        static int OutputWidth()
        {
            if (Console.IsOutputRedirected) return 120;
            try { int w = Console.WindowWidth; return w > 0 ? Math.Max(40, w - 1) : 120; }
            catch (Exception e) when (e is IOException or PlatformNotSupportedException) { return 120; }
        }

        /// <summary>A listing column after the file name. <c>Value</c> is null when the row has nothing to show.</summary>
        internal sealed record TableColumn(string Key, string Header, bool Right, int MinWidth, int MaxWidth, Func<AudioFileInfo, string?> Value);

        static string? Measured(string display, string unit = "") =>
            display is "" or "-" ? null
            : unit.Length > 0 && display.EndsWith(unit, StringComparison.Ordinal) ? display[..^unit.Length] : display;

        internal static readonly TableColumn[] TableColumns =
        {
            new("format", "Format", false, 4, 16, CompactFormat),
            new("bitrate", "Bitrate", true, 6, 8, CompactBitrate),
            new("cutoff", "Cutoff", true, 9, 9, CompactCutoff),
            new("lufs", "LUFS", true, 0, 8, r => Measured(r.LufsDisplay, " LUFS")),
            new("lra", "LRA", true, 0, 7, r => Measured(r.LraDisplay, " LU")),
            new("plr", "PLR", true, 0, 7, r => Measured(r.PlrDisplay, " dB")),
            new("tp", "dBTP", true, 0, 8, r => Measured(r.TruePeakDisplay, " dBTP")),
            new("dr", "DR", true, 0, 8, r => Measured(r.DynamicRangeDisplay)),
            new("bpm", "BPM", true, 0, 6, r => Measured(r.BpmDisplay)),
            new("rg", "RG dB", true, 0, 8, r => Measured(r.ReplayGainDisplay, " dB")),
            new("defects", "Defects", false, 0, 22, r => r.AudioDefects == null ? null : r.AudioDefectsDisplay),
            new("integrity", "Integrity", false, 0, 14, r => r.Integrity == null ? null : r.IntegrityDisplay),
            new("riplog", "Rip Log", false, 0, 14, r => Measured(r.RipLogDisplay)),
            new("flags", "Flags", false, 0, 24, r => ShortFlags(r) is { Length: > 0 } f ? f : null),
        };

        static readonly string[] DefaultTableColumns = { "format", "bitrate", "cutoff", "flags" };

        /// <summary>Opt-in measurements: each gets a column as soon as any listed row carries a value.</summary>
        static readonly string[] AutoTableColumns = { "lufs", "lra", "tp", "dr", "bpm", "defects", "integrity", "riplog" };

        /// <summary>Set by <c>--columns</c>; null means the default columns plus any measured ones.</summary>
        static string[]? _tableColumns;

        static TableColumn? FindTableColumn(string key) =>
            TableColumns.FirstOrDefault(c => c.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

        /// <summary>Column widths for one listing, shared by every row so the columns line up.</summary>
        internal sealed record RowLayout(int Number, int Tag, int Name, IReadOnlyList<(TableColumn Column, int Width)> Columns, bool Header);

        static RowLayout LayoutRows(IReadOnlyCollection<AudioFileInfo> rows, int width, int numberedRows, string wrap = "legacy")
        {
            int number = numberedRows > 0 ? numberedRows.ToString().Length + 1 : 0;
            int tag = rows.Count == 0 ? 6 : rows.Max(r => StatusTag(r.Status).Length + 2);
            var keys = _tableColumns ?? DefaultTableColumns.Take(3)
                .Concat(AutoTableColumns.Where(k => rows.Any(r => FindTableColumn(k)!.Value(r) != null)))
                .Append("flags").ToArray();
            // Labels are only needed once a column beyond the familiar format/bitrate/cutoff/flags appears.
            bool header = (wrap != "legacy" && _tableColumns != null)
                || keys.Any(k => !DefaultTableColumns.Contains(k, StringComparer.OrdinalIgnoreCase));

            var columns = new List<(TableColumn Column, int Width)>();
            foreach (var column in keys.Select(FindTableColumn).OfType<TableColumn>())
            {
                int w = rows.Count == 0 ? 0 : rows.Max(r => TerminalFrame.VisibleLength(
                    TerminalFrame.HumanText(column.Value(r) ?? (column.MinWidth > 0 || header ? "-" : ""))));
                if (header) w = Math.Max(w, TerminalFrame.VisibleLength(column.Header));
                w = wrap == "legacy" ? Math.Clamp(w, column.MinWidth, Math.Max(column.MinWidth, column.MaxWidth))
                    : Math.Max(w, column.MinWidth);
                if (w > 0) columns.Add((column, w));
            }

            int Fixed() => 2 + number + tag + 1 + columns.Sum(c => 1 + c.Width);
            // Narrow terminals keep the name readable: drop columns from the right, format and flags last.
            while (wrap == "legacy" && width - Fixed() < 20)
            {
                int drop = columns.FindLastIndex(c => c.Column.Key is not ("format" or "flags"));
                if (drop < 0) break;
                columns.RemoveAt(drop);
            }
            int name = wrap == "none" ? Math.Max(4, rows.Count == 0 ? 0 : rows.Max(r => TerminalFrame.VisibleLength(TerminalFrame.HumanText(r.FileName))))
                : wrap == "legacy" ? Math.Max(8, width - Fixed())
                : width - Fixed() < 16 ? 0 : width - Fixed();
            return new RowLayout(number, tag, name, columns, header);
        }

        static string Cell(string text, int width, bool right)
        {
            string value = Ellipsize(text, width);
            return TerminalFrame.Pad(value, width, right);
        }

        /// <summary>One row as plain text segments: the status tag is coloured separately.</summary>
        static (string Lead, string Tag, string Tail) CompactRowParts(AudioFileInfo r, RowLayout layout, int index)
        {
            string lead = "  " + (layout.Number > 0 ? index.ToString().PadLeft(layout.Number - 1) + " " : "");
            string tag = ("[" + StatusTag(r.Status) + "]").PadRight(layout.Tag);
            var rest = new System.Text.StringBuilder(" " + Cell(r.FileName, layout.Name, false));
            foreach (var (column, width) in layout.Columns)
                rest.Append(' ').Append(Cell(column.Value(r) ?? (column.Key == "flags" ? "" : "-"), width, column.Right));
            return (lead, tag, rest.ToString().TrimEnd());
        }

        /// <summary>Column labels under a folder header, matching <see cref="CompactRowParts"/>.</summary>
        static string ColumnHeaderLine(RowLayout layout)
        {
            var line = new System.Text.StringBuilder(new string(' ', 2 + layout.Number + layout.Tag));
            line.Append(' ').Append("File".PadRight(layout.Name));
            foreach (var (column, width) in layout.Columns)
                line.Append(' ').Append(Cell(column.Header, width, column.Right));
            return line.ToString().TrimEnd();
        }

        static void PrintFolderHeader(ResultGroup group, IReadOnlyCollection<AudioFileInfo> summaryRows, int width, bool matches = false, bool underline = true)
        {
            if (_ui.Spacing == "comfortable") Console.WriteLine();
            SetColor(ConsoleColor.Cyan);
            Console.Write(Ellipsize(group.Display, Math.Max(10, width / 2)));
            ResetColor();
            SetColor(ConsoleColor.DarkGray);
            Console.WriteLine(Symbols(" " + (matches ? $"— {summaryRows.Count:N0} match{(summaryRows.Count == 1 ? "" : "es")}" : FolderSummaryText(summaryRows))));
            if (underline) Console.WriteLine(new string(AsciiSymbols ? '-' : '─', Math.Min(width, 120)));
            ResetColor();
        }

        static void PrintCompactRow(AudioFileInfo r, RowLayout layout, int index)
        {
            var (lead, tag, rest) = CompactRowParts(r, layout, index);
            Console.Write(lead);
            SetColor(StatusColor(r.Status));
            Console.Write(tag);
            ResetColor();
            Console.WriteLine(rest);
            if (!string.IsNullOrEmpty(r.ErrorMessage))
                ColorWriteLine(ConsoleColor.DarkGray, new string(' ', lead.Length + 2) + "Error: " + TerminalFrame.HumanText(r.ErrorMessage));
        }

        /// <summary>
        /// Runs <paramref name="print"/> with console output collected and written in large blocks.
        /// Each Console.Write to a terminal is its own system call: measured in a console window,
        /// <c>report</c> on a 5,040-row file took 5-7 s unbuffered and 3 s like this. Only used when
        /// colours are escape codes (or off): a 16-colour console changes colour the moment it is
        /// set, so buffered text would come out in the wrong colour.
        /// </summary>
        static T WithBufferedOutput<T>(Func<T> print)
        {
            if (Console.IsOutputRedirected || !(_noColor || _theme.Monochrome || UseTrueColor())) return print();
            var previous = Console.Out;
            var buffered = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false), 1 << 16) { AutoFlush = false };
            Console.SetOut(buffered);
            try { return print(); }
            finally
            {
                try { buffered.Flush(); } catch (IOException) { }
                Console.SetOut(previous);
            }
        }

        /// <summary>
        /// Prints rows under their folder headers. Returns the rows in the order they were numbered,
        /// so <c>open &lt;n&gt;</c> can refer back to them.
        /// </summary>
        static List<AudioFileInfo> PrintGroupedRows(IReadOnlyCollection<AudioFileInfo> results, IReadOnlyList<string> roots,
            ListingPlan plan, bool searchMatches = false) =>
            WithBufferedOutput(() => PrintGroupedRowsDirect(results, roots, plan, searchMatches));

        static List<AudioFileInfo> PrintGroupedRowsDirect(IReadOnlyCollection<AudioFileInfo> results, IReadOnlyList<string> roots,
            ListingPlan plan, bool searchMatches)
        {
            bool flaggedOnly = plan.FlaggedOnly;
            var listing = new List<AudioFileInfo>();
            var groups = GroupResultsByFolder(results, roots);
            if (!_ui.GroupFolders) groups = [new ResultGroup("", "", SortBrowserRows(results, _resultSort, _ui.Descending))];
            else if (_ui.Descending) groups = groups.Select(g => g with { Rows = SortBrowserRows(g.Rows, _resultSort, true) }).ToList();
            int width = OutputWidth();
            var shown = groups.Select(g => (Group: g, Rows: flaggedOnly
                ? g.Rows.Where(r => IsFlaggedResult(r) || !string.IsNullOrEmpty(r.ErrorMessage)).ToList()
                : g.Rows)).ToList();
            int total = shown.Sum(s => s.Rows.Count);
            var layout = plan.Table ? LayoutRows(shown.SelectMany(s => s.Rows).ToList(), width,
                _interactiveSession ? total : 0, plan.Wrap) : null;
            int hiddenFolders = 0;
            foreach (var (group, rows) in shown)
            {
                if (rows.Count == 0) { hiddenFolders++; continue; }
                if (_ui.GroupFolders) PrintFolderHeader(group, group.Rows, width, searchMatches, underline: plan.Table);
                if (layout is { Header: true, Name: > 0 }) ColorWriteLine(ConsoleColor.DarkGray, ColumnHeaderLine(layout));
                foreach (var r in rows)
                {
                    listing.Add(r);
                    int index = _interactiveSession && plan.Wrap != "legacy" ? listing.Count : 0;
                    if (layout != null)
                    {
                        if (plan.Wrap == "legacy") PrintCompactRow(r, layout, listing.Count);
                        else PrintTableEntry(r, layout, index, width, plan.Wrap);
                    }
                    else if (plan.Display == "detailed")
                    {
                        Console.WriteLine(Symbols("───────────────────────────────────────"));
                        if (index > 0) Console.WriteLine($"  {index} [{StatusTag(r.Status)}]");
                        WriteDetailedInfo(r, plan.Wrap);
                    }
                    else if (plan.Wrap == "legacy") PrintResultBlock(r, verbose: true);
                    else WriteResultBlock(r, plan.Display == "verbose", plan.Wrap, index);
                }
            }
            if (flaggedOnly)
            {
                int hiddenRows = results.Count - total;
                Console.WriteLine();
                ColorWriteLine(ConsoleColor.DarkGray, $"  Showing {total:N0} flagged or failed of {results.Count:N0} files"
                    + (hiddenFolders > 0 ? $"; {hiddenFolders:N0} folders had none." : ".")
                    + (hiddenRows > 0 ? (_interactiveSession ? " Use search, or results -v, to see the rest." : " Use --verbose to see every file.") : ""));
            }
            return listing;
        }
    }
}
