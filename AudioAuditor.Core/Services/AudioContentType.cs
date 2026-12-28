using System.Buffers.Binary;

namespace AudioQualityChecker.Services;

/// <summary>
/// Reads what a file really is from its first bytes, to catch one saved under the wrong extension
/// (an MP3 renamed to .flac). Anything unknown or ambiguous is left alone: a wrong accusation is
/// worse than a missed one.
/// </summary>
public static class AudioContentType
{
    /// <param name="Container">What the extension has to agree with.</param>
    /// <param name="Codec">The name the quality curves use, without a dot.</param>
    /// <param name="TagExtension">The extension that makes TagLib read this layout.</param>
    /// <param name="Lossless">Null when the container alone does not say.</param>
    private sealed record Format(string Container, string Codec, string TagExtension, bool? Lossless);

    private static readonly Dictionary<string, Format> Formats = new(StringComparer.Ordinal)
    {
        ["MP3"] = new("mpeg", "mp3", "mp3", false),
        ["MP2"] = new("mpeg", "mp2", "mp2", false),
        ["MP1"] = new("mpeg", "mp1", "mp3", false),
        ["AAC"] = new("adts", "aac", "aac", false),
        ["FLAC"] = new("flac", "flac", "flac", true),
        ["Ogg FLAC"] = new("ogg-flac", "flac", "ogg", true),
        ["Ogg Vorbis"] = new("ogg", "ogg", "ogg", false),
        ["Opus"] = new("ogg", "opus", "opus", false),
        ["Speex"] = new("ogg", "spx", "ogg", false),
        ["M4A"] = new("mp4", "aac", "m4a", false),
        ["ALAC"] = new("alac", "alac", "m4a", true),
        ["MP4"] = new("mp4", "", "m4a", null),
        ["WAV"] = new("wav", "wav", "wav", true),
        ["compressed WAV"] = new("wav-coded", "", "wav", null),
        ["AIFF"] = new("aiff", "aiff", "aiff", true),
        ["APE"] = new("ape", "ape", "ape", true),
        ["WavPack"] = new("wv", "wv", "wv", true),
        ["TTA"] = new("tta", "tta", "tta", true),
        ["Musepack"] = new("mpc", "mpc", "mpc", false),
        ["DSF"] = new("dsf", "dsf", "dsf", true),
        ["DFF"] = new("dff", "dff", "dff", true),
        ["WMA"] = new("asf", "", "wma", null),
        ["Matroska"] = new("mkv", "", "mka", null),
    };

