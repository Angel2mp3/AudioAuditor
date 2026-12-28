using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TagLib;
using Level = TagLib.Matroska.Tag;
using TargetType = TagLib.Matroska.TargetType;

namespace AudioQualityChecker.Services;

/// <summary>
/// The tags of one Matroska or WebM file, in either of the two layouts found in real files.
///
/// Flat: one tag without a target level that holds everything under plain names (ARTIST, ALBUM,
/// ALBUM_ARTIST), with the title in the segment header. FFmpeg writes this, and FFmpeg-based players
/// read nothing else, so a flat file stays flat.
/// Levelled: TITLE and ARTIST mean the album at level 50 and the track at level 30.
/// </summary>
internal sealed class MatroskaFileTag : Tag
{
    private static readonly string[] AlbumArtistKeys = { "ALBUM_ARTIST", "ALBUMARTIST", "ALBUM ARTIST" };
    private static readonly string[] DateKeys = { "DATE_RECORDED", "DATE", "DATE_RELEASED", "YEAR" };
    private static readonly string[] DiscKeys = { "DISC", "DISCNUMBER" };

    private readonly Level _anchor;
    public MatroskaFileTag(Level anchor) => _anchor = anchor;

    private TagLib.Matroska.Tags Tags => _anchor.Tags;

    // Tags that name a track, chapter or attachment describe that part, not the album.
    private IEnumerable<Level> At(ushort level) => Tags.Where(tag => tag != null && tag.TargetTypeValue == level && tag.Elements == null);
    private Level? Untyped => At(50).FirstOrDefault(tag => tag.TargetType == TargetType.DEFAULT);
    private Level? TypedAlbum => At(50).FirstOrDefault(tag => tag.TargetType != TargetType.DEFAULT);
    private Level? Track30 => At(30).FirstOrDefault() ?? Tags.FirstOrDefault(tag => tag != null && tag.TargetTypeValue == 30
        && tag.Elements.All(part => part.UIDType == TagLib.Matroska.MatroskaID.TagTrackUID));
    private Level Ensure(TargetType type) => type switch
    {
        TargetType.TRACK => Track30 ?? new Level(Tags, type),
        TargetType.ALBUM => TypedAlbum ?? Untyped ?? new Level(Tags, type),
        TargetType.PART => At(40).FirstOrDefault() ?? new Level(Tags, type),
        _ => Untyped ?? new Level(Tags)
    };

    private static string[] Values(Level? tag, string key)
    {
        if (tag == null || !tag.SimpleTags.ContainsKey(key)) return Array.Empty<string>();
        return tag.Get(key, null, false)?.Where(value => !string.IsNullOrWhiteSpace(value)).ToArray() ?? Array.Empty<string>();
    }
    private static string? Value(Level? tag, string key) => Values(tag, key).FirstOrDefault();
    private static void Put(Level tag, string key, params string[] values)
    {
        if (values.Length == 0) tag.Remove(key);
        else tag.Set(key, null, values);
    }

    private IEnumerable<Level> Levels => new[] { Track30, TypedAlbum, Untyped }.OfType<Level>();
    private IEnumerable<Level> Album50 => new[] { TypedAlbum, Untyped }.OfType<Level>();
    private string[] AlbumLevel(string key) => Album50.Select(tag => Values(tag, key)).FirstOrDefault(found => found.Length > 0) ?? Array.Empty<string>();
    private string? AlbumLevelTitle => AlbumLevel("TITLE").FirstOrDefault();
    private string? AlbumKey => AlbumLevel("ALBUM").FirstOrDefault() ?? Value(Track30, "ALBUM");
    private string? Header => string.IsNullOrWhiteSpace(Tags.Title) ? null : Tags.Title;

    private bool Levelled =>
        new[] { "TITLE", "ARTIST", "PERFORMER", "PART_NUMBER" }.Any(key => Value(Track30, key) != null)
        || (Value(TypedAlbum, "TITLE") ?? Value(TypedAlbum, "ARTIST")) != null && AlbumKey == null && NamedAlbumArtists.Length == 0;

    private string[] NamedAlbumArtists => First(AlbumArtistKeys.Select(AlbumLevel).ToArray());

    // TagLib-based editors keep the artist of a flat file in PERFORMER and the album artist in ARTIST.
    private bool ArtistInPerformer => AlbumKey == null && NamedAlbumArtists.Length == 0 && AlbumLevel("PERFORMER").Length > 0;

