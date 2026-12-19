using System.Globalization;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

/// <summary>
/// Signs that the tracks of one album folder did not come from the same release or source: mixed
/// formats, a FAKE track among genuine ones, gaps in the track numbering, stray album names.
/// Shared by the folder headers of both desktop builds and the CLI scan summary.
/// </summary>
public static class AlbumConsistency
{
    /// <summary>
    /// One line per issue, empty when the folder looks consistent. A folder only counts as an
    /// album when at least half its tracks share one album tag (or one CUE image); a folder of
    /// unrelated singles would otherwise trip every rule.
    /// </summary>
    public static IReadOnlyList<string> Check(IEnumerable<AudioFileInfo> rows)
    {
        var tracks = rows.Where(r => r.Status != AudioStatus.Analyzing).ToList();
        var issues = new List<string>();
        if (tracks.Count < 2) return issues;

        var albums = tracks.Where(t => !string.IsNullOrWhiteSpace(t.Album))
            .GroupBy(t => t.Album.Trim(), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count()).ToList();
        bool oneImage = tracks.All(t => t.IsCueVirtualTrack) && tracks.Select(t => t.CueSheetPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;
        if (!oneImage && (albums.Count == 0 || albums[0].Count() * 2 < tracks.Count)) return issues;

        var rates = tracks.Where(t => t.SampleRate > 0).GroupBy(t => t.SampleRate).OrderByDescending(g => g.Count()).ToList();
        if (rates.Count > 1)
            issues.Add("Mixed sample rates: " + string.Join(", ", rates.Select(g => $"{Kilohertz(g.Key)} ×{g.Count()}")));

        var lossless = tracks.Where(AudioAnalyzer.IsLosslessFile).ToList();
        int lossy = tracks.Count - lossless.Count;
        if (lossless.Count > 0 && lossy > 0)
            issues.Add($"Lossless and lossy files mixed: {lossless.Count} lossless, {lossy} lossy");

        var depths = lossless.Where(t => t.BitsPerSample > 0).GroupBy(t => t.BitsPerSample).OrderByDescending(g => g.Count()).ToList();
        if (depths.Count > 1)
            issues.Add("Mixed bit depths: " + string.Join(", ", depths.Select(g => $"{g.Key}-bit ×{g.Count()}")));

        int fake = tracks.Count(t => t.Status == AudioStatus.Fake);
        int real = tracks.Count(t => t.Status == AudioStatus.Valid);
        if (fake > 0 && real > 0)
            issues.Add($"{fake} of {tracks.Count} tracks FAKE: the folder may mix sources");

        // Disc 0 means untagged, which is disc 1 of a single-disc release.
        var numbered = tracks.Where(t => t.TrackNumber > 0).ToList();
        bool discsUntagged = numbered.All(t => t.DiscNumber <= 0);
        var discs = numbered.GroupBy(t => Math.Max(1, t.DiscNumber)).ToList();
        foreach (var disc in discs)
        {
            if (disc.Count() < 2) continue;
            string where = discs.Count > 1 ? $" on disc {disc.Key}" : "";
            var numbers = disc.Select(t => t.TrackNumber).ToList();
            var duplicated = numbers.GroupBy(n => n).Where(g => g.Count() > 1).Select(g => g.Key).Order().ToList();
            if (duplicated.Count > 0)
                issues.Add($"Track number used twice{where}: {Numbers(duplicated)}"
                    // Several discs in one folder without disc tags read as one disc whose numbering
                    // starts over: many repeats, beginning at 1.
                    + (discsUntagged && duplicated.Count > 1 && duplicated[0] == 1 ? " (disc numbers may be missing)" : ""));
            // A track number far above the folder's size is a broken tag (a year, a catalogue
            // number), not hundreds of missing tracks; enumerating up to it could also exhaust memory.
            int highest = numbers.Max();
            if (highest > MaxTrackNumberForGapCheck || highest > numbers.Count * 4) continue;
            var missing = Enumerable.Range(1, highest).Except(numbers).ToList();
            if (missing.Count > 0)
                issues.Add($"Missing {(missing.Count == 1 ? "track" : "tracks")}{where}: {Numbers(missing)}");
        }

        if (albums.Count > 1)
        {
            var stray = albums.Skip(1).ToList();
            issues.Add($"{DisplayText.Count(stray.Sum(g => g.Count()), "track")} tagged with another album: "
                + string.Join(", ", stray.Take(3).Select(g => $"\"{g.Key}\"")) + (stray.Count > 3 ? ", …" : ""));
        }

        return issues;
    }

    private const int MaxTrackNumberForGapCheck = 999;

    private static string Kilohertz(int rate) =>
        (rate / 1000.0).ToString("0.###", CultureInfo.CurrentCulture) + " kHz";

    private static string Numbers(IReadOnlyList<int> values) =>
        string.Join(", ", values.Take(8)) + (values.Count > 8 ? $" and {values.Count - 8} more" : "");
}
