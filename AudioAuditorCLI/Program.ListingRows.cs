using System.Globalization;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.CLI;

partial class Program
{
    static void ListingLine(string text, string wrap)
    {
        if (wrap == "legacy") { HumanLine(text); return; }
        string clean = TerminalFrame.HumanText(text);
        if (wrap == "none") Console.WriteLine(clean);
        else foreach (var line in TerminalFrame.WrapHanging(clean, OutputWidth())) Console.WriteLine(line);
    }

    internal static string MiddleName(string name, int width)
    {
        if (TerminalFrame.VisibleLength(name) <= width) return name;
        string marker = Symbols("…");
        int space = width - marker.Length;
        if (space < 2) return TerminalFrame.Clip(name, width);
        int prefix = TerminalFrame.PrefixLength(name, space / 2);
        int tail = name.Length;
        int remaining = space - TerminalFrame.VisibleLength(name[..prefix]);
        foreach (int start in StringInfo.ParseCombiningCharacters(name).Reverse())
        {
            remaining -= TerminalFrame.VisibleSubstringLength(name, start, tail - start);
            if (remaining < 0) break;
            tail = start;
        }
        return name[..prefix] + marker + name[tail..];
    }

    static string MeasurementText(AudioFileInfo row, IEnumerable<TableColumn> columns) =>
        string.Join("  ", columns.Select(c => $"{c.Header} {TerminalFrame.HumanText(c.Value(row) ?? "-")}"));

    static IEnumerable<string> NameLines(string value, int width, string wrap)
    {
        string name = TerminalFrame.HumanText(value);
        if (wrap == "middle") name = MiddleName(name, width);
        while (wrap == "smart" && name.Length > 0)
        {
            int end = TerminalFrame.PrefixLength(name, width);
            if (end == name.Length) break;
            int space = name.LastIndexOf(' ', end - 1);
            if (space > 0) end = space + 1;
            yield return name[..end];
            name = name[end..];
        }
        if (name.Length > 0 || value.Length == 0) yield return name;
    }

    static void PrintListingName(string name, int indent, string wrap)
    {
        bool first = true;
        foreach (string part in NameLines(name, Math.Max(2, OutputWidth() - indent), wrap))
        {
            if (!first) Console.Write(new string(' ', indent));
            Console.WriteLine(part);
            first = false;
        }
    }

    // Wrap the name before adding padding. Clipping a formatted row first loses its suffix.
    internal static IEnumerable<string> TableLines(AudioFileInfo row, RowLayout layout, int width, string wrap)
    {
        int indent = 2 + layout.Number + layout.Tag + 1;
        int available = Math.Max(2, width - indent);
        int nameWidth = layout.Name == 0 ? available : layout.Name;
        var lines = NameLines(row.FileName, nameWidth, wrap);
        if (layout.Name == 0)
        {
            foreach (string name in lines) yield return name;
            if (layout.Columns.Count > 0)
                foreach (string line in TerminalFrame.WrapHanging(MeasurementText(row, layout.Columns.Select(c => c.Column)), available))
                    yield return line;
            yield break;
        }

        using var parts = lines.GetEnumerator();
        if (!parts.MoveNext()) yield break;
        var lineText = new System.Text.StringBuilder(TerminalFrame.Pad(parts.Current, nameWidth));
        foreach (var (column, cells) in layout.Columns)
        {
            string value = column.Value(row) ?? (column.Key == "flags" && !layout.Header ? "" : "-");
            lineText.Append(' ').Append(TerminalFrame.Pad(TerminalFrame.HumanText(value), cells, column.Right));
        }
        yield return lineText.ToString().TrimEnd();
        while (parts.MoveNext()) yield return parts.Current;
    }

    static void PrintTableEntry(AudioFileInfo row, RowLayout layout, int index, int width, string wrap)
    {
        string lead = "  " + (index > 0 ? index.ToString().PadLeft(layout.Number - 1) + " " : "");
        Console.Write(lead);
        SetColor(StatusColor(row.Status));
        Console.Write(("[" + StatusTag(row.Status) + "]").PadRight(layout.Tag));
        ResetColor();
        string pad = new(' ', lead.Length + layout.Tag + 1);
        bool first = true;
        foreach (string line in TableLines(row, layout, width, wrap))
        {
            Console.WriteLine((first ? " " : pad) + line);
            first = false;
        }
        if (!string.IsNullOrEmpty(row.ErrorMessage))
            ListingLine(new string(' ', lead.Length) + "  Error: " + row.ErrorMessage, wrap);
    }

    static List<string> SelectionPreview(AudioFileInfo? file, int width, int height, string[]? columns)
    {
        if (file == null || height < 5 || width < 20) return [];
        var keys = columns ?? DefaultTableColumns.Take(3)
            .Concat(AutoTableColumns.Where(k => FindTableColumn(k)!.Value(file) != null)).Append("flags");
        var labels = keys.Select(FindTableColumn).OfType<TableColumn>();
        var lines = TerminalFrame.WrapHanging(TerminalFrame.HumanText(file.FileName), width);
        lines.AddRange(TerminalFrame.WrapHanging(MeasurementText(file, labels), width));
        int limit = Math.Min(6, height / 2);
        if (lines.Count > limit)
        {
            lines.RemoveRange(limit - 1, lines.Count - limit + 1);
            lines.Add("Enter: full details");
        }
        return lines;
    }
}