    /// <summary>
    /// Clearing the last track value of a file whose album tag names no level would turn that album
    /// tag into a flat one, and the album into the title.
    /// </summary>
    private void SetTrackFact(string key, string[] values)
    {
        Put(Ensure(TargetType.TRACK), key, values);
        if (!Levelled && Untyped is { } album) album.TargetType = TargetType.ALBUM;
    }

    // In a flat tag TITLE is the track's name when ALBUM is stored beside it, or when it repeats the
    // segment title. Otherwise it is an album name: other editors put it there and leave the track's
    // name in the segment header.
    private bool FlatTitleIsAlbum => AlbumLevelTitle is { } title && AlbumKey == null && title != Header;

    public override string? Title
    {
        get => Levelled ? Value(Track30, "TITLE") ?? (Header is { } header && header != AlbumLevelTitle ? header : null)
            : FlatTitleIsAlbum ? Header : Header ?? AlbumLevelTitle;
        set
        {
            string? old = Title;
            value = Clean(value);
            if (Unchanged(value == old)) return;
            if (Levelled)
            {
                if (Header == null || Header == old) Tags.Title = value;
                SetTrackFact("TITLE", One(value));
                return;
            }
            Settle();
            Tags.Title = value;
        }
    }

    public override string? Album
    {
        get => Levelled ? AlbumLevelTitle ?? AlbumKey : FlatTitleIsAlbum ? AlbumLevelTitle : AlbumKey;
        set
        {
            value = Clean(value);
            if (Unchanged(value == Album)) return;
            if (!Levelled)
            {
                Settle();
                Put(Ensure(TargetType.DEFAULT), "ALBUM", One(value));
                return;
            }
            SetAlbumFact("TITLE", new[] { "ALBUM" }, One(value));
        }
    }

    /// <summary>A save that repeats a value writes nothing, except that a flat file is brought into order.</summary>
    private bool Unchanged(bool same)
    {
        if (same && !Levelled) Settle();
        return same;
    }

    /// <summary>Moves a flat file's values to the plain names, where they cannot be mixed up.</summary>
    private void Settle()
    {
        if (AlbumLevelTitle != null)
        {
            string? title = Title, album = Album;
            foreach (var tag in Album50.ToList()) tag.Remove("TITLE");
            Tags.Title = title;
            if (album != null) Put(Ensure(TargetType.DEFAULT), "ALBUM", album);
        }
        if (ArtistInPerformer)
        {
            string[] artist = Performers, albumArtist = AlbumArtists;
            foreach (var tag in Album50.ToList()) { tag.Remove("PERFORMER"); tag.Remove("ARTIST"); }
            Put(Ensure(TargetType.DEFAULT), "ARTIST", artist);
            Put(Ensure(TargetType.DEFAULT), AlbumArtistKeys[0], albumArtist);
        }
    }

    public override string[] Performers
    {
        get => Levelled ? First(Values(Track30, "ARTIST"), Values(Track30, "PERFORMER"), AlbumLevel("PERFORMER"))
            : ArtistInPerformer ? AlbumLevel("PERFORMER") : AlbumLevel("ARTIST");
        set
        {
            string[] values = Clean(value), old = Performers;
            if (Unchanged(values.SequenceEqual(old))) return;
            if (Levelled)
            {
                // PERFORMER is only the artist while no ARTIST is stored; otherwise it credits a musician.
                if (Values(Track30, "ARTIST").Length == 0)
                    foreach (var tag in Levels.Where(tag => values.Length == 0 || Values(tag, "PERFORMER").SequenceEqual(old)).ToList()) tag.Remove("PERFORMER");
                SetTrackFact("ARTIST", values);
                return;
            }
            Settle();
            foreach (var tag in Album50.ToList()) tag.Remove("ARTIST");
            Put(Ensure(TargetType.DEFAULT), "ARTIST", values);
        }
    }

