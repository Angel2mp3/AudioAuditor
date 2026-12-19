using System.Globalization;
using System.Text.Json;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    static int RunReport(string[] args)
    {
        using var namedOptions = UseNamedOptions("report", ref args);
        if (args.Length > 0 && args[0].Equals("diff", StringComparison.OrdinalIgnoreCase))
            return RunReportDiff(args.Skip(1).ToArray());
        if (args.Length == 0 || args.Contains("--help"))
        {
            WriteHelp("""
USAGE: audioauditorcli report <report-file> [--json] [-o <output>] [--format <format>] [--status <status>] [--strict] [--allow-report-network]
Reopen CSV, text, XLSX, PDF, DOCX, JSON or JSONL results without scanning audio.
Export formats: csv, txt, xlsx, pdf, docx. Missing source audio does not prevent reading saved results.
Also available as: export --from-report <report-file> -o <output>
       audioauditorcli report diff <old-report> <new-report> [--json]
Show which files changed verdict between two saved reports.
--allow-report-network permits source audio checks on network paths embedded in this report.
--filter <query>, --sort <key> and --fail-on <list> work as in scan; --columns <list> picks the
columns written with -o (same names as export --columns).
""");
            return 0;
        }
        if (ValidateOptionValues(args) is { } invalid) return Error(invalid);
        string? input = null, output = null, format = null, status = null;
        bool json = false, strict = false, allowNetwork = false;
        var cf = CommonFlags.Default();
        for (int i = 0; i < args.Length; i++)
        {
            if (TryParseOutputFlag(args, ref i, ref cf, out var optionError))
            {
                if (optionError != null) return Error(optionError);
                continue;
            }
            switch (args[i].ToLowerInvariant())
            {
                case "--from-report": if (input != null) return Error("Specify one input report."); input = args[++i]; break;
                case "-o" or "--output": output = args[++i]; break;
                case "--format": format = args[++i].TrimStart('.').ToLowerInvariant(); break;
                case "--status": status = args[++i]; if (ParseStatus(status) == null) return Error("Unknown status: " + status); break;
                case "--json": json = true; break;
                case "--strict": strict = true; break;
                case "--allow-report-network": allowNetwork = true; break;
                default:
                    if (IsFlagToken(args[i]) || input != null) return Error("Unknown report option: " + args[i]);
                    input = args[i]; break;
            }
        }
        if (input == null) return Error("Specify an input report.");
        if (format != null && output == null) return Error("--format requires --output.");
        if (format != null && format is not ("csv" or "txt" or "xlsx" or "pdf" or "docx")) return Error("Unsupported report output format: " + format);
        var exportColumns = ResolveExportColumns(cf.Columns, out string? columnError);
        if (columnError != null) return Error(columnError);
        if (ApplyListingOptions(cf with { Columns = null }) is { } listingError) return Error(listingError);
        cf.StatusFilter = status?.ToLowerInvariant();
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            var imported = ReportImportService.Read(input, cts.Token, new ReportAudioAccess(allowNetwork),
                probeAudio: output == null && !json);
            if (!json) RememberReport(input);
            foreach (string warning in imported.Warnings) Console.Error.WriteLine(warning);
            var rows = ApplyResultFilters(imported.Rows, cf, ResultRoots(null, imported.Rows));
            if (output != null)
            {
                ExportService.ValidateDestination(output, new[] { input }.Concat(imported.Rows.Select(r => r.FilePath)));
                ExportService.Export(rows, output, columns: exportColumns, format: format, cts.Token);
                if (!json) RememberReport(output);
                Console.Error.WriteLine($"Exported {rows.Count} saved results to {output}.");
            }
            if (json)
            {
                using var stdout = CheckedStdout.Open();
                WriteJsonArray(rows, stdout);
            }
            else if (output == null) PrintAnalysisResults(rows, verbose: true);
            return strict && imported.Warnings.Count > 0 ? 2 : imported.Rows.Any(r => MatchesFailOn(r, cf.FailOn)) ? 3 : 0;
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    static int RunStats(string[] args)
    {
        if (args.Contains("--help"))
        {
            WriteHelp("USAGE: audioauditorcli stats [--from yyyy-MM-dd] [--to yyyy-MM-dd] [--json] [--png <file> [--overwrite]]\n"
                + "Read saved Wrapped statistics. Both dates are inclusive. Omit dates for all-time totals.\n"
                + "--png saves the summary as a 1080x1350 image card; --overwrite replaces an existing file.");
            return 0;
        }
        if (ValidateOptionValues(args) is { } invalid) return Error(invalid);
        DateTime? from = null, to = null; bool json = false, overwrite = false;
        string? png = null;
        for (int i = 0; i < args.Length; i++)
        {
            string option = args[i].ToLowerInvariant();
            if (option == "--json") { json = true; continue; }
            if (option == "--overwrite") { overwrite = true; continue; }
            if (option == "--png") { png = args[++i]; continue; }
            if (option is not ("--from" or "--to")) return Error("Unknown stats option: " + args[i]);
            if (!DateTime.TryParseExact(args[++i], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return Error("Use dates in yyyy-MM-dd format.");
            if (option == "--from") from = date; else to = date;
        }
        if (from > to || to == DateTime.MaxValue.Date) return Error("The date range is invalid.");
        if (png != null && json) return Error("Use --json or --png, not both.");
        if (png != null && !overwrite && File.Exists(png)) return Error($"{png} already exists. Add --overwrite to replace it.");
        var snapshot = from == null && to == null ? LocalStatsCollector.GetSnapshot()
            : LocalStatsCollector.GetSnapshotForRange(from ?? DateTime.MinValue, to?.AddDays(1) ?? DateTime.MaxValue);
        if (png != null)
        {
            WriteCliArtifact(png, Array.Empty<string>(), temporary => SaveWrappedCard(snapshot, char.ToUpperInvariant(StatsRangeLabel(from, to)[0]) + StatsRangeLabel(from, to)[1..], temporary),
                CancellationToken.None, overwrite);
            Console.WriteLine($"Saved Wrapped card: {Path.GetFullPath(png)}");
            return 0;
        }
        using var stdout = CheckedStdout.Open();
        if (json)
            stdout.WriteLine(JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        else
            foreach (string line in StatsSummaryLines(snapshot, from, to)) stdout.WriteLine(line);
        return 0;
    }

    static string StatsRangeLabel(DateTime? from, DateTime? to) => from == null && to == null ? "all time"
        : $"{from?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "start"} to {to?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "today"}";

    /// <summary>Readable totals and top lists. The raw document, event log included, is under --json.</summary>
    internal static IEnumerable<string> StatsSummaryLines(StatsData s, DateTime? from, DateTime? to)
    {
        string range = StatsRangeLabel(from, to);
        int plays = s.TrackPlayCounts.Values.Sum(t => t.PlayCount);
        if (plays == 0 && s.TotalListeningSeconds <= 0 && s.TotalFilesScanned == 0)
        {
            yield return $"No Wrapped statistics recorded for {range}.";
            yield break;
        }
        var listened = TimeSpan.FromSeconds(s.TotalListeningSeconds);
        yield return $"Wrapped statistics ({range})";
        yield return $"  Listening time:   {(int)listened.TotalHours}h {listened.Minutes:D2}m";
        yield return $"  Plays:            {plays:N0}";
        yield return $"  Files scanned:    {s.TotalFilesScanned:N0} in {s.ScanSessionCount:N0} {Noun(s.ScanSessionCount, "session")}";
        if (s.TotalLibraryBytes > 0) yield return $"  Library size:     {s.TotalLibraryBytes / (1024.0 * 1024 * 1024):N2} GB";
        if (s.BitrateCount > 0) yield return $"  Average bitrate:  {s.BitrateSum / s.BitrateCount:N0} kbps";
        if (s.LufsCount > 0) yield return $"  Average loudness: {s.LufsSum / s.LufsCount:F1} LUFS";
        if (s.ClippingDetectedCount > 0) yield return $"  Clipping found:   {s.ClippingDetectedCount:N0} {Noun(s.ClippingDetectedCount, "file")}";
        var tracks = s.TrackPlayCounts.Values.Where(t => t.PlayCount > 0).OrderByDescending(t => t.PlayCount).ThenByDescending(t => t.SecondsListened).Take(5).ToList();
        if (tracks.Count > 0)
        {
            yield return "  Top tracks:";
            for (int i = 0; i < tracks.Count; i++)
            {
                var t = tracks[i];
                string name = string.IsNullOrWhiteSpace(t.Artist) ? t.Title : $"{t.Artist} – {t.Title}";
                yield return $"    {i + 1}. {TerminalFrame.HumanText(name)} ({t.PlayCount:N0} {Noun(t.PlayCount, "play")})";
            }
        }
        foreach (var (label, counts) in new[] { ("Top artists", s.ArtistPlayCounts), ("Top albums", s.AlbumPlayCounts) })
        {
            var top = counts.Where(p => p.Value > 0 && !string.IsNullOrWhiteSpace(p.Key)).OrderByDescending(p => p.Value).Take(5).ToList();
            if (top.Count == 0) continue;
            yield return $"  {label}:";
            for (int i = 0; i < top.Count; i++)
                yield return $"    {i + 1}. {TerminalFrame.HumanText(top[i].Key)} ({top[i].Value:N0} {Noun(top[i].Value, "play")})";
        }
    }
}
