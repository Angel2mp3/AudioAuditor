using System.Text.Json;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    internal sealed record ReportDifference(
        List<(AudioFileInfo Old, AudioFileInfo New)> Changed,
        List<AudioFileInfo> Added,
        List<AudioFileInfo> Removed,
        int Unchanged);

    /// <summary>What a reader acts on: the status, the AI verdict and whether analysis failed.</summary>
    static string RowVerdict(AudioFileInfo r)
    {
        string text = StatusTag(r.Status);
        if (r.AiVerdict != "No") text += ", AI " + r.AiVerdict.ToLowerInvariant();
        if (!string.IsNullOrEmpty(r.ErrorMessage)) text += ", error";
        return text;
    }

    /// <summary>
    /// Pairs rows by file path (a CUE track's <c>#CUEn</c> path included). A path listed more than
    /// once is a series of snapshots: the n-th row of a path in the old report pairs with the n-th
    /// row of that path in the new one, and unpaired extras count as added or removed.
    /// </summary>
    static ReportDifference DiffReports(IReadOnlyList<AudioFileInfo> oldRows, IReadOnlyList<AudioFileInfo> newRows)
    {
        var before = new Dictionary<string, Queue<AudioFileInfo>>(PathComparer);
        foreach (var r in oldRows)
        {
            if (!before.TryGetValue(r.FilePath, out var snapshots)) before[r.FilePath] = snapshots = new Queue<AudioFileInfo>();
            snapshots.Enqueue(r);
        }
        var changed = new List<(AudioFileInfo, AudioFileInfo)>();
        var added = new List<AudioFileInfo>();
        int unchanged = 0;
        foreach (var r in newRows)
        {
            if (!before.TryGetValue(r.FilePath, out var snapshots) || !snapshots.TryDequeue(out var old)) added.Add(r);
            else if (RowVerdict(old) != RowVerdict(r)) changed.Add((old, r));
            else unchanged++;
        }
        // Report order, not dictionary order.
        var leftover = new HashSet<AudioFileInfo>(before.Values.SelectMany(q => q), ReferenceEqualityComparer.Instance);
        var removed = oldRows.Where(leftover.Contains).ToList();
        return new ReportDifference(changed, added, removed, unchanged);
    }

    static int RunReportDiff(string[] args)
    {
        if (args.Contains("--help") || args.Length == 0)
        {
            WriteHelp("""
USAGE: audioauditorcli report diff <old-report> <new-report> [--json]
Show which files changed verdict (status, AI verdict or analysis error) between two saved reports,
and which files were added or removed. Files are matched by path; a path listed more than once is
matched snapshot by snapshot, in report order. Reads every report format.
""");
            return 0;
        }
        var inputs = new List<string>();
        bool json = false;
        foreach (string arg in args)
        {
            if (arg.Equals("--json", StringComparison.OrdinalIgnoreCase)) json = true;
            else if (IsFlagToken(arg)) return Error("Unknown report diff option: " + arg);
            else inputs.Add(arg);
        }
        if (inputs.Count != 2) return Error("Specify two reports: report diff <old-report> <new-report>.");

        var access = new ReportAudioAccess(false);
        var oldReport = ReportImportService.Read(inputs[0], CancellationToken.None, access, probeAudio: false);
        var newReport = ReportImportService.Read(inputs[1], CancellationToken.None, access, probeAudio: false);
        foreach (string warning in oldReport.Warnings.Concat(newReport.Warnings)) Console.Error.WriteLine(warning);
        var diff = DiffReports(oldReport.Rows, newReport.Rows);

        if (json)
        {
            using var stdout = CheckedStdout.Open();
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                changed = diff.Changed.Select(c => new { path = c.New.FilePath, old = RowVerdict(c.Old), @new = RowVerdict(c.New) }),
                added = diff.Added.Select(r => new { path = r.FilePath, verdict = RowVerdict(r) }),
                removed = diff.Removed.Select(r => new { path = r.FilePath, verdict = RowVerdict(r) }),
                unchanged = diff.Unchanged
            }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        var roots = ResultRoots(null, newReport.Rows.Concat(oldReport.Rows).ToList());
        void Section(string title, ConsoleColor color, IEnumerable<(AudioFileInfo Row, string Text)> rows)
        {
            var list = rows.ToList();
            if (list.Count == 0) return;
            Console.WriteLine();
            ColorWriteLine(color, $"  {title} ({list.Count:N0})");
            foreach (var folder in list.GroupBy(x => ResultFolder(x.Row), PathComparer).OrderBy(g => g.Key, PathComparer))
            {
                ColorWriteLine(ConsoleColor.Cyan, "  " + TerminalFrame.HumanText(FolderDisplay(folder.Key, roots)));
                foreach (var (row, text) in folder.OrderBy(x => x.Row.FileName, StringComparer.OrdinalIgnoreCase))
                    Console.WriteLine($"    {TerminalFrame.HumanText(row.FileName)}  {text}");
            }
        }
        Section("Changed verdict", ConsoleColor.Yellow, diff.Changed.Select(c => (c.New, $"{RowVerdict(c.Old)} → {RowVerdict(c.New)}")));
        Section("Added", ConsoleColor.Green, diff.Added.Select(r => (r, RowVerdict(r))));
        Section("Removed", ConsoleColor.DarkGray, diff.Removed.Select(r => (r, RowVerdict(r))));
        Console.WriteLine();
        Console.WriteLine($"  {diff.Changed.Count:N0} changed · {diff.Added.Count:N0} added · {diff.Removed.Count:N0} removed · {diff.Unchanged:N0} unchanged");
        return 0;
    }
}