    /// <summary>
    /// The layouts each extension legitimately holds. Extensions missing here are never judged.
    /// MP3 inside a WAV wrapper is normal under either name, and .aac/.m4a are used for each other.
    /// </summary>
    private static readonly Dictionary<string, string[]> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp3"] = ["mpeg", "wav-coded"], [".mp2"] = ["mpeg", "wav-coded"],
        [".flac"] = ["flac", "ogg-flac"], [".fla"] = ["flac", "ogg-flac"],
        [".wav"] = ["wav", "wav-coded"], [".bwf"] = ["wav", "wav-coded"], [".rf64"] = ["wav", "wav-coded"],
        [".ogg"] = ["ogg", "ogg-flac"], [".opus"] = ["ogg", "ogg-flac"], [".spx"] = ["ogg", "ogg-flac"],
        [".aac"] = ["adts", "mp4"],
        [".m4a"] = ["mp4", "alac", "adts"], [".m4b"] = ["mp4", "alac", "adts"], [".m4r"] = ["mp4", "alac", "adts"],
        [".mp4"] = ["mp4", "alac", "adts"], [".3gp"] = ["mp4", "alac", "adts"], [".3g2"] = ["mp4", "alac", "adts"],
        [".alac"] = ["alac"],
        [".aiff"] = ["aiff"], [".aif"] = ["aiff"], [".ape"] = ["ape"], [".wv"] = ["wv"], [".tta"] = ["tta"],
        [".mpc"] = ["mpc"], [".mp+"] = ["mpc"], [".dsf"] = ["dsf"], [".dff"] = ["dff"], [".wma"] = ["asf"],
        [".mka"] = ["mkv"], [".webm"] = ["mkv"],
    };

    /// <summary>The real format's name when it contradicts the extension, otherwise "".</summary>
    public static string Mismatch(string path)
    {
        if (!Allowed.TryGetValue(Path.GetExtension(path), out var allowed)) return "";
        string found = Detect(path) ?? "";
        // An MP4 whose codec is not one of ours is not evidence against an extension that names a codec.
        return found.Length == 0 || found == "MP4" && allowed[0] == "alac" || allowed.Contains(Formats[found].Container) ? "" : found;
    }

    /// <summary>The format's name, or null when it is not recognised.</summary>
    public static string? Detect(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
            return Detect(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    internal static bool? IsLossless(string name) => Formats.TryGetValue(name, out var format) ? format.Lossless : null;
    internal static string Codec(string name) => Formats.TryGetValue(name, out var format) ? format.Codec : "";
    internal static string TagLibType(string name) => "taglib/" + Formats[name].TagExtension;

    internal static string? Detect(Stream input)
    {
        long start = SkipId3(input);
        var head = Read(input, start, 64);
        if (head.Length < 12) return null;
        if (Is(head, 0, "fLaC")) return "FLAC";
        if ((Is(head, 0, "RIFF") || Is(head, 0, "RF64") || Is(head, 0, "BW64")) && Is(head, 8, "WAVE")) return WaveFormat(input, start);
        if (Is(head, 0, "OggS")) return OggCodec(head);
        if (Is(head, 4, "ftyp"))
        {
            input.Position = 0;
            return AudioCodecProfile.FindAudioSampleEntry(input, default)?.Type switch { "alac" => "ALAC", "mp4a" => "M4A", _ => "MP4" };
        }
        if (Is(head, 0, "FORM") && (Is(head, 8, "AIFF") || Is(head, 8, "AIFC"))) return "AIFF";
        if (Is(head, 0, "MAC ")) return "APE";
        if (Is(head, 0, "wvpk")) return "WavPack";
        if (Is(head, 0, "TTA1") || Is(head, 0, "TTA2")) return "TTA";
        if (Is(head, 0, "MPCK") || Is(head, 0, "MP+")) return "Musepack";
        if (Is(head, 0, "DSD ")) return "DSF";
        if (Is(head, 0, "FRM8")) return "DFF";
        if (BinaryPrimitives.ReadUInt32BigEndian(head) == 0x3026B275) return "WMA";
        if (BinaryPrimitives.ReadUInt32BigEndian(head) == 0x1A45DFA3) return "Matroska";
        return FrameFormat(input, start);
    }

    private static bool Is(byte[] data, int offset, string text)
    {
        if (data.Length < offset + text.Length) return false;
        for (int i = 0; i < text.Length; i++) if (data[offset + i] != text[i]) return false;
        return true;
    }

    private static byte[] Read(Stream input, long position, int count)
    {
        if (position < 0 || position >= input.Length) return [];
        input.Position = position;
        var data = new byte[(int)Math.Min(count, input.Length - position)];
        return data[..input.ReadAtLeast(data, data.Length, throwOnEndOfStream: false)];
    }

    internal static long SkipId3(Stream input)
    {
        long position = 0;
        for (int tags = 0; tags < 4; tags++)
        {
            var header = Read(input, position, 10);
            if (header.Length < 10 || !Is(header, 0, "ID3") || (header[6] | header[7] | header[8] | header[9]) >= 0x80) break;
            position += 10 + (header[6] << 21 | header[7] << 14 | header[8] << 7 | header[9]) + ((header[5] & 0x10) != 0 ? 10 : 0);
        }
        return position;
    }

    private static string WaveFormat(Stream input, long start)
    {
        long position = start + 12;
        for (int chunks = 0; chunks < 64; chunks++)
        {
            var header = Read(input, position, 10);
            if (header.Length < 10) break;
            // Anything but PCM, float or an extensible header is a coded stream in a WAV wrapper.
            if (Is(header, 0, "fmt ")) return BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(8)) is 1 or 3 or 0xFFFE ? "WAV" : "compressed WAV";
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
            position += 8L + size + (size & 1);
        }
        return "compressed WAV";
    }

    private static string? OggCodec(byte[] page)
    {
        int packet = 27 + (page.Length > 26 ? page[26] : 0);
        return Is(page, packet, "OpusHead") ? "Opus" : Is(page, packet, "\x01vorbis") ? "Ogg Vorbis"
            : Is(page, packet, "\x7F" + "FLAC") ? "Ogg FLAC" : Is(page, packet, "Speex") ? "Speex" : null;
    }

    // Frame headers have no magic number, so three in a row have to agree. Encoders and taggers
    // sometimes leave zero padding before the first one.
    private static string? FrameFormat(Stream input, long start)
    {
        long position = FirstFrame(input, start);
        return position < 0 ? null : ReadFrame(Read(input, position, 7)).Name;
    }

    /// <summary>Where the first MPEG or AAC frame starts, or -1 when the file is not a bare frame stream.</summary>
    internal static long FirstFrame(Stream input) => FirstFrame(input, SkipId3(input));

    private static long FirstFrame(Stream input, long start)
    {
        var data = Read(input, start, 64 * 1024);
        int first = Array.FindIndex(data, value => value != 0);
        if (first < 0) return -1;
        long position = start + first;
        Frame shared = default;
        for (int count = 0; count < 3; count++)
        {
            var frame = ReadFrame(Read(input, position, 7));
            if (frame.Name == null || count > 0 && !frame.SameStream(shared)) return -1;
            shared = frame;
            position += frame.Length;
        }
        return start + first;
    }

    internal readonly record struct Frame(string? Name, int Length, int Samples, int Rate, int Kbps, int Identity)
    {
        // Version, layer and sample rate never change inside one stream.
        internal bool SameStream(Frame other) => Name != null && Name == other.Name && Identity == other.Identity;
    }

    internal static Frame ReadFrame(ReadOnlySpan<byte> header)
    {
        if (header.Length < 7 || header[0] != 0xFF || (header[1] & 0xE0) != 0xE0) return default;
        return (header[1] & 0xF6) == 0xF0 ? AdtsFrame(header) : MpegFrame(header);
    }

    private static readonly int[] AdtsRates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

    private static Frame AdtsFrame(ReadOnlySpan<byte> h)
    {
        int length = (h[3] & 3) << 11 | h[4] << 3 | h[5] >> 5, rate = h[2] >> 2 & 15;
        return rate > 12 || length < 7 ? default : new("AAC", length, 1024 * ((h[6] & 3) + 1), AdtsRates[rate], 0, h[1] << 8 | h[2] & 0xFC);
    }

    private static readonly int[][] Kbps =
    [
        [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448], // MPEG-1 layer I
        [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384],     // MPEG-1 layer II
        [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320],      // MPEG-1 layer III
        [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256],     // MPEG-2 layer I
        [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160],          // MPEG-2 layers II and III
    ];

    private static Frame MpegFrame(ReadOnlySpan<byte> h)
    {
        int version = h[1] >> 3 & 3, layer = 4 - (h[1] >> 1 & 3), bitrate = h[2] >> 4, rate = h[2] >> 2 & 3;
        if (version == 1 || layer == 4 || bitrate is 0 or 15 || rate == 3) return default;
        bool one = version == 3;
        int hz = (rate switch { 0 => 44100, 1 => 48000, _ => 32000 }) / (one ? 1 : version == 2 ? 2 : 4);
        int kbps = Kbps[one ? layer - 1 : layer == 1 ? 3 : 4][bitrate], padding = h[2] >> 1 & 1;
        int samples = layer == 1 ? 384 : layer == 3 && !one ? 576 : 1152;
        int length = layer == 1 ? (12 * kbps * 1000 / hz + padding) * 4 : samples / 8 * kbps * 1000 / hz + padding;
        return new("MP" + layer, length, samples, hz, kbps, h[1] << 8 | h[2] & 0x0C);
    }
}
