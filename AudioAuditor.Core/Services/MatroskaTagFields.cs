using System;
using System.Collections.Generic;
using MatroskaTag = TagLib.Matroska.Tag;
using SimpleTag = TagLib.Matroska.SimpleTag;
using TargetType = TagLib.Matroska.TargetType;

namespace AudioQualityChecker.Services;

/// <summary>
/// Reads and writes Matroska tags at the right level of the container's tag hierarchy.
///
/// Every other custom-field path in the app enumerates Xiph / Apple / ID3v2 / APE and falls off the
/// end for a .mka, so an .mka got no AUDIOAUDITOR_* fields at all, its ReplayGain was invisible to
/// both the reader and the stripper, and its encoder strings never reached the AI scan. TagLib#
/// does ship a complete Matroska implementation — nothing here reimplements it — but its generic
/// <c>File.Tag</c> only ever hands back the *medium* (album-level) tag, which is why the fields
/// have to be addressed by target level explicitly.
///
/// Matroska nests its tags: a Tags element holds one Tag per target level (COLLECTION 70,
/// ALBUM 50, TRACK 30, …), each holding SimpleTags that may themselves nest. Per-track measurements
/// belong at TRACK; writing them at album level is exactly the flattening that ffmpeg's
/// key/value metadata model forces and that this exists to avoid.
///
/// Every method is a no-op returning null/false/empty for a non-Matroska file, so call sites stay
/// one-line guards. Nothing here throws for malformed input.
/// </summary>
internal static class MatroskaTagFields
{
    /// <summary>Guards a file crafted to nest SimpleTags without end.</summary>
    private const int MaxNestDepth = 4;

    /// <summary>Separates a nested SimpleTag from its parent when flattened by <see cref="Enumerate"/>.</summary>
    private const char NestSeparator = '/';

    /// <summary>The Matroska tag TagLib hands back for this file, or null when it isn't Matroska.</summary>
    public static MatroskaTag? Anchor(TagLib.File? file) => file?.Tag as MatroskaTag;

    /// <summary>
    /// The tag at <paramref name="level"/>, or null when the file isn't Matroska or has no tag
    /// there. Comparison is on TargetTypeValue, not the enum, because TagLib buckets the fine
    /// grained types down to their decade (SONG 31 and TRACK 30 are both the 30 bucket).
    /// </summary>
    /// <remarks>Private: an overload pair taking a nullable Tag and a nullable File is ambiguous
    /// at a bare <c>null</c> argument, and only the File form is worth calling from outside.</remarks>
    private static MatroskaTag? Level(MatroskaTag? anchor, TargetType level, bool create)
    {
        var tags = anchor?.Tags;
        if (tags == null) return null;

        ushort want = Bucket(level);
        foreach (var tag in tags)
            if (tag != null && tag.TargetTypeValue == want) return tag;

        // The constructor registers the new tag with the collection; the return value is the same
        // instance, so this is not the discarded-result pattern it looks like.
        return create ? new MatroskaTag(tags, level) : null;
    }

    /// <inheritdoc cref="Level(MatroskaTag,TargetType,bool)"/>
    public static MatroskaTag? Level(TagLib.File? file, TargetType level, bool create = false)
        => Level(Anchor(file), level, create);

    /// <summary>True when TagLib opened this file as Matroska.</summary>
    public static bool IsMatroska(TagLib.File? file) => Anchor(file) != null;

    /// <summary>
    /// Writes <paramref name="key"/>=<paramref name="value"/> as a SimpleTag at
    /// <paramref name="level"/>, creating the level's tag if the file has none. False when
    /// <paramref name="anchor"/> is not a Matroska tag, which is what the caller's switch wants.
    /// </summary>
    public static bool TrySet(MatroskaTag? anchor, TargetType level, string key, string value)
    {
        var tag = Level(anchor, level, create: true);
        if (tag == null) return false;

        tag.Set(key, null, value);
        return true;
    }

    /// <summary>
    /// The value of <paramref name="key"/> at <paramref name="level"/>. With
    /// <paramref name="inherit"/> the lookup walks up to the higher target levels, which is how
    /// Matroska expects an album-wide value to apply to its tracks.
    /// </summary>
    public static string? Get(TagLib.File? file, string key, TargetType level = TargetType.TRACK, bool inherit = true)
    {
        var tag = Level(file, level);

        // With no tag at this level there is nothing to inherit *from* either: Get walks Parent,
        // and a tag that does not exist has none. Fall back to the anchor, which is where a file
        // tagged at one level only keeps everything.
        tag ??= inherit ? Anchor(file) : null;
        if (tag == null) return null;

        try
        {
            var values = tag.Get(key, null, inherit);
            if (values == null) return null;

            foreach (var value in values)
                if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        catch { /* a malformed tag block must not fail the whole scan */ }

        return null;
    }

    /// <summary>Removes <paramref name="key"/> from every target level that carries it.</summary>
    public static void Remove(TagLib.File? file, string key)
    {
        var tags = Anchor(file)?.Tags;
        if (tags == null) return;

        foreach (var tag in tags)
        {
            try { tag?.Remove(key); }
            catch { /* best-effort, same as the other strip paths */ }
        }
    }

    /// <summary>
    /// Every text SimpleTag in the file, from every target level, with nested tags flattened to
    /// "PARENT/CHILD" keys. Binary SimpleTags (cover art and friends) are skipped — the callers
    /// want strings to pattern-match, not blobs.
    /// </summary>
    public static IEnumerable<(string Key, string Value)> Enumerate(TagLib.File? file)
    {
        var tags = Anchor(file)?.Tags;
        if (tags == null) yield break;

        foreach (var tag in tags)
        {
            if (tag?.SimpleTags == null) continue;

            foreach (var pair in Flatten(tag.SimpleTags, prefix: null, depth: 0))
                yield return pair;
        }
    }

    private static IEnumerable<(string Key, string Value)> Flatten(
        Dictionary<string, List<SimpleTag>> simpleTags, string? prefix, int depth)
    {
        if (depth > MaxNestDepth) yield break;

        foreach (var entry in simpleTags)
        {
            if (string.IsNullOrEmpty(entry.Key) || entry.Value == null) continue;

            string key = prefix == null ? entry.Key : prefix + NestSeparator + entry.Key;

            foreach (var simpleTag in entry.Value)
            {
                if (simpleTag is null) continue;

                if (!simpleTag.TagBinary)
                {
                    string? value = Text(simpleTag);
                    if (!string.IsNullOrWhiteSpace(value)) yield return (key, value!);
                }

                if (simpleTag.SimpleTags == null) continue;

                foreach (var nested in Flatten(simpleTag.SimpleTags, key, depth + 1))
                    yield return nested;
            }
        }
    }

    /// <summary>SimpleTag decodes itself as UTF-8; a truncated or binary value must not throw.</summary>
    private static string? Text(SimpleTag simpleTag)
    {
        try
        {
            if (simpleTag.Value is null) return null;
            string text = simpleTag;   // SimpleTag has an implicit UTF-8 string conversion
            return text;
        }
        catch { return null; }
    }

    /// <summary>
    /// The TargetTypeValue TagLib will report for a target type — the decade it falls in, capped
    /// at 70. Matching on this is what makes SONG find the TRACK-level tag.
    /// </summary>
    private static ushort Bucket(TargetType level)
    {
        ushort raw = (ushort)level;
        return raw > 70 ? (ushort)70 : (ushort)(raw / 10 * 10);
    }
}
