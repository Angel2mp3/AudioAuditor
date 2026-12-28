using System;
using System.Linq;

namespace AudioQualityChecker.Services;

/// <summary>The one way to read and write the common tag fields of any file.</summary>
public static class TagFields
{
    // The tag library picks its reader by extension and does not know these names for formats it reads.
#pragma warning disable CA2255 // Every caller of TagLib.File.Create needs this, not only the ones in this class.
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void AddExtensions() => TagLib.File.AddFileTypeResolver((file, type, style) => type switch
    {
        "taglib/m4r" or "taglib/3gp" or "taglib/3g2" or "taglib/alac" => new TagLib.Mpeg4.File(file, style),
        "taglib/bwf" => new TagLib.Riff.File(file, style),
        "taglib/fla" => new TagLib.Flac.File(file, style),
        _ => null!
    });
#pragma warning restore CA2255

    /// <summary>
    /// The file's tags. Every format gets TagLib's own tag, except Matroska: there TagLib maps the
    /// track title and the album name, and the artist and the album artist, to the same stored value.
    /// </summary>
    public static TagLib.Tag Of(TagLib.File file) =>
        MatroskaTagFields.Anchor(file) is { Tags: not null } anchor ? new MatroskaFileTag(anchor) : file.Tag;

    public static string Artist(TagLib.Tag tag) => Text(tag, t => t.Performers);
    public static string AlbumArtist(TagLib.Tag tag) => Text(tag, t => t.AlbumArtists);
    public static string Genre(TagLib.Tag tag) => Text(tag, t => t.Genres);
    public static string Composer(TagLib.Tag tag) => Text(tag, t => t.Composers);

    /// <summary>The artist, or the album artist when the file names no artist.</summary>
    public static string ArtistOrAlbumArtist(TagLib.Tag tag) => Artist(tag) is { Length: > 0 } artist ? artist : AlbumArtist(tag);

    /// <summary>
    /// What to store for an edited text field. Text that still reads as the stored values keeps them,
    /// so opening and saving a file never merges or splits its names.
    /// </summary>
    internal static string[] Edited(TagLib.Tag tag, Func<TagLib.Tag, string[]> read, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        return text.Trim() == Text(tag, read) ? read(tag) : new[] { text.Trim() };
    }

    /// <summary>As <see cref="Edited"/>, but new text separated by ";" is stored as several values.</summary>
    internal static string[] EditedList(TagLib.Tag tag, Func<TagLib.Tag, string[]> read, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        return text.Trim() == Text(tag, read) ? read(tag)
            : text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    // ID3v2.3 separates names with "/", so TagLib also splits a single name that contains one.
    // Joining with the same character gives back exactly what the file says.
    private static string Text(TagLib.Tag tag, Func<TagLib.Tag, string[]> read)
    {
        string[] values = read(tag) ?? Array.Empty<string>();
        if (values.Length == 0) return "";
        bool slashes = Source(tag, read) is TagLib.Id3v2.Tag { Version: < 4 };
        return (slashes ? string.Join("/", values)
            : string.Join("; ", values.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()))).Trim();
    }

    private static TagLib.Tag? Source(TagLib.Tag tag, Func<TagLib.Tag, string[]> read) => tag is TagLib.CombinedTag combined
        ? combined.Tags.Where(part => part != null && read(part) is { Length: > 0 }).Select(part => Source(part, read)).FirstOrDefault()
        : tag;
}
