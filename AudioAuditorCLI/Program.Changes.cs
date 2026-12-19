using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using CacheState = AudioQualityChecker.Services.ScanCacheService.CacheState;

namespace AudioQualityChecker.CLI;

partial class Program
{
    // ═══════════════════════════════════════════
    //  scan --changed: only what is new since the last scan
    // ═══════════════════════════════════════════

    static Dictionary<string, (CacheState State, AudioFileInfo? Previous)> ClassifyAgainstCache(IEnumerable<string> files, string fingerprint)
    {
        var states = new Dictionary<string, (CacheState, AudioFileInfo?)>(PathComparer);
        foreach (string file in files)
        {
            try
            {
                var stat = new FileInfo(file);
                states[file] = (ScanCacheService.Classify(file, stat.Length, stat.LastWriteTimeUtc, fingerprint, out var previous), previous);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { states[file] = (CacheState.Missing, null); }
        }
        return states;
    }

    /// <summary>One line, for example "+3 new · 1 modified · 1 new fake since your last scan".</summary>
    static string ChangeSummary(IReadOnlyCollection<(CacheState State, AudioFileInfo? Previous, AudioFileInfo Now)> changes, int unchanged)
    {
        if (changes.Count == 0)
            return $"No new or changed files since your last scan ({unchanged:N0} unchanged).";
        var parts = new List<string>();
        int added = changes.Count(c => c.State == CacheState.Missing);
        int modified = changes.Count(c => c.State == CacheState.Modified);
        int rechecked = changes.Count(c => c.State == CacheState.Outdated);
        if (added > 0) parts.Add($"+{added:N0} new");
        if (modified > 0) parts.Add($"{modified:N0} modified");
        if (rechecked > 0) parts.Add($"{rechecked:N0} rechecked (settings or detector update)");
        int fakes = changes.Count(c => c.Now.Status == AudioStatus.Fake && c.Previous?.Status != AudioStatus.Fake);
        int ai = changes.Count(c => c.Now.IsAiPossibleOrYes && c.Previous?.IsAiPossibleOrYes != true);
        if (fakes > 0) parts.Add($"{fakes:N0} new fake");
        if (ai > 0) parts.Add($"{ai:N0} newly flagged AI");
        return string.Join(" · ", parts) + $" since your last scan; {unchanged:N0} unchanged.";
    }

    static int ReportChanges(List<AudioFileInfo> results, Dictionary<string, (CacheState State, AudioFileInfo? Previous)> before,
        CommonFlags cf, bool verbose, bool json, int exitCode)
    {
        var changes = new List<(CacheState State, AudioFileInfo? Previous, AudioFileInfo Now)>();
        foreach (var row in results)
        {
            var (state, previous) = before.TryGetValue(row.FilePath, out var b) ? b : (CacheState.Missing, null);
            if (state != CacheState.Current) changes.Add((state, previous, row));
        }
        int unchanged = results.Count - changes.Count;
        var changed = changes.SelectMany(c => ExpandCliCueRows(c.Now)).ToList();
        var shown = ApplyResultFilters(changed, cf, ResultRoots(cf.Paths, changed));
        string summary = ChangeSummary(changes, unchanged);
        if (json)
        {
            PrintJson(shown);
            Console.Error.WriteLine(summary);
        }
        else
        {
            if (shown.Count > 0) PrintAnalysisResults(shown, verbose, cf.Paths);
            else _lastListing = new();
            // Search and results still cover the whole library, not only what changed.
            var all = results.SelectMany(ExpandCliCueRows).ToList();
            _sessionResults = all;
            _sessionRoots = ResultRoots(cf.Paths, all);
            Console.WriteLine();
            ColorWriteLine(ConsoleColor.Cyan, "  " + summary);
        }
        SaveCliCache();
        CleanupTempDirs();
        return exitCode;
    }
}
