using System.Buffers.Binary;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

/// <summary>
/// Names the codec profile stored in an MP4-family file's first audio sample entry: the AAC
/// object type (so xHE-AAC is reported as itself rather than passing for ordinary AAC), MPEG-H 3D
/// Audio, or IAMF. Read straight from the boxes, so it works without FFmpeg and before any decode.
/// </summary>
public static class AudioCodecProfile
{
    public const string XheAac = "xHE-AAC";
    public const string MpegH = "MPEG-H 3D Audio";
    public const string Iamf = "IAMF";

    internal static readonly IReadOnlySet<string> Mp4Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    { ".m4a", ".mp4", ".m4b", ".m4r", ".3gp", ".3g2" };

    /// <summary>Profiles shown next to the extension. Plain AAC-LC stays unlabelled: it is the ordinary case.</summary>
    public static bool IsNotable(string profile) => profile.Length > 0 && profile != "AAC-LC";

    /// <summary>Returns the profile label, or "" when the file is not MP4 or the entry is not one of these codecs.</summary>
    public static string Read(string path, CancellationToken token = default)
    {
        try
        {
            using var input = File.OpenRead(path);
            return Read(input, token);
        }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    internal static string Read(Stream input, CancellationToken token = default)
    {
        var entry = FindAudioSampleEntry(input, token);
        if (entry is not { } found) return "";
        return found.Type switch
        {
            "mhm1" or "mha1" or "mhm2" or "mha2" => MpegH,
            "iamf" => Iamf,
            "mp4a" => EsdsLabel(found.Config),
            _ => ""
        };
    }

    /// <summary>
    /// The reference loudspeaker layout an MPEG-H track declares in its mhaC box (a CICP channel
    /// configuration), e.g. "22.2". Null when the file is not MPEG-H or carries its config in-band.
    /// </summary>
    public static string? ReadMpegHLayout(string path, CancellationToken token = default)
    {
        try
        {
            using var input = File.OpenRead(path);
            if (FindAudioSampleEntry(input, token) is not { Type: "mhm1" or "mha1" or "mhm2" or "mha2", Config: { Length: >= 3 } config })
                return null;
            return CicpLayout(config[2]);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>ISO/IEC 23091-3 ChannelConfiguration values; only the unambiguous ones are named.</summary>
    internal static string CicpLayout(int value) => value switch
    {
        0 => "object/scene based",
        1 => "1.0", 2 => "2.0", 6 => "5.1", 12 => "7.1", 13 => "22.2", 16 => "5.1.4", 19 => "7.1.4",
        _ => $"CICP layout {value}"
    };

    private static readonly HashSet<string> AudioEntries = new(StringComparer.Ordinal)
    {
        "mp4a", "mhm1", "mha1", "mhm2", "mha2", "iamf", "Opus", "fLaC", "alac", "ac-3", "ec-3", "ac-4", "mlpa",
        "dtsc", "dtsh", "dtsl", "dtse", "dtsx", ".mp3", "lpcm", "ipcm", "fpcm", "sowt", "twos", "samr", "sawb"
    };

    internal readonly record struct SampleEntry(string Type, byte[]? Config);

    /// <summary>
    /// Bounded walk to the first audio entry inside any stsd. Same limits as the TrueHD probe:
    /// a hostile file cannot make it recurse deeply or visit more than a few thousand boxes.
    /// </summary>
    internal static SampleEntry? FindAudioSampleEntry(Stream input, CancellationToken token)
    {
        int remaining = 10000;
        byte[] header = new byte[8];

        SampleEntry? Walk(long end, int depth)
        {
            if (depth > 8) return null;
            while (input.Position <= end - 8 && --remaining >= 0)
            {
                token.ThrowIfCancellationRequested();
                long start = input.Position;
                if (!TryReadBoxHeader(input, header, end, out long size, out string type, out int headerBytes)) return null;
                long childEnd = start + size;
                if (type is "moov" or "trak" or "mdia" or "minf" or "stbl")
                {
                    if (Walk(childEnd, depth + 1) is { } found) return found;
                }
                else if (type == "stsd" && childEnd - input.Position >= 8)
                {
                    input.Position += 8; // version/flags + entry count
                    while (input.Position <= childEnd - 8 && --remaining >= 0)
                    {
                        long entryStart = input.Position;
                        if (!TryReadBoxHeader(input, header, childEnd, out long entrySize, out string entryType, out _)) return null;
                        if (AudioEntries.Contains(entryType))
                        {
                            string? configBox = entryType == "mp4a" ? "esds" : entryType.StartsWith("mh", StringComparison.Ordinal) ? "mhaC" : null;
                            return new SampleEntry(entryType, configBox == null ? null
                                : ReadConfigBox(input, configBox, entryStart, entryStart + entrySize, token));
                        }
                        input.Position = entryStart + entrySize;
                    }
                }
                input.Position = childEnd;
            }
            return null;
        }

        try { return Walk(input.Length, 0); }
        catch (EndOfStreamException) { return null; }
    }

    private static bool TryReadBoxHeader(Stream input, byte[] header, long end, out long size, out string type, out int headerBytes)
    {
        long start = input.Position;
        input.ReadExactly(header);
        size = BinaryPrimitives.ReadUInt32BigEndian(header);
        type = System.Text.Encoding.ASCII.GetString(header, 4, 4);
        headerBytes = 8;
        if (size == 1)
        {
            input.ReadExactly(header);
            ulong wide = BinaryPrimitives.ReadUInt64BigEndian(header);
            if (wide > long.MaxValue) return false;
            size = (long)wide;
            headerBytes = 16;
        }
        if (size == 0) size = end - start;
        return size >= headerBytes && size <= end - start;
    }

    /// <summary>
    /// Finds a configuration box (esds, mhaC) inside an audio sample entry, including the QuickTime
    /// v1/v2 layouts that nest it in 'wave'.
    /// </summary>
    private static byte[]? ReadConfigBox(Stream input, string boxType, long entryStart, long entryEnd, CancellationToken token)
    {
        const int AudioEntryFixed = 36; // box header 8 + reserved/data-ref 8 + version..samplerate 20
        if (entryEnd - entryStart < AudioEntryFixed) return null;
        input.Position = entryStart + 16;
        Span<byte> versionBytes = stackalloc byte[2];
        input.ReadExactly(versionBytes);
        int version = BinaryPrimitives.ReadUInt16BigEndian(versionBytes);
        long children = entryStart + AudioEntryFixed + version switch { 1 => 16, 2 => 36, _ => 0 };
        return FindChild(input, boxType, children, entryEnd, 0, token);

        static byte[]? FindChild(Stream input, string boxType, long from, long end, int depth, CancellationToken token)
        {
            byte[] header = new byte[8];
            input.Position = from;
            for (int guard = 0; guard < 64 && input.Position <= end - 8; guard++)
            {
                token.ThrowIfCancellationRequested();
                long start = input.Position;
                if (!TryReadBoxHeader(input, header, end, out long size, out string type, out int headerBytes)) return null;
                if (type == boxType)
                {
                    long payload = size - headerBytes;
                    if (payload is < 3 or > 4096) return null;
                    byte[] data = new byte[payload];
                    input.ReadExactly(data);
                    return data;
                }
                if (type == "wave" && depth == 0 && FindChild(input, boxType, start + headerBytes, start + size, depth + 1, token) is { } nested)
                    return nested;
                input.Position = start + size;
            }
            return null;
        }
    }

    /// <summary>Maps an esds payload (version/flags + ES_Descriptor) to an AAC profile label.</summary>
    internal static string EsdsLabel(byte[]? esds)
    {
        if (esds == null || !TryFindAudioSpecificConfig(esds, out byte objectTypeIndication, out var config)) return "";
        // MPEG-2 AAC object type indications carry no AudioSpecificConfig object type of their own.
        if (objectTypeIndication is 0x66 or 0x67 or 0x68) return objectTypeIndication == 0x67 ? "AAC-LC" : "AAC";
        if (objectTypeIndication != 0x40 || config.Length == 0) return "";
        return AacLabel(config);
    }

    internal static string AacLabel(ReadOnlySpan<byte> audioSpecificConfig)
    {
        var bits = new BitReader(audioSpecificConfig);
        if (!bits.TryReadObjectType(out int objectType)) return "";
        string? explicitLabel = objectType switch
        {
            1 => "AAC Main", 3 => "AAC SSR", 4 => "AAC LTP", 5 => "HE-AAC", 29 => "HE-AAC v2",
            23 => "AAC-LD", 39 => "AAC-ELD", 42 => XheAac, _ => null
        };
        if (objectType != 2) return explicitLabel ?? "";
        return ImplicitSbrLabel(ref bits) ?? "AAC-LC";
    }

    /// <summary>
    /// Backward-compatible SBR/PS signaling: an AAC-LC config followed by the 0x2B7 sync extension.
    /// Returns null when the config ends without it (or uses a program config element we skip).
    /// </summary>
    private static string? ImplicitSbrLabel(ref BitReader bits)
    {
        if (!bits.TryRead(4, out int frequencyIndex)) return null;
        if (frequencyIndex == 0xF && !bits.TryRead(24, out _)) return null;
        if (!bits.TryRead(4, out int channelConfiguration) || channelConfiguration == 0) return null;
        // GASpecificConfig: frameLengthFlag, dependsOnCoreCoder (+14-bit delay), extensionFlag.
        if (!bits.TryRead(1, out _) || !bits.TryRead(1, out int dependsOnCore)) return null;
        if (dependsOnCore == 1 && !bits.TryRead(14, out _)) return null;
        if (!bits.TryRead(1, out _)) return null;
        if (!bits.TryRead(11, out int sync) || sync != 0x2B7) return null;
        if (!bits.TryReadObjectType(out int extension) || extension != 5) return null;
        if (!bits.TryRead(1, out int sbrPresent) || sbrPresent == 0) return null;
        if (!bits.TryRead(4, out int extensionFrequency)) return "HE-AAC";
        if (extensionFrequency == 0xF && !bits.TryRead(24, out _)) return "HE-AAC";
        return bits.TryRead(11, out int psSync) && psSync == 0x548 && bits.TryRead(1, out int ps) && ps == 1 ? "HE-AAC v2" : "HE-AAC";
    }

    private static bool TryFindAudioSpecificConfig(byte[] esds, out byte objectTypeIndication, out ReadOnlySpan<byte> config)
    {
        objectTypeIndication = 0;
        config = default;
        int position = 4; // FullBox version + flags
        if (!TryReadDescriptor(esds, ref position, out int tag, out int length) || tag != 0x03) return false;
        int esEnd = Math.Min(esds.Length, position + length);
        if (position + 3 > esEnd) return false;
        byte flags = esds[position + 2];
        position += 3;
        if ((flags & 0x80) != 0) position += 2;
        if ((flags & 0x40) != 0) { if (position >= esEnd) return false; position += 1 + esds[position]; }
        if ((flags & 0x20) != 0) position += 2;
        if (position >= esEnd || !TryReadDescriptor(esds, ref position, out tag, out length) || tag != 0x04) return false;
        int decoderEnd = Math.Min(esEnd, position + length);
        if (position + 13 > decoderEnd) return false;
        objectTypeIndication = esds[position];
        position += 13;
        if (position < decoderEnd && TryReadDescriptor(esds, ref position, out tag, out length) && tag == 0x05)
            config = esds.AsSpan(position, Math.Max(0, Math.Min(length, decoderEnd - position)));
        return true;
    }

    private static bool TryReadDescriptor(byte[] data, ref int position, out int tag, out int length)
    {
        tag = length = 0;
        if (position >= data.Length) return false;
        tag = data[position++];
        for (int i = 0; i < 4; i++)
        {
            if (position >= data.Length) return false;
            byte b = data[position++];
            length = (length << 7) | (b & 0x7F);
            if ((b & 0x80) == 0) return true;
        }
        return true;
    }

    private ref struct BitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _bit;

        public bool TryRead(int count, out int value)
        {
            value = 0;
            if (_bit + count > _data.Length * 8) return false;
            for (int i = 0; i < count; i++, _bit++)
                value = (value << 1) | ((_data[_bit >> 3] >> (7 - (_bit & 7))) & 1);
            return true;
        }

        public bool TryReadObjectType(out int objectType)
        {
            if (!TryRead(5, out objectType)) return false;
            if (objectType != 31) return true;
            if (!TryRead(6, out int escaped)) return false;
            objectType = 32 + escaped;
            return true;
        }
    }

    /// <summary>
    /// Withholds the verdict for an xHE-AAC file that FFmpeg decoded with errors: its partial USAC
    /// decoder still exits successfully on MPEG Surround 212 streams, and the audio it produces is
    /// damaged, so cutoff, clipping and loudness results from it would be wrong.
    /// </summary>
    internal static void FinalizeInfo(AudioFileInfo info, string filePath)
    {
        string? warning = FfmpegDecoder.TakeDecodeWarning(filePath);
        if (warning == null || info.CodecProfile != XheAac || info.Status == AudioStatus.Corrupt) return;
        info.Status = AudioStatus.Unknown;
        info.ErrorMessage = "xHE-AAC was only partly decoded on this system; quality results are withheld.";
        info.QualityEvidence = new QualityEvidence
        {
            RuleId = "analysis.incomplete", Summary = info.ErrorMessage,
            Limitations = new[] { "FFmpeg's xHE-AAC decoder reported: " + warning },
            NextSteps = new[] { "Analyze this file on Windows 11 (22H2 or newer), whose built-in decoder supports every xHE-AAC feature." }
        };
    }

    /// <summary>
    /// Which decoders on this machine handle xHE-AAC. Measured with Fraunhofer IIS's published
    /// xHE-AAC playback streams: the Windows 11 decoder handled every one, including MPEG Surround
    /// 212 stereo and loudness metadata. FFmpeg 9.0.2's native decoder handled plain USAC but
    /// reported errors on MPEG Surround 212 streams and on one channel-ID stream.
    /// </summary>
    public static string XheAacSupportSummary(bool? ffmpegAvailable = null)
    {
        // Windows 11 22H2 (build 22621) added the system xHE-AAC decoder.
        bool windows = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);
        bool ffmpeg = ffmpegAvailable ?? FfmpegDecoder.IsAvailable;
        return (windows, ffmpeg) switch
        {
            (true, _) => "Full (Windows decoder)",
            (false, true) => "Partial (FFmpeg: MPEG Surround 212 streams may fail)",
            _ => "Not available"
        };
    }
}
