using System.Collections.Concurrent;
using System.Numerics;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

/// <summary>One copy in a duplicate group, with why it ranks where it does.</summary>
public sealed record RankedCopy(AudioFileInfo File, string Reason);

/// <summary>
/// Orders the copies of one recording best first, using the scan's own results: a genuine
/// verdict beats a FAKE one, lossless beats lossy, then real resolution or bitrate, less clipping
/// and finally the larger file.
/// </summary>
public static class DuplicateRanker
{
    public static IReadOnlyList<RankedCopy> Rank(IEnumerable<AudioFileInfo> group) =>
        group.OrderBy(StatusRank)
            .ThenBy(f => AudioAnalyzer.IsLosslessFile(f) ? 0 : 1)
            .ThenByDescending(f => AudioAnalyzer.IsLosslessFile(f) ? UsedBits(f) : 0)
            .ThenByDescending(f => AudioAnalyzer.IsLosslessFile(f) ? f.SampleRate : f.ActualBitrate > 0 ? f.ActualBitrate : f.ReportedBitrate)
            .ThenBy(f => f.ClippingPercentage)
            .ThenByDescending(f => f.FileSizeBytes)
            .Select(f => new RankedCopy(f, Describe(f)))
            .ToList();

    private static int StatusRank(AudioFileInfo file) => file.Status switch
    {
        AudioStatus.Valid => 0,
        AudioStatus.Optimized => 1,
        AudioStatus.Unknown => 2,
        AudioStatus.Analyzing => 3,
        AudioStatus.Fake => 4,
        _ => 5
    };

    private static int UsedBits(AudioFileInfo file) =>
        file.Resolution is { UsedBits: > 0 } resolution ? resolution.UsedBits : file.BitsPerSample;

    private static string Describe(AudioFileInfo file)
    {
        string status = file.Status switch
        {
            AudioStatus.Valid => "REAL",
            AudioStatus.Fake => "FAKE",
            AudioStatus.Corrupt => "CORRUPT",
            AudioStatus.Optimized => "OPTIMIZED",
            AudioStatus.Analyzing => "ANALYZING",
            _ => "UNKNOWN"
        };
        string format = file.FormatDisplay.TrimStart('.').ToUpperInvariant();
        string detail;
        if (AudioAnalyzer.IsLosslessFile(file))
        {
            int used = UsedBits(file);
            detail = file.SampleRate > 0
                ? $"{(used > 0 ? used + "-bit / " : "")}{file.SampleRate / 1000.0:0.#} kHz"
                : "";
        }
        else
        {
            int bitrate = file.ActualBitrate > 0 ? file.ActualBitrate : file.ReportedBitrate;
            detail = bitrate > 0 ? $"{bitrate} kbps" : "";
        }
        if (file.HasClipping && file.ClippingPercentage > 0) detail += $"{(detail.Length > 0 ? ", " : "")}clipping {file.ClippingPercentage:0.##}%";
        return $"{status} · {format}{(detail.Length > 0 ? " " + detail : "")}";
    }
}

/// <summary>
/// Finds files that hold the same recording by comparing Chromaprint audio fingerprints, so a
/// FLAC and an MP3 of one song match even though their tags, sizes and formats differ.
/// </summary>
public static class DuplicateAudioMatch
{
    /// <summary>Highest share of differing fingerprint bits still counted as the same recording.</summary>
    internal const double MatchBitErrorRate = 0.20;

    // fpcalc emits about 8 fingerprint values a second, so ±20 values covers ±2.5 s of offset
    // between copies (a trimmed lead-in, a different pregap).
    private const int MaxOffset = 20;
    private const double MinOverlap = 0.8;

    public sealed class ToolUnavailableException(string message) : Exception(message);

    /// <summary>The groups found, and how many eligible files could not be fingerprinted (and so were not compared).</summary>
    public sealed record Result(List<IGrouping<string, AudioFileInfo>> Groups, int Unfingerprinted);

