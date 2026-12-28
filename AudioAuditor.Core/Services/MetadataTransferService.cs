using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

public sealed record MetadataTransferMatch(
    AudioFileInfo Target, PastedMetadataService.SourceTagSet? Source,
    double Confidence, bool RequiresReview, string Reason);

public sealed record MetadataTransferOperationResult(
    MetadataEnrichmentChange Change, bool Succeeded, string Message, string? NewPath = null);

public sealed class MetadataTransferApplySummary
{
    public List<MetadataTransferOperationResult> Results { get; } = new();
    public bool Cancelled { get; set; }
    public int Succeeded => Results.Count(r => r.Succeeded);
    public int Failed => Results.Count(r => !r.Succeeded);
}

/// <summary>Builds reviewed local metadata operations and retains results after partial completion.</summary>
public static class MetadataTransferService
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static PastedMetadataResult MatchFolder(
        IReadOnlyList<PastedMetadataService.SourceTagSet> sources,
        IReadOnlyList<AudioFileInfo> targets, ISet<MetadataEnrichmentField> fields,
        StringComparer pathComparer, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var result = new PastedMetadataResult { Kind = PastedMetadataKind.Tracklist };
        if (fields.Count == 0) { result.Summary = "Pick at least one field to copy."; return result; }
        result.Errors.AddRange(sources.Where(s => s.ReadError.Length > 0).Select(s => $"{s.FileName}: {s.ReadError}"));
        var uniqueSources = sources.Where(s => s.ReadError.Length == 0).DistinctBy(s => s.FilePath, pathComparer).ToArray();
        result.Sources.AddRange(uniqueSources);
        // Every target is scored against every source: parse and normalize each name once, not once per pair.
        var sourceKeys = uniqueSources.Select(source => (Source: source, Key: KeyOf(source))).ToArray();
        var rankings = targets.DistinctBy(t => t.FilePath, pathComparer).Select(target =>
        {
            var key = KeyOf(target);
            return new
            {
                Target = target,
                Key = key,
                Candidates = sourceKeys.Where(s => { ct.ThrowIfCancellationRequested(); return !pathComparer.Equals(s.Source.FilePath, target.FilePath); })
                    .Select(s => (s.Source, Score: MatchScore(key, s.Key)))
                    // Keep only the best alternative for ambiguity checks; all sources remain available for manual selection.
                    .OrderByDescending(s => s.Score).ThenBy(s => s.Source.FilePath, pathComparer).Take(2).ToArray()
            };
        }).ToArray();
        // For each source, the two highest-scoring targets that rank it: whether another target
        // contests a source is then one lookup instead of a scan over every target.
        var contenders = new Dictionary<string, (object? First, double FirstScore, double SecondScore)>(pathComparer);
        foreach (var ranking in rankings)
            foreach (var (source, score) in ranking.Candidates)
            {
                var entry = contenders.TryGetValue(source.FilePath, out var found) ? found : (null, double.NegativeInfinity, double.NegativeInfinity);
                contenders[source.FilePath] = score > entry.FirstScore ? (ranking, score, entry.FirstScore)
                    : (entry.First, entry.FirstScore, Math.Max(entry.SecondScore, score));
            }
        var used = new HashSet<string>(pathComparer);
        foreach (var ranking in rankings.OrderByDescending(r => r.Candidates.FirstOrDefault().Score)
                     .ThenBy(r => r.Target.FilePath, pathComparer))
        {
            ct.ThrowIfCancellationRequested();
            var candidates = ranking.Candidates.Where(c => !used.Contains(c.Source.FilePath)).ToArray();
            var ranked = ranking.Candidates;
            bool fallback = candidates.Length == 0 && ranking.Candidates.Length == 2;
            if (fallback)
            {
                // Both preferred sources went to better-matched targets. Only then look further,
                // so a valid third source is not reported as "no close match".
                ranked = candidates = sourceKeys
                    .Where(s => { ct.ThrowIfCancellationRequested(); return !used.Contains(s.Source.FilePath) && !pathComparer.Equals(s.Source.FilePath, ranking.Target.FilePath); })
                    .Select(s => (s.Source, Score: MatchScore(ranking.Key, s.Key)))
                    .OrderByDescending(s => s.Score).ThenBy(s => s.Source.FilePath, pathComparer).Take(2).ToArray();
            }
            var best = candidates.FirstOrDefault();
            if (best.Source == null || best.Score < 0.4)
            {
                result.Matches.Add(new(ranking.Target, null, best.Score, true, "No close match; left untouched"));
                continue;
            }
            bool tied = ranked.Count(c => Math.Abs(c.Score - best.Score) <= 0.05 + 1e-9) > 1;
            // A fallback source is what was left after this target's preferred ones went elsewhere,
            // so it is always offered for review rather than applied unseen.
            bool contested = fallback || contenders.TryGetValue(best.Source.FilePath, out var rivals)
                && (ReferenceEquals(rivals.First, ranking) ? rivals.SecondScore : rivals.FirstScore) >= best.Score - 0.05 - 1e-9;
            bool review = best.Score < MetadataEnrichmentService.HighConfidenceThreshold || tied || contested;
            string reason = tied || contested ? "Ambiguous match; confirm the source" : review
                ? "Similar title or filename; confirm the source" : "Strong title or filename match";
            result.Matches.Add(new(ranking.Target, best.Source, best.Score, review, reason));
            used.Add(best.Source.FilePath);
            foreach (var field in fields)
            {
                if (field is MetadataEnrichmentField.CoverArt or MetadataEnrichmentField.FileName) continue;
                if (best.Source.Values.TryGetValue(field, out var value) && !string.IsNullOrWhiteSpace(value))
                    result.Changes.Add(Change(ranking.Target, best.Source, field, value, best.Score, review, reason));
            }
            if (fields.Contains(MetadataEnrichmentField.CoverArt) && best.Source.HasCover && !review)
                result.CoverPairs.Add((best.Source.FilePath, ranking.Target.FilePath));
            if (fields.Contains(MetadataEnrichmentField.FileName))
            {
                string name = Path.GetFileNameWithoutExtension(best.Source.FileName) + Path.GetExtension(ranking.Target.FileName);
                if (!string.Equals(name, ranking.Target.FileName, StringComparison.Ordinal))
                    result.Changes.Add(Change(ranking.Target, best.Source, MetadataEnrichmentField.FileName,
                        name, best.Score, review, reason));
            }
        }
        result.MatchedFiles = result.Matches.Count(m => m.Source != null);
        int reviewCount = result.Matches.Count(m => m.Source != null && m.RequiresReview);
        result.Summary = $"Matched {result.MatchedFiles} of {targets.Count} destination files. "
            + $"{reviewCount} need match review; {targets.Count - result.MatchedFiles} left unmatched.";
        return result;
    }

    /// <summary>A name's matching inputs, normalized once.</summary>
    private readonly record struct MatchKey(string Title, string Stem, int Track);

    private static MatchKey KeyOf(AudioFileInfo target)
    {
        var parsed = FilenameMetadataParser.Parse(target.FileName);
        string title = string.IsNullOrWhiteSpace(target.Title) ? parsed.Title : target.Title;
        return new(MetadataEnrichmentService.NameKey(title),
            MetadataEnrichmentService.NameKey(Path.GetFileNameWithoutExtension(target.FileName)), parsed.TrackNumber);
    }

    private static MatchKey KeyOf(PastedMetadataService.SourceTagSet source) => new(MetadataEnrichmentService.NameKey(source.Title),
        MetadataEnrichmentService.NameKey(Path.GetFileNameWithoutExtension(source.FileName)), source.TrackNumber);

    private static double MatchScore(AudioFileInfo target, PastedMetadataService.SourceTagSet source)
        => MatchScore(KeyOf(target), KeyOf(source));

    private static double MatchScore(MatchKey target, MatchKey source)
    {
        double score = Math.Max(MetadataEnrichmentService.KeySimilarity(target.Title, source.Title),
            0.95 * MetadataEnrichmentService.KeySimilarity(target.Stem, source.Stem));
        if (target.Track > 0 && source.Track == target.Track) score += 0.05;
        return Math.Min(1, score);
    }

    public static PastedMetadataResult ChooseSource(PastedMetadataService.SourceTagSet source,
        AudioFileInfo target, ISet<MetadataEnrichmentField> fields)
    {
        var result = new PastedMetadataResult();
        if (source.ReadError.Length > 0 || PathComparer.Equals(source.FilePath, target.FilePath)) return result;
        double score = MatchScore(target, source);
        const string reason = "Source chosen manually";
        result.Matches.Add(new(target, source, score, false, reason));
        foreach (var field in fields)
        {
            if (field is MetadataEnrichmentField.CoverArt or MetadataEnrichmentField.FileName) continue;
            if (source.Values.TryGetValue(field, out var value) && !string.IsNullOrWhiteSpace(value))
                result.Changes.Add(Change(target, source, field, value, score, false, reason));
        }
        if (fields.Contains(MetadataEnrichmentField.FileName))
        {
            string name = Path.GetFileNameWithoutExtension(source.FileName) + Path.GetExtension(target.FileName);
            if (name != target.FileName) result.Changes.Add(Change(target, source, MetadataEnrichmentField.FileName, name, score, false, reason));
        }
        foreach (var change in result.Changes) change.SourceChosenByUser = true;
        result.MatchedFiles = 1;
        return result;
    }

    private static MetadataEnrichmentChange Change(AudioFileInfo target, PastedMetadataService.SourceTagSet source,
        MetadataEnrichmentField field, string value, double score, bool review, string reason) => new()
    {
        FilePath = target.FilePath, FileName = target.FileName, Field = field, NewValue = value.Trim(),
        OldValue = field switch { MetadataEnrichmentField.Title => target.Title, MetadataEnrichmentField.Artist => target.Artist,
            MetadataEnrichmentField.Album => target.Album, MetadataEnrichmentField.FileName => target.FileName, _ => "" },
        SourceFilePath = source.FilePath, Provider = "Local file", Reason = reason,
        Confidence = score, RequiresMatchReview = review, IsSelected = !review
    };

    public static void AddCoverChanges(PastedMetadataResult preview, IEnumerable<(string SourcePath, string TargetPath)> pairs,
        IReadOnlyList<AudioFileInfo> targets, CancellationToken ct = default)
    {
        var artwork = new Dictionary<string, TagLib.IPicture[]>(StringComparer.Ordinal);
        foreach (var pair in pairs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var source = TagLib.File.Create(pair.SourcePath);
                if (source.Tag.Pictures.Length == 0) continue;
                var pictures = source.Tag.Pictures;
                string artworkKey = JsonSerializer.Serialize(pictures.Select(p => new
                    { Hash = Convert.ToHexString(SHA256.HashData(p.Data.Data)), p.Type, p.MimeType, p.Description }));
                if (!artwork.TryGetValue(artworkKey, out var captured))
                    artwork[artworkKey] = captured = CopyPictures(pictures);
                var match = preview.Matches.FirstOrDefault(m => m.Target.FilePath == pair.TargetPath);
                var target = targets.First(t => t.FilePath == pair.TargetPath);
                preview.Changes.Add(new MetadataEnrichmentChange
                {
                    FilePath = target.FilePath, FileName = target.FileName, Field = MetadataEnrichmentField.CoverArt,
                    SourceFilePath = pair.SourcePath, NewValue = $"Replace embedded artwork ({source.Tag.Pictures.Length} images)",
                    LocalPictures = captured,
                    IsSelected = match?.RequiresReview != true, RequiresMatchReview = match?.RequiresReview == true,
                    Confidence = match?.Confidence ?? 1, Reason = match?.Reason ?? "Copy embedded artwork", Provider = "Local file"
                });
            }
            catch (Exception ex) { preview.Errors.Add($"{Path.GetFileName(pair.SourcePath)}: {ex.Message}"); }
        }
    }

    /// <summary>Reads each destination once; an unreadable destination never produces writable rows.</summary>
    public static void ReadDestinationValues(PastedMetadataResult preview, CancellationToken ct = default)
    {
        foreach (var group in preview.Changes.GroupBy(c => c.FilePath, PathComparer).ToList())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var file = TagLib.File.Create(group.Key);
                foreach (var change in group)
                {
                    change.OldValue = change.Field == MetadataEnrichmentField.FileName ? Path.GetFileName(group.Key)
                        : TagValue(TagFields.Of(file), change.Field);
                    if (change.LocalPictures != null && PicturesEqual(change.LocalPictures, file.Tag.Pictures))
                        preview.Changes.Remove(change);
                }
            }
            catch (Exception ex)
            {
                preview.Changes.RemoveAll(c => c.FilePath == group.Key);
                preview.Errors.Add($"{Path.GetFileName(group.Key)}: {ex.Message}");
            }
        }
        preview.Changes.RemoveAll(c => c.Field != MetadataEnrichmentField.CoverArt && c.OldValue == c.NewValue);
    }

    public static string TagValue(TagLib.Tag tag, MetadataEnrichmentField field) => field switch
    {
        MetadataEnrichmentField.Title => tag.Title ?? "",
        MetadataEnrichmentField.Artist => TagFields.Artist(tag),
        MetadataEnrichmentField.Album => tag.Album ?? "",
        MetadataEnrichmentField.AlbumArtist => TagFields.AlbumArtist(tag),
        MetadataEnrichmentField.Genre => TagFields.Genre(tag),
        MetadataEnrichmentField.Composer => TagFields.Composer(tag),
        MetadataEnrichmentField.Comment => tag.Comment ?? "",
        MetadataEnrichmentField.Lyrics => tag.Lyrics ?? "",
        MetadataEnrichmentField.Copyright => tag.Copyright ?? "",
        MetadataEnrichmentField.Year => Number(tag.Year),
        MetadataEnrichmentField.TrackNumber => Number(tag.Track),
        MetadataEnrichmentField.DiscNumber => Number(tag.Disc),
        MetadataEnrichmentField.CoverArt => $"{tag.Pictures.Length} embedded images",
        _ => ""
    };

    private static string Number(uint value) => value == 0 ? "" : value.ToString(CultureInfo.InvariantCulture);

    private static bool PicturesEqual(TagLib.IPicture[] left, TagLib.IPicture[] right) =>
        left.Length == right.Length && left.Zip(right).All(p => p.First.Type == p.Second.Type
            && p.First.MimeType == p.Second.MimeType && p.First.Description == p.Second.Description
            && p.First.Data.Data.AsSpan().SequenceEqual(p.Second.Data.Data));

    public static List<string> ValidateNumbers(IEnumerable<MetadataEnrichmentChange> changes) => changes
        .Where(c => c.Field is MetadataEnrichmentField.Year or MetadataEnrichmentField.TrackNumber or MetadataEnrichmentField.DiscNumber)
        .Where(c => !string.IsNullOrWhiteSpace(c.NewValue)
                    && !uint.TryParse(c.NewValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        .Select(c => $"{c.FileName}: {c.Field} must be a whole number (got \"{c.NewValue}\").")
        .Concat(changes.Where(c => c.Field == MetadataEnrichmentField.Year && MetadataEditService.YearError(c.NewValue) != null)
            .Select(c => $"{c.FileName}: {MetadataEditService.YearError(c.NewValue)}")).ToList();

    public static async Task<MetadataTransferApplySummary> ApplyAsync(IEnumerable<MetadataEnrichmentChange> changes,
        bool createBackups, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        // The UI can edit its rows while a worker runs; only these detached copies are written.
        var artwork = new Dictionary<TagLib.IPicture[], TagLib.IPicture[]>();
        var selected = changes.Where(c => c.IsSelected).Select(c => Clone(c, artwork)).ToArray();
        var applied = await Task.Run(async () =>
        {
            var result = new MetadataTransferApplySummary();
            var invalid = ValidateNumbers(selected);
            if (invalid.Count > 0)
            {
                foreach (var change in selected) result.Results.Add(new(change, false, string.Join("\n", invalid)));
                return result;
            }
            var writer = new MetadataEnrichmentService();
            foreach (var group in selected.GroupBy(c => c.FilePath, PathComparer))
            {
                if (ct.IsCancellationRequested) { result.Cancelled = true; break; }
                progress?.Report($"Writing {Path.GetFileName(group.Key)}…");
                var tags = group.Where(c => c.Field != MetadataEnrichmentField.FileName).ToArray();
                if (tags.Length > 0)
                {
                    // Finish a file before observing cancellation so completed writes retain their results.
                    var summary = await writer.ApplyAsync(tags, createBackups).ConfigureAwait(false);
                    bool saved = summary.WrittenPaths.Contains(group.Key, PathComparer);
                    foreach (var change in tags)
                        result.Results.Add(new(change, saved, saved ? "Saved" : string.Join("\n", summary.Errors)));
                    if (!saved)
                    {
                        foreach (var rename in group.Where(c => c.Field == MetadataEnrichmentField.FileName))
                            result.Results.Add(new(rename, false, "Skipped: metadata could not be saved"));
                        continue;
                    }
                }
                foreach (var rename in group.Where(c => c.Field == MetadataEnrichmentField.FileName))
                {
                    if (ct.IsCancellationRequested) { result.Cancelled = true; break; }
                    try
                    {
                        string target = Path.Combine(Path.GetDirectoryName(group.Key)!, rename.NewValue);
                        if (Path.GetFileName(rename.NewValue) != rename.NewValue)
                            throw new IOException("The new name must be a filename in the destination folder.");
                        if (createBackups) FileRenamer.CreateBackup(group.Key);
                        var outcome = FileRenamer.Rename(group.Key, target);
                        bool renamed = outcome == RenameOutcome.Renamed;
                        result.Results.Add(new(rename, renamed, renamed ? "Renamed" : $"Rename skipped: {outcome}", renamed ? target : null));
                    }
                    catch (Exception ex) { result.Results.Add(new(rename, false, ex.Message)); }
                }
            }
            result.Cancelled |= ct.IsCancellationRequested;
            return result;
        });
        FavoritesService.MigratePaths(applied.Results.Where(row => row.Succeeded && row.NewPath != null)
            .Select(row => (row.Change.FilePath, row.NewPath!)).ToArray());
        return applied;
    }

    private static TagLib.IPicture[] CopyPictures(TagLib.IPicture[] pictures) => pictures.Select(p =>
        (TagLib.IPicture)new TagLib.Picture(new TagLib.ByteVector(p.Data.Data.ToArray()))
            { MimeType = p.MimeType, Type = p.Type, Description = p.Description }).ToArray();

    internal static MetadataEnrichmentChange Clone(MetadataEnrichmentChange c) => Clone(c, new Dictionary<TagLib.IPicture[], TagLib.IPicture[]>());

    private static MetadataEnrichmentChange Clone(MetadataEnrichmentChange c, Dictionary<TagLib.IPicture[], TagLib.IPicture[]> artwork)
    {
        TagLib.IPicture[]? pictures = null;
        if (c.LocalPictures != null && !artwork.TryGetValue(c.LocalPictures, out pictures))
            artwork[c.LocalPictures] = pictures = CopyPictures(c.LocalPictures);
        return new()
        {
            FilePath = c.FilePath, FileName = c.FileName, Field = c.Field, OldValue = c.OldValue, NewValue = c.NewValue,
            IsSelected = true, SourceFilePath = c.SourceFilePath, RequiresMatchReview = c.RequiresMatchReview,
            Confidence = c.Confidence, Provider = c.Provider, Reason = c.Reason, CoverUrl = c.CoverUrl,
            SourceChosenByUser = c.SourceChosenByUser,
            LocalPictures = pictures
        };
    }
}
