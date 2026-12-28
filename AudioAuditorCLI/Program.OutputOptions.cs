using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    // ═══════════════════════════════════════════
    //  --sort, --filter, --columns, --fail-on
    //  Shared by scan, export, report and the streaming scan. They shape what is
    //  shown and how the run exits; analysis itself is unaffected.
    // ═══════════════════════════════════════════

    /// <summary>Everything <c>--fail-on</c> accepts: the statuses plus the search flag words.</summary>
    static IEnumerable<string> FailOnTerms =>
        new[] { "fake", "corrupt", "unknown", "optimized", "real" }.Concat(QueryFlags.Keys);

    static bool TryParseOutputFlag(string[] args, ref int i, ref CommonFlags flags, out string? errorMsg)
    {
        errorMsg = null;
        string option = args[i].ToLowerInvariant();
        if (option is not ("--sort" or "--filter" or "--columns" or "--fail-on")) return false;
        if (i + 1 >= args.Length || IsMissingValue(option, args[i + 1]))
        {
            errorMsg = $"Missing value for {args[i]}.";
            return true;
        }
        string value = args[++i];
        switch (option)
        {
            case "--sort":
                if (ParseResultSort(value) is { } sort) flags.Sort = sort;
                else errorMsg = $"Unknown sort: {value}. Use name, cutoff, bitrate or status.";
                break;
            case "--filter":
                flags.Filter = value;
                errorMsg = QueryError(ParseQuery(value));
                break;
            case "--columns":
                flags.Columns = SplitList(value);
                if (flags.Columns.Length == 0) errorMsg = "--columns needs at least one column.";
                break;
            case "--fail-on":
                flags.FailOn = SplitList(value).Select(t => t.ToLowerInvariant()).ToArray();
                string? unknown = flags.FailOn.FirstOrDefault(t => !FailOnTerms.Contains(t, StringComparer.OrdinalIgnoreCase));
                if (flags.FailOn.Length == 0) errorMsg = "--fail-on needs at least one condition.";
                else if (unknown != null) errorMsg = $"Unknown --fail-on condition: {unknown}. Use {string.Join(", ", FailOnTerms)}.";
                break;
        }
        return true;
    }

    static string[] SplitList(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    static bool MatchesFailOn(AudioFileInfo r, string[]? failOn) =>
        failOn != null && failOn.Any(term => ParseStatus(term) is { } status
            ? r.Status == status
            : QueryFlags.TryGetValue(term, out var flag) && flag(r));

    /// <summary>Applies <c>--status</c> and <c>--filter</c>, then <c>--sort</c> for machine output.</summary>
    static List<AudioFileInfo> ApplyResultFilters(IEnumerable<AudioFileInfo> rows, CommonFlags cf, IReadOnlyList<string> roots)
    {
        var status = cf.StatusFilter == null ? null : ParseStatus(cf.StatusFilter);
        var terms = string.IsNullOrWhiteSpace(cf.Filter) ? null : ParseQuery(cf.Filter);
        var folders = new Dictionary<string, string>(PathComparer);
        var kept = rows.Where(r =>
        {
            if (status != null && r.Status != status) return false;
            if (terms == null) return true;
            string folder = ResultFolder(r);
            if (!folders.TryGetValue(folder, out var display)) folders[folder] = display = FolderDisplay(folder, roots);
            return MatchesQuery(r, terms, display);
        });
        return (cf.Sort is { } sort ? SortRows(kept, sort) : kept).ToList();
    }

    /// <summary>Makes the listing follow this run's <c>--sort</c> and <c>--columns</c>.</summary>
    static string? ApplyListingOptions(CommonFlags cf)
    {
        _browserRequestedSort = cf.Sort;
        _resultSort = cf.Sort ?? ParseResultSort(_ui.Sort) ?? ResultSort.Name;
        if (cf.Columns != null && cf.Columns.FirstOrDefault(k => FindTableColumn(k) == null && !IsAlwaysShownColumn(k)) is { } unknown)
            return $"Unknown column: {unknown}. Use {string.Join(", ", TableColumns.Select(c => c.Key))}.";
        // Reset every run, so one scan's --columns doesn't stick to the next scan in interactive mode.
        _tableColumns = (cf.Columns ?? _ui.Columns)?.Where(k => !IsAlwaysShownColumn(k)).Select(k => k.ToLowerInvariant()).ToArray();
        return null;
    }

    static bool IsAlwaysShownColumn(string key) => key.ToLowerInvariant() is "status" or "name" or "file";

    /// <summary>Short column keys that name an export header; any export header also works as-is.</summary>
    static readonly Dictionary<string, string> ExportColumnAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["name"] = "File Name", ["file"] = "File Name", ["path"] = "File Path", ["bitrate"] = "Detected Bitrate",
        ["cutoff"] = "Max Frequency", ["tp"] = "True Peak", ["dr"] = "Dynamic Range", ["rg"] = "Replay Gain",
        ["defects"] = "Audio Defects", ["riplog"] = "Rip Log", ["ai"] = "AI",
    };

    /// <summary>The export layout for <c>--columns</c>, or null to keep the full default layout.</summary>
    static List<ExportColumnInfo>? ResolveExportColumns(string[]? keys, out string? error)
    {
        error = null;
        if (keys == null) return null;
        var columns = new List<ExportColumnInfo>();
        foreach (string key in keys)
        {
            string header = ExportColumnAliases.GetValueOrDefault(key, key);
            var match = ExportService.DefaultColumns.FirstOrDefault(c => c.Header.Equals(header, StringComparison.OrdinalIgnoreCase));
            if (match.Header == null)
            {
                error = $"Unknown export column: {key}. Use a short name ({string.Join(", ", ExportColumnAliases.Keys)}) "
                    + $"or a header: {string.Join(", ", ExportService.DefaultColumns.Select(c => c.Header))}.";
                return null;
            }
            columns.Add(new ExportColumnInfo { Header = match.Header, BindingPath = match.BindingPath, DisplayIndex = columns.Count });
        }
        return columns;
    }
}