    public override string[] AlbumArtists
    {
        get => Levelled ? First(AlbumLevel("ARTIST"), NamedAlbumArtists) : ArtistInPerformer ? AlbumLevel("ARTIST") : NamedAlbumArtists;
        set
        {
            string[] values = Clean(value);
            if (Unchanged(values.SequenceEqual(AlbumArtists))) return;
            if (Levelled) { SetAlbumFact("ARTIST", AlbumArtistKeys, values); return; }
            Settle();
            string key = AlbumArtistKeys.FirstOrDefault(name => AlbumLevel(name).Length > 0) ?? AlbumArtistKeys[0];
            foreach (string name in AlbumArtistKeys) RemoveEverywhere(name);
            Put(Ensure(TargetType.DEFAULT), key, values);
        }
    }

    /// <summary>Stores an album value at its level, and updates copies under plain names that players may show.</summary>
    private void SetAlbumFact(string key, string[] copies, string[] values)
    {
        foreach (var tag in Album50.ToList())
        {
            if (values.Length == 0 || Values(tag, key).Length > 0) Put(tag, key, values);
            foreach (string copy in copies)
                if (Values(tag, copy).Length > 0) Put(tag, copy, values);
        }
        if (values.Length > 0) Put(Ensure(TargetType.ALBUM), key, values);
        foreach (string copy in copies)
            if (Track30 is { } track && Values(track, copy).Length > 0) Put(track, copy, values);
    }

    public override uint Track
    {
        get => Number(TrackText);
        set
        {
            string? text = TrackText;
            string total = text != null && text.IndexOf('/') is > 0 and var slash ? text[slash..] : "";
            string[] values = value == 0 ? Array.Empty<string>() : One(Text(value) + total);
            if (Levelled) SetTrackFact("PART_NUMBER", values);
            else Put(Ensure(TargetType.DEFAULT), "PART_NUMBER", values);
        }
    }
    private string? TrackText => Levelled ? Value(Track30, "PART_NUMBER") : AlbumLevel("PART_NUMBER").FirstOrDefault();

    public override uint TrackCount
    {
        get => TrackText?.Split('/') is { Length: > 1 } parts ? Number(parts[1]) : Number(AlbumLevel("TOTAL_PARTS").FirstOrDefault());
        set
        {
            if (TrackText is { } text && text.Contains('/'))
                Put(Ensure(Levelled ? TargetType.TRACK : TargetType.DEFAULT), "PART_NUMBER", text.Split('/')[0] + (value == 0 ? "" : "/" + Text(value)));
            else Put(Ensure(Levelled ? TargetType.ALBUM : TargetType.DEFAULT), "TOTAL_PARTS", value == 0 ? Array.Empty<string>() : One(Text(value)));
        }
    }

    private string? DiscText => DiscKeys.Select(key => Inherited(key).FirstOrDefault()).FirstOrDefault(text => text != null)
        ?? Value(At(40).FirstOrDefault(), "PART_NUMBER");
    public override uint Disc
    {
        get => Number(DiscText);
        set
        {
            string? text = DiscText;
            string total = text != null && text.IndexOf('/') is > 0 and var slash ? text[slash..] : "";
            string[] values = value == 0 ? Array.Empty<string>() : One(Text(value) + total);
            bool part = Value(At(40).FirstOrDefault(), "PART_NUMBER") != null;
            string? key = DiscKeys.FirstOrDefault(name => Inherited(name).Length > 0);
            foreach (string name in DiscKeys) RemoveEverywhere(name);
            if (part || key == null && Levelled) Put(Ensure(TargetType.PART), "PART_NUMBER", values);
            if (key != null || !Levelled) Put(Ensure(Levelled ? TargetType.ALBUM : TargetType.DEFAULT), key ?? DiscKeys[0], values);
        }
    }
    public override uint DiscCount
    {
        get => DiscText?.Split('/') is { Length: > 1 } parts ? Number(parts[1]) : Number(Single("DISCTOTAL") ?? Single("TOTALDISCS"));
        set
        {
            string? key = DiscKeys.FirstOrDefault(name => Inherited(name).Length > 0);
            if (key != null && Single(key)!.Contains('/')) SetSingle(key, Single(key)!.Split('/')[0] + (value == 0 ? "" : "/" + Text(value)));
            else SetSingle(Single("TOTALDISCS") != null ? "TOTALDISCS" : "DISCTOTAL", value == 0 ? null : Text(value));
        }
    }

