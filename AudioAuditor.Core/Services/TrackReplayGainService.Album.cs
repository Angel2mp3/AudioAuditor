using System.Globalization;
using System.Text.RegularExpressions;

namespace AudioQualityChecker.Services;

public static partial class TrackReplayGainService
{
    // RFC 7845 defines Opus gains against -23 LUFS in 1/256 dB, on top of the header's output gain, which
    // the decoder has already applied. It also asks for no REPLAYGAIN_* fields beside them.
    private const double OpusReferenceOffset = 5;
    private const string OpusTrack = "R128_TRACK_GAIN", OpusAlbum = "R128_ALBUM_GAIN";

    internal static bool IsOpus(TagLib.File file) => file.Properties?.Codecs.Any(c => c is TagLib.Ogg.Codecs.Opus) == true;

    private static void WriteOpus(TagLib.Ogg.XiphComment tag, TrackReplayGainMeasurement track, AlbumReplayGainMeasurement? album)
    {
        static string Fixed(double gain) => ((int)Math.Clamp(Math.Round((gain - OpusReferenceOffset) * 256), short.MinValue, short.MaxValue)).ToString(CultureInfo.InvariantCulture);
        // An album gain another program stored in the old form is carried over rather than lost.
        double older = album == null && Fraction(tag.GetFirstField(OpusAlbum)) == null ? tag.ReplayGainAlbumGain : double.NaN;
        foreach (string key in new[] { "REPLAYGAIN_TRACK_GAIN", "REPLAYGAIN_TRACK_PEAK", "REPLAYGAIN_ALBUM_GAIN", "REPLAYGAIN_ALBUM_PEAK" }) tag.RemoveField(key);
        tag.SetField(OpusTrack, Fixed(track.Gain));
        if (album != null) tag.SetField(OpusAlbum, Fixed(album.Gain));
        else if (double.IsFinite(older)) tag.SetField(OpusAlbum, Fixed(older));
    }

    private static double? Fraction(string? value) =>
        int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number) ? number / 256.0 + OpusReferenceOffset : null;

    /// <summary>The stored gains against -18 LUFS, whichever way the format spells them.</summary>
    internal static (double? TrackGain, double? TrackPeak, double? AlbumGain, double? AlbumPeak) Read(TagLib.File file)
    {
        static double? Finite(double value) => double.IsFinite(value) ? value : null;
        if (IsOpus(file) && file.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment xiph)
            return (Fraction(xiph.GetFirstField(OpusTrack)) ?? Finite(xiph.ReplayGainTrackGain), Finite(xiph.ReplayGainTrackPeak),
                Fraction(xiph.GetFirstField(OpusAlbum)) ?? Finite(xiph.ReplayGainAlbumGain), Finite(xiph.ReplayGainAlbumPeak));
        if (MatroskaTagFields.Anchor(file) != null)
        {
            double? Number(string key) => double.TryParse((MatroskaTagFields.Get(file, key) ?? "").Replace("dB", "", StringComparison.OrdinalIgnoreCase).Trim(),
                NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? Finite(value) : null;
            return (Number("REPLAYGAIN_TRACK_GAIN"), Number("REPLAYGAIN_TRACK_PEAK"), Number("REPLAYGAIN_ALBUM_GAIN"), Number("REPLAYGAIN_ALBUM_PEAK"));
        }
        return (Finite(file.Tag.ReplayGainTrackGain), Finite(file.Tag.ReplayGainTrackPeak), Finite(file.Tag.ReplayGainAlbumGain), Finite(file.Tag.ReplayGainAlbumPeak));
    }

    private static readonly Regex DiscFolder = new(@"^(?:cd|dis[ck])[\s._-]*\d{1,2}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Album gain for every file, or the reason it has none. Files belong together when they share the
    /// album, the album artist and the folder; "CD 1" and "CD 2" next to each other count as one folder.
    /// </summary>
    public static IReadOnlyDictionary<string, (AlbumReplayGainMeasurement? Album, string? Reason)> MeasureAlbums(
        IReadOnlyDictionary<string, (TrackReplayGainMeasurement? Measurement, Exception? Error)> tracks)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var result = new Dictionary<string, (AlbumReplayGainMeasurement?, string?)>(comparer);
        var files = tracks.Keys.Select(path =>
        {
            string folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? "", album = "", artist = "";
            bool unreadable = false;
            if (DiscFolder.IsMatch(Path.GetFileName(folder)) && Path.GetDirectoryName(folder) is { } parent) folder = parent;
            try
            {
                using var file = TagLib.File.Create(path);
                var tag = TagFields.Of(file);
                album = tag.Album?.Trim() ?? ""; artist = TagFields.AlbumArtist(tag).Trim();
            }
            // The tag library fails in many ways on damaged data.
            catch (Exception ex) when (ex is not OutOfMemoryException) { unreadable = tracks[path].Measurement == null; }
            return (Path: path, Folder: OperatingSystem.IsWindows() ? folder.ToUpperInvariant() : folder, Album: album, Artist: artist, Unreadable: unreadable);
        }).ToArray();

        foreach (var file in files.Where(f => f.Album.Length == 0))
            result[file.Path] = (null, file.Unreadable ? $"{Path.GetFileName(file.Path)} could not be read" : "no album tag");
        foreach (var folder in files.Where(f => f.Album.Length > 0).GroupBy(f => (f.Folder, f.Album.ToUpperInvariant())))
        {
            // A track without an album artist joins the album's only one.
            // Such a file may belong to any album in its folder.
            string? unknown = files.FirstOrDefault(f => f.Unreadable && f.Folder == folder.Key.Folder).Path;
            var artists = folder.Select(f => f.Artist).Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var album in folder.GroupBy(f => artists.Length == 1 ? artists[0] : f.Artist, StringComparer.OrdinalIgnoreCase))
            {
                AlbumReplayGainMeasurement? gain = null;
                string? reason = null;
                // Silence adds nothing to an album's loudness, so a silent track does not stand in the way.
                var broken = album.Where(f => tracks[f.Path] is { Measurement: null } t && t.Error?.Message != AudioAnalyzer.NoMeasurableLoudness)
                    .Select(f => Path.GetFileName(f.Path)).ToArray();
                var measured = album.Select(f => tracks[f.Path].Measurement).OfType<TrackReplayGainMeasurement>().ToArray();
                if (unknown != null) reason = $"{Path.GetFileName(unknown)} could not be read";
                else if (broken.Length > 0) reason = $"{broken[0]} could not be measured";
                else if (measured.Length > 0) gain = AudioAnalyzer.MeasureAlbumReplayGain(measured);
                foreach (var file in album) result[file.Path] = (gain, reason);
            }
        }
        return result;
    }
}