    /// <summary>
    /// Groups files whose audio matches. With <paramref name="rememberFingerprints"/>, fingerprints
    /// are kept in the scan cache, so a second run only fingerprints files that changed; without it
    /// the cache is neither read nor written. Throws <see cref="ToolUnavailableException"/> when the
    /// fingerprint tool cannot be found.
    /// </summary>
    public static Task<Result> FindAsync(IReadOnlyList<AudioFileInfo> files,
        IProgress<(int Done, int Total)>? progress, CancellationToken cancellationToken, bool rememberFingerprints = true)
    {
        ArgumentNullException.ThrowIfNull(files);
        // File, database and CPU work from start to finish: never on the caller's UI thread.
        return Task.Run(() => FindCoreAsync(files, progress, cancellationToken, rememberFingerprints), cancellationToken);
    }

    private static async Task<Result> FindCoreAsync(IReadOnlyList<AudioFileInfo> files,
        IProgress<(int Done, int Total)>? progress, CancellationToken cancellationToken, bool rememberFingerprints)
    {
        var candidates = files.Where(f => f.DurationSeconds >= 10).ToList();
        var prints = new ConcurrentDictionary<AudioFileInfo, uint[]>(ReferenceEqualityComparer.Instance);
        var missing = new List<(AudioFileInfo File, FileInfo Stat)>();
        foreach (var file in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Stat(file) is not { } stat) continue;
            if (rememberFingerprints && ScanCacheService.TryGetFingerprint(FingerprintKey(file), stat.Length, stat.LastWriteTimeUtc) is { Length: > 0 } cached)
                prints[file] = cached;
            else missing.Add((file, stat));
        }

        // Only needed for files without a remembered fingerprint.
        if (missing.Count > 0 && AcoustIdService.FindFpcalc() == null && await AcoustIdService.EnsureFpcalcAsync(cancellationToken).ConfigureAwait(false) == null)
            throw new ToolUnavailableException(AudioAuditorSettings.OfflineMode
                ? "Audio matching needs the fpcalc fingerprint tool, which Offline Mode does not download. Turn Offline Mode off, or install fpcalc (Chromaprint)."
                : OperatingSystem.IsWindows()
                    ? "Audio matching needs the fpcalc fingerprint tool, and it could not be downloaded."
                    : "Audio matching needs the fpcalc fingerprint tool. Install Chromaprint (fpcalc) and make sure it is on your PATH.");