    private uint YearOf(string key) => Number(Inherited(key).FirstOrDefault()?.Split('-')[0]);
    public override uint Year
    {
        get => DateKeys.Select(YearOf).FirstOrDefault(year => year > 0);
        set
        {
            uint old = Year;
            if (value == old) return; // keeps the day and month
            string[] values = value == 0 ? Array.Empty<string>() : One(Text(value));
            // Another year beside it is another date, such as the original recording.
            var stored = DateKeys.Where(key => Inherited(key).Length > 0 && (value == 0 || YearOf(key) == old)).ToList();
            if (stored.Count == 0) stored.Add(Levelled ? "DATE_RELEASED" : "DATE");
            foreach (string key in stored) SetInherited(key, values);
        }
    }

    public override string[] Genres
    {
        get => Inherited("GENRE").SelectMany(value => value.Split(';')).Select(value => value.Trim()).Where(value => value.Length > 0).ToArray();
        set
        {
            string[] values = Clean(value);
            if (!values.SequenceEqual(Genres)) SetInherited("GENRE", values.Length > 0 ? One(string.Join("; ", values)) : values);
        }
    }
    public override string[] Composers { get => Inherited("COMPOSER"); set => SetInherited("COMPOSER", Clean(value)); }
    public override string? Comment { get => Single("COMMENT"); set => SetSingle("COMMENT", value); }
    public override string? Lyrics { get => Single("LYRICS"); set => SetSingle("LYRICS", value); }
    public override string? Conductor { get => Single("CONDUCTOR"); set => SetSingle("CONDUCTOR", value); }
    public override string? Copyright { get => Single("COPYRIGHT"); set => SetSingle("COPYRIGHT", value); }
    public override string? Grouping { get => Single("GROUPING"); set => SetSingle("GROUPING", value); }
    public override string? Subtitle { get => Single("SUBTITLE"); set => SetSingle("SUBTITLE", value); }
    public override string? Description { get => Single("SUMMARY") ?? Single("DESCRIPTION"); set => SetSingle("SUMMARY", value); }
    public override string? ISRC { get => Single("ISRC"); set => SetSingle("ISRC", value); }
    public override string? Publisher { get => Single("PUBLISHER"); set => SetSingle("PUBLISHER", value); }
    public override uint BeatsPerMinute { get => Number(Single("BPM")); set => SetSingle("BPM", value == 0 ? null : Text(value)); }
    public override IPicture[] Pictures { get => _anchor.Pictures; set => _anchor.Pictures = value; }

    public override TagTypes TagTypes => _anchor.TagTypes;
    public override bool IsEmpty => Header == null && Tags.All(tag => tag.IsEmpty);
    public override void Clear() => Tags.Clear();

    /// <summary>The track's value, or the album's when the track has none of its own.</summary>
    private string[] Inherited(string key) => First(Values(Track30, key), AlbumLevel(key));
    private void SetInherited(string key, string[] values)
    {
        string[] old = Inherited(key);
        if (values.SequenceEqual(old)) return;
        // A different value at another level describes something else. Clearing removes them all, or the
        // album's value would take the place of the one just removed.
        var stored = Levels.Where(tag => Values(tag, key) is { Length: > 0 } found && (values.Length == 0 || found.SequenceEqual(old))).ToList();
        if (stored.Count == 0 && values.Length > 0) stored.Add(Ensure(Levelled ? TargetType.TRACK : TargetType.DEFAULT));
        foreach (var tag in stored) Put(tag, key, values);
    }
    private string? Single(string key) => Inherited(key).FirstOrDefault();
    private void SetSingle(string key, string? value)
    {
        if (Clean(value) != Single(key)) SetInherited(key, One(Clean(value)));
    }
    private void RemoveEverywhere(string key)
    {
        foreach (var tag in Levels.ToList()) tag.Remove(key);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    private static string[] Clean(string[]? values) => values?.Where(value => !string.IsNullOrWhiteSpace(value)).ToArray() ?? Array.Empty<string>();
    private static string[] One(string? value) => value == null ? Array.Empty<string>() : new[] { value };
    private static string[] First(params string[][] options) => options.FirstOrDefault(found => found.Length > 0) ?? Array.Empty<string>();
    private static string Text(uint value) => value.ToString(CultureInfo.InvariantCulture);
    private static uint Number(string? text) =>
        text != null && uint.TryParse(string.Concat(text.Trim().TakeWhile(char.IsAsciiDigit)), NumberStyles.None, CultureInfo.InvariantCulture, out uint value) ? value : 0;
}
