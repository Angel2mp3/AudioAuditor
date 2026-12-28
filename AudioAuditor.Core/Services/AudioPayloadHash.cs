using System.Buffers.Binary;
using System.Security.Cryptography;

namespace AudioQualityChecker.Services;

/// <param name="Kind">How the audio was found. Hashes of different kinds never compare as equal.</param>
/// <param name="DecodedMd5">FLAC only: the encoder's checksum of the decoded samples, with the format it belongs to.</param>
public sealed record AudioPayload(string Kind, string Sha256, string? DecodedMd5, long Bytes);

/// <summary>
/// Hashes the stored audio of a file and leaves out tags, artwork and the headers that tag editors
/// rewrite. Nothing is decoded, so the result depends only on the file and never on which decoder
/// is installed. Where a file's structure is broken, the rest of it is hashed as it stands: the
/// result then differs from the one taken while the file was intact, which is what matters.
/// </summary>
public sealed class AudioPayloadHash
{
    /// <summary>Streams without a container: any tags sit before the first or after the last audio byte.</summary>
    private static readonly HashSet<string> PlainStreams = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".mp2", ".aac", ".ape", ".wv", ".mpc", ".mp+", ".tta", ".tak", ".ofr", ".ofs", ".ac3", ".eac3", ".ec3", ".ac4",
        ".dts", ".dtshd", ".thd", ".truehd", ".mlp", ".amr", ".au", ".snd", ".iamf", ".mhas", ".ts", ".mts", ".m2ts",
    };

    private readonly FileStream _file;
    private readonly CancellationToken _token;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly byte[] _buffer = new byte[1 << 20];
    private long _start, _end, _audioBytes;
    private string? _decodedMd5;

    private AudioPayloadHash(FileStream file, CancellationToken token) => (_file, _token) = (file, token);

    /// <summary>The audio's hash, or null when the audio cannot be told apart from the rest of the file.</summary>
    public static AudioPayload? Compute(string path, CancellationToken token = default)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        var reader = new AudioPayloadHash(file, token);
        using (reader._hash)
        {
            string? kind = reader.Read(Path.GetExtension(path));
            return kind == null || reader._audioBytes == 0 ? null
                : new(kind, Convert.ToHexString(reader._hash.GetHashAndReset()), reader._decodedMd5, reader._audioBytes);
        }
    }

    private string? Read(string extension)
    {
        _start = AudioContentType.SkipId3(_file);
        _end = AudioEnd();
        switch (AudioContentType.Detect(_file))
        {
            case "FLAC": Flac(); return "FLAC";
            case "WAV" or "compressed WAV": Chunks(12, sizeBytes: 4, bigEndian: false, "fmt ", "data"); return "WAV";
            case "AIFF": Chunks(12, sizeBytes: 4, bigEndian: true, "COMM", "SSND"); return "AIFF";
            case "DFF": Chunks(16, sizeBytes: 8, bigEndian: true, "PROP", "DSD ", "DST "); return "DFF";
            case "DSF": Dsf(); return "DSF";
            case "M4A" or "ALAC" or "MP4": Mp4(); return "MP4";
            case "Ogg FLAC" or "Ogg Vorbis" or "Opus" or "Speex": Ogg(); return "Ogg";
            case "Matroska": Matroska(); return "Matroska";
            case "WMA": Asf(); return "ASF";
            case null when !PlainStreams.Contains(extension): return null;
            default:
                // Encoders and tag editors may leave zeros between a leading tag and the first frame.
                while (_start < _end && ReadByte(_start) == 0) _start++;
                Feed(_start, _end);
                return "Stream";
        }
    }

    /// <summary>Where the audio of an open file stops and the tags at its end begin.</summary>
    internal static long AudioEnd(FileStream file)
    {
        var reader = new AudioPayloadHash(file, default);
        using (reader._hash) return reader.AudioEnd();
    }

    private void Feed(long from, long to, bool audio = true)
    {
        to = Math.Min(to, _end);
        if (from < 0 || from >= to) return;
        _file.Position = from;
        while (from < to)
        {
            _token.ThrowIfCancellationRequested();
            int read = _file.Read(_buffer, 0, (int)Math.Min(_buffer.Length, to - from));
            if (read == 0) throw new EndOfStreamException("The file became shorter while it was being read.");
            _hash.AppendData(_buffer, 0, read);
            from += read;
            if (audio) _audioBytes += read;
        }
    }

    private byte[] Bytes(long position, int count)
    {
        _token.ThrowIfCancellationRequested();
        if (position < 0 || position >= _end) return [];
        _file.Position = position;
        var data = new byte[(int)Math.Min(count, _end - position)];
        return data[.._file.ReadAtLeast(data, data.Length, throwOnEndOfStream: false)];
    }

    private int ReadByte(long position)
    {
        if ((position & 0xFFFFF) == 0) _token.ThrowIfCancellationRequested();
        if (_file.Position != position) _file.Position = position;
        return _file.ReadByte();
    }

    private static bool Is(ReadOnlySpan<byte> data, string text) =>
        data.Length >= text.Length && System.Text.Encoding.Latin1.GetString(data[..text.Length]) == text;

    /// <summary>Where the audio stops: before any ID3v1, Lyrics3 and APEv2 tags at the end of the file.</summary>
    private long AudioEnd()
    {
        _end = _file.Length;
        for (int tags = 0; tags < 8; tags++)
        {
            long length = 0;
            if (Is(Bytes(_end - 128, 3), "TAG")) length = 128;
            else if (Bytes(_end - 32, 32) is { Length: 32 } ape && Is(ape, "APETAGEX"))
                length = BinaryPrimitives.ReadUInt32LittleEndian(ape.AsSpan(12)) + ((ape[23] & 0x80) != 0 ? 32L : 0);
            else if (Bytes(_end - 15, 15) is { Length: 15 } lyrics && Is(lyrics.AsSpan(6), "LYRICS200")
                && int.TryParse(System.Text.Encoding.ASCII.GetString(lyrics, 0, 6), out int size)) length = size + 15L;
            if (length <= 0 || length > _end - _start) break;
            _end -= length;
        }
        return _end;
    }

    private void Flac()
    {
        long position = _start + 4;
        while (Bytes(position, 4) is { Length: 4 } header)
        {
            long next = position + 4 + (header[1] << 16 | header[2] << 8 | header[3]);
            if (next > _end) break;
            if ((header[0] & 0x7F) == 0 && Bytes(position + 4, 34) is { Length: 34 } info)
            {
                Feed(position + 4, next, audio: false);
                if (info.AsSpan(18).ContainsAnyExcept((byte)0))
                    _decodedMd5 = Convert.ToHexString(info, 18, 16) + $"-{info[10]:X2}{info[11]:X2}{info[12]:X2}{info[13] >> 4:X}";
            }
            position = next;
            if ((header[0] & 0x80) != 0) break;
        }
        Feed(position, _end);
    }

    /// <summary>RIFF, RF64, AIFF and DSDIFF: a flat list of named, padded chunks after one file header.</summary>
    private void Chunks(int fileHeader, int sizeBytes, bool bigEndian, params string[] format)
    {
        long position = _start + fileHeader, longData = -1;
        while (Bytes(position, 4 + sizeBytes) is { } header && header.Length == 4 + sizeBytes)
        {
            var field = header.AsSpan(4);
            long size = sizeBytes == 8 ? BinaryPrimitives.ReadInt64BigEndian(field)
                : bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(field) : BinaryPrimitives.ReadUInt32LittleEndian(field);
            long content = position + header.Length;
            // RF64 keeps the real length of its audio in a chunk of its own.
            if (Is(header, "ds64") && Bytes(content + 8, 8) is { Length: 8 } length) longData = BinaryPrimitives.ReadInt64LittleEndian(length);
            if (Is(header, "data") && size == uint.MaxValue && longData >= 0) size = longData;
            if (size < 0 || size > _end - content) size = _end - content;
            int match = Array.FindIndex(format, name => Is(header, name));
            // The first name describes the format; the others hold audio.
            if (match >= 0) Feed(content, content + size, audio: match > 0);
            position = content + size + (size & 1);
        }
    }

    private void Dsf()
    {
        long position = _start + 28;
        while (Bytes(position, 12) is { Length: 12 } header && (Is(header, "fmt ") || Is(header, "data")))
        {
            long size = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(4));
            if (size < 12 || size > _end - position) size = _end - position;
            Feed(position + 12, position + size, audio: Is(header, "data"));
            position += size;
        }
    }

    private void Mp4()
    {
        long origin = -1;
        var indexes = new List<(long From, long To)>();
        for (long position = 0, next; Bytes(position, 16) is { Length: >= 8 } header; position = next)
        {
            if (!Box(header, position, _end, out string name, out long content, out next)) { Feed(position, _end); break; }
            if (name == "mdat")
            {
                if (origin < 0) origin = content;
                Feed(content, next);
            }
            else if (name is "moov" or "moof") indexes.Add((content, next));
        }
        // Read last, so it makes no difference whether the index is stored before or after the audio.
        foreach (var (from, to) in indexes) Mp4Index(from, to, origin, "", depth: 0);
    }

    private static bool Box(byte[] header, long position, long end, out string name, out long content, out long next)
    {
        long size = BinaryPrimitives.ReadUInt32BigEndian(header);
        int headerBytes = size == 1 ? 16 : 8;
        if (size == 1 && header.Length == 16) size = BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(8));
        else if (size == 0) size = end - position;
        name = System.Text.Encoding.Latin1.GetString(header, 4, 4);
        content = position + headerBytes;
        next = position + Math.Min(size, end - position);
        return size >= headerBytes;
    }

    // The decoder's setup and the tables that locate each frame. Without them the audio cannot be played.
    private void Mp4Index(long from, long to, long origin, string parent, int depth)
    {
        for (long position = from, next; position < to && Bytes(position, 16) is { Length: >= 8 } header; position = next)
        {
            if (!Box(header, position, to, out string name, out long content, out next)) { Feed(position, to, audio: false); return; }
            if (name is "trak" or "mdia" or "minf" or "stbl" or "traf" && depth < 8) Mp4Index(content, next, origin, name, depth + 1);
            else if (parent == "stbl" && name is "stco" or "co64")
            {
                // Longer tags in front of the audio move it, so its position only counts from where it starts.
                int width = name == "stco" ? 4 : 8;
                for (long entry = content + 8; entry < next; entry += 65536)
                {
                    var table = Bytes(entry, (int)Math.Min(65536, next - entry));
                    for (int i = 0; i + width <= table.Length; i += width)
                    {
                        long offset = width == 4 ? BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(i)) : BinaryPrimitives.ReadInt64BigEndian(table.AsSpan(i));
                        _hash.AppendData(BitConverter.GetBytes(offset - origin));
                    }
                }
            }
            else if (parent == "stbl" || name == "trun") Feed(content, next, audio: false);
        }
    }

    private void Asf()
    {
        long position = _start;
        while (Bytes(position, 24) is { Length: 24 } header)
        {
            long size = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(16));
            bool data = BinaryPrimitives.ReadUInt32BigEndian(header) == 0x3626B275;
            if (size < 24 && !data) { Feed(position, _end); return; }
            if (size < 24 || size > _end - position) size = _end - position;
            // The first 16 bytes repeat the file's id from the header that holds the tags.
            if (data) Feed(position + 40, position + size);
            else if (BinaryPrimitives.ReadUInt32BigEndian(header) == 0x3026B275) AsfHeader(position + 30, position + size);
            position += size;
        }
    }

    private void AsfHeader(long position, long end)
    {
        while (position < end && Bytes(position, 24) is { Length: 24 } header)
        {
            long size = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(16)), content = position + 24;
            if (size < 24 || size > end - position) { Feed(position, end, audio: false); return; }
            uint id = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (id == 0x9107DCB7) Feed(content, position + size, audio: false); // The codec and its setup.
            else if (id == 0xA1DCAB8C) Feed(content + 68, content + 76, audio: false); // The packet size.
            position += size;
        }
    }

    private sealed class OggStream { public string Codec = ""; public int Packet; public long Length; public bool Skip; }

    // Tag edits change how many pages the comment packet needs, and with it every later page's
    // number and checksum. The packets themselves stay the same, so those are hashed.
    private void Ogg()
    {
        var streams = new Dictionary<uint, OggStream>();
        long position = _start;
        while (position < _end)
        {
            var page = Bytes(position, 27 + 255);
            if (page.Length < 27 || !Is(page, "OggS") || page.Length < 27 + page[26]) { Feed(position, _end); return; }
            long body = position + 27 + page[26];
            uint serial = BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(14));
            if ((page[5] & 2) != 0 || !streams.TryGetValue(serial, out var stream))
            {
                var first = Bytes(body, 8);
                streams[serial] = stream = new() { Codec = Is(first, "OpusHead") ? "opus" : Is(first, "\x01vorbis") ? "vorbis" : Is(first, "\x7F" + "FLAC") ? "flac" : Is(first, "Speex") ? "speex" : "" };
            }
            for (int segment = 0; segment < page[26];)
            {
                int length = 0;
                bool complete = false;
                while (segment < page[26] && !complete) { int lace = page[27 + segment++]; length += lace; complete = lace < 255; }
                OggPacket(stream, body, length);
                body += length;
                if (!complete) continue;
                if (stream.Codec.Length > 0 && !stream.Skip) _hash.AppendData(BitConverter.GetBytes(stream.Length));
                stream.Packet++;
                stream.Length = 0;
            }
            position = body;
        }
    }

    private void OggPacket(OggStream stream, long from, int length)
    {
        if (stream.Codec.Length == 0) return;
        if (stream.Length == 0)
            // Every audio packet of FLAC starts with its sync code; its metadata blocks do not.
            stream.Skip = stream.Packet > 0 && (stream.Codec == "flac" ? length > 0 && ReadByte(from) != 0xFF : stream.Packet == 1);
        bool header = stream.Packet < (stream.Codec == "vorbis" ? 3 : 1);
        if (stream.Packet == 0 && stream.Length == 0 && stream.Codec == "opus" && length >= 19)
        {
            // Loudness tools store their gain here, beside the tags.
            Feed(from, from + 16, audio: false);
            Feed(from + 18, from + length, audio: false);
        }
        else if (stream.Packet == 0 && stream.Length == 0 && stream.Codec == "flac") Feed(from + 17, from + length, audio: false); // After the count of metadata packets.
        else if (!stream.Skip) Feed(from, from + length, audio: !header);
        stream.Length += length;
    }

    private void Matroska()
    {
        var audioTracks = new HashSet<long>();
        long number = -1, type = -1;
        _file.Position = _start;
        while (_file.Position < _end)
        {
            _token.ThrowIfCancellationRequested();
            long start = _file.Position, id = MatroskaCodec.ReadId(_file), size = MatroskaCodec.ReadSize(_file), content = _file.Position;
            if (id == 0xAE) number = type = -1;
            // Segment, Cluster, BlockGroup, Tracks and TrackEntry are entered; everything else is one step.
            if (id is 0x18538067 or 0x1F43B675 or 0xA0 or 0x1654AE6B or 0xAE && size != MatroskaCodec.SizeInvalid) continue;
            if (id < 0 || size < 0 || size > _end - content) { Feed(start, _end); return; }
            if (id is 0xD7 or 0x83 && size is > 0 and <= 8)
            {
                long value = 0;
                foreach (byte part in Bytes(content, (int)size)) value = value << 8 | part;
                if (id == 0xD7) number = value; else type = value;
                if (number >= 0 && type == 2) audioTracks.Add(number);
            }
            else if (id is 0xA1 or 0xA3)
            {
                if (audioTracks.Count == 0 || audioTracks.Contains(MatroskaCodec.ReadUnsignedVint(_file, out _))) Feed(content, content + size);
            }
            // Cluster times; then the codec, its setup, the sample format and how frames are packed.
            else if (id is 0xE7 or 0x86 or 0x63A2 or 0xE1 or 0x6D80) Feed(content, content + size, audio: false);
            _file.Position = content + size;
        }
    }
}