        int done = prints.Count;
        progress?.Report((done, candidates.Count));
        await Parallel.ForEachAsync(missing,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2), CancellationToken = cancellationToken },
            async (item, token) =>
            {
                var print = await AcoustIdService.GetRawFingerprint(item.File, token).ConfigureAwait(false);
                if (print is { Length: > 0 })
                {
                    prints[item.File] = print;
                    if (rememberFingerprints)
                        ScanCacheService.SetFingerprint(FingerprintKey(item.File), item.Stat.Length, item.Stat.LastWriteTimeUtc, print);
                }
                progress?.Report((Interlocked.Increment(ref done), candidates.Count));
            }).ConfigureAwait(false);

        var printed = candidates.Where(prints.ContainsKey).OrderBy(f => f.DurationSeconds).ToList();
        var matches = new ConcurrentBag<(int, int)>();
        Parallel.For(0, printed.Count, new ParallelOptions { CancellationToken = cancellationToken }, i =>
        {
            double window = Math.Max(3, printed[i].DurationSeconds * 0.02);
            var a = prints[printed[i]];
            for (int j = i + 1; j < printed.Count && printed[j].DurationSeconds - printed[i].DurationSeconds <= window; j++)
                if (Matches(a, prints[printed[j]])) matches.Add((i, j));
        });

        var parent = Enumerable.Range(0, printed.Count).ToArray();
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        foreach (var (i, j) in matches) parent[Find(j)] = Find(i);

        var groups = new List<IGrouping<string, AudioFileInfo>>();
        foreach (var members in printed.Select((file, index) => (Root: Find(index), File: file)).GroupBy(x => x.Root))
        {
            var copies = members.Select(x => x.File).ToList();
            if (copies.Count < 2) continue;
            var best = DuplicateRanker.Rank(copies)[0].File;
            string name = best.Title.Length > 0
                ? (best.Artist.Length > 0 ? best.Artist + " – " : "") + best.Title
                : Path.GetFileNameWithoutExtension(best.FileName);
            groups.Add(new Grouping("Same audio: " + name, copies));
        }
        return new Result(groups, candidates.Count - printed.Count);
    }

    /// <summary>
    /// The fingerprint's cache key. A CUE track's key carries its range, because its stamp is the
    /// audio image's: editing only the .cue sheet moves the track without touching that stamp.
    /// </summary>
    internal static string FingerprintKey(AudioFileInfo file) => file.IsCueVirtualTrack
        ? $"{file.FilePath}@{file.CueStartTime.Ticks}-{file.CueEndTime.Ticks}"
        : file.FilePath;

    private sealed class Grouping(string key, List<AudioFileInfo> items) : IGrouping<string, AudioFileInfo>
    {
        public string Key { get; } = key;
        public IEnumerator<AudioFileInfo> GetEnumerator() => items.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>The audio file behind a row (a CUE track's image), or null when it is gone.</summary>
    private static FileInfo? Stat(AudioFileInfo file)
    {
        try
        {
            var stat = new FileInfo(CueVirtualTracks.AudioPath(file));
            return stat.Exists ? stat : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    // A quick look at every 8th value (~120 values over two minutes) decides most pairs: unrelated
    // audio differs in about half its bits, so its sample rate sits far above this bound, while a
    // genuine match (at or under 20%) stays well below it even allowing for the smaller sample.
    private const int SampleStride = 8;
    private const double SampleRejectRate = 0.32;

    /// <summary>
    /// <c>BitErrorRate(a, b) &lt;= MatchBitErrorRate</c>, many times faster: each alignment is
    /// sampled first and only measured in full when the sample is close, a full measurement stops
    /// once it passes the bound, and the search ends at the first alignment that matches.
    /// </summary>
    internal static bool Matches(uint[] a, uint[] b)
    {
        int longer = Math.Max(a.Length, b.Length);
        if (a.Length == 0 || b.Length == 0) return false;
        for (int offset = -MaxOffset; offset <= MaxOffset; offset++)
        {
            int startA = Math.Max(0, offset), startB = Math.Max(0, -offset);
            int overlap = Math.Min(a.Length - startA, b.Length - startB);
            if (overlap < longer * MinOverlap) continue;
            long sampled = 0, sampleCount = 0;
            for (int i = 0; i < overlap; i += SampleStride, sampleCount++)
                sampled += BitOperations.PopCount(a[startA + i] ^ b[startB + i]);
            if (sampled > SampleRejectRate * 32 * sampleCount) continue;
            long limit = (long)(MatchBitErrorRate * 32 * overlap), differing = 0;
            int k = 0;
            for (; k < overlap && differing <= limit; k++)
                differing += BitOperations.PopCount(a[startA + k] ^ b[startB + k]);
            if (k == overlap && differing <= limit) return true;
        }
        return false;
    }

    /// <summary>
    /// The share of differing bits at the best alignment of two fingerprints, over an overlap of at
    /// least 80% of the longer one (so a short clip never matches the opening of a longer track);
    /// 1 when they cannot be aligned that far.
    /// </summary>
    internal static double BitErrorRate(uint[] a, uint[] b)
    {
        int longer = Math.Max(a.Length, b.Length);
        if (a.Length == 0 || b.Length == 0) return 1;
        double best = 1;
        for (int offset = -MaxOffset; offset <= MaxOffset; offset++)
        {
            int startA = Math.Max(0, offset), startB = Math.Max(0, -offset);
            int overlap = Math.Min(a.Length - startA, b.Length - startB);
            if (overlap < longer * MinOverlap) continue;
            long differing = 0;
            for (int i = 0; i < overlap; i++)
                differing += BitOperations.PopCount(a[startA + i] ^ b[startB + i]);
            best = Math.Min(best, differing / (32.0 * overlap));
        }
        return best;
    }
}
