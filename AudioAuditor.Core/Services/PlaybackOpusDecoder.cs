using System.Buffers.Binary;
using Concentus.Structs;
using NAudio.Wave;

namespace AudioQualityChecker.Services;

internal sealed class PlaybackOpusDecoder : IPlaybackPcmDecoder
{
    private const int MaxPacketFrames = 5760;
    private readonly FileStream _file;
    private readonly OpusDecoder _decoder;
    private readonly uint _serial;
    private readonly long _firstAudioPage, _initialGranule, _endGranule;
    private readonly int _preSkip;
    private readonly float _gain;
    private readonly MemoryStream _partial = new();
    private readonly Queue<byte[]> _packets = new();
    private readonly short[] _pcm;
    private int _pcmOffset, _pcmEnd;
    private long _cursor, _skipUntil;
    private uint? _sequence;
    private bool _ended;
    private sealed record Page(long Offset, byte Flags, long Granule, uint Serial, uint Sequence, byte[] Laces, byte[] Data)
    {
        internal long End => Offset + 27 + Laces.Length + Data.Length;
    }

    internal PlaybackOpusDecoder(string path, CancellationToken cancellation)
    {
        _file = File.OpenRead(path);
        try
        {
            var headPage = ReadPage(cancellation);
            _serial = headPage.Serial;
            if (headPage.Flags != 2) throw new NotSupportedException("Opus stream requires the compatibility decoder.");
            var heads = Packets(headPage);
            if (heads.Count != 1 || heads[0].Length != 19 || !heads[0].AsSpan(0, 8).SequenceEqual("OpusHead"u8))
                throw new NotSupportedException("Unsupported Opus identification header.");
            var head = heads[0];
            int channels = head[9];
            if (head[8] > 15 || channels is not (1 or 2) || head[18] != 0)
                throw new NotSupportedException("Opus channel mapping requires the compatibility decoder.");
            _preSkip = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(10));
            _gain = MathF.Pow(10, BinaryPrimitives.ReadInt16LittleEndian(head.AsSpan(16)) / (20f * 256));
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, channels);
            _pcm = new short[MaxPacketFrames * channels];
#pragma warning disable CS0618
            _decoder = new OpusDecoder(48000, channels);
#pragma warning restore CS0618
            bool tags = false;
            Page first;
            List<byte[]> audio;
            do
            {
                first = ReadPage(cancellation);
                audio = Packets(first);
                if (!tags && audio.Count > 0)
                {
                    if (audio[0].Length < 8 || !audio[0].AsSpan(0, 8).SequenceEqual("OpusTags"u8))
                        throw new InvalidDataException("Missing Opus comment header.");
                    audio.RemoveAt(0); tags = true;
                }
            } while (audio.Count == 0);
            long decoded = audio.Sum(p => (long)PacketFrames(p));
            if (first.Granule < 0 || ((first.Flags & 4) == 0 && first.Granule < decoded))
                throw new InvalidDataException("Invalid initial Opus granule position.");
            _initialGranule = Math.Max(0, first.Granule - decoded);
            if ((first.Flags & 1) != 0) throw new NotSupportedException("Continued initial Opus packet requires the compatibility decoder.");
            _firstAudioPage = first.Offset;
            long resume = _file.Position;
            var final = FindFinalPage(cancellation);
            if (final.Serial != _serial || (final.Flags & 4) == 0)
                throw new NotSupportedException("Chained or unfinished Opus stream requires the compatibility decoder.");
            _endGranule = final.Granule;
            if (_endGranule < _initialGranule + _preSkip) throw new InvalidDataException("Invalid final Opus granule position.");
            SampleFrames = _endGranule - _initialGranule - _preSkip;
            _cursor = _initialGranule; _skipUntil = _initialGranule + _preSkip;
            _file.Position = resume;
            Enqueue(first, audio);
        }
        catch { _partial.Dispose(); _file.Dispose(); throw; }
    }

    public WaveFormat WaveFormat { get; }
    public long SampleFrames { get; }
    private static int PacketFrames(byte[] packet)
    {
        int frames = OpusPacketInfo.GetNumSamples(packet.AsSpan(), 48000);
        if (frames is <= 0 or > MaxPacketFrames) throw new InvalidDataException($"Invalid Opus packet duration ({packet.Length} bytes, {frames} samples).");
        return frames;
    }

    private Page ReadPage(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        long offset = _file.Position;
        byte[] header = new byte[27]; _file.ReadExactly(header);
        if (!header.AsSpan(0, 4).SequenceEqual("OggS"u8) || header[4] != 0)
            throw new InvalidDataException("Invalid Ogg page header.");
        byte[] laces = new byte[header[26]]; _file.ReadExactly(laces);
        byte[] data = new byte[laces.Sum(b => (int)b)]; _file.ReadExactly(data);
        uint expected = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(22));
        header.AsSpan(22, 4).Clear();
        uint crc = Crc(Crc(Crc(0, header), laces), data);
        if (crc != expected) throw new InvalidDataException("Ogg page checksum failed.");
        return new(offset, header[5], BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(6)),
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(14)), BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(18)), laces, data);
    }

    private static readonly uint[] CrcTable = CreateCrcTable();

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint value = 0; value < table.Length; value++)
        {
            uint crc = value << 24;
            for (int bit = 0; bit < 8; bit++) crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
            table[value] = crc;
        }
        return table;
    }

    internal static uint Crc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes) crc = (crc << 8) ^ CrcTable[((crc >> 24) ^ value) & 0xff];
        return crc;
    }

    private List<byte[]> Packets(Page page)
    {
        if (page.Serial != _serial || (_sequence is { } previous && page.Sequence != unchecked(previous + 1)))
            throw new InvalidDataException("Unexpected Ogg logical stream or page sequence.");
        if (((page.Flags & 1) != 0) != (_partial.Length > 0)) throw new InvalidDataException("Invalid continued Ogg packet.");
        _sequence = page.Sequence;
        var packets = new List<byte[]>();
        int offset = 0;
        foreach (byte size in page.Laces)
        {
            if (_partial.Length + size > 1024 * 1024) throw new NotSupportedException("Ogg packet exceeds the playback buffer limit.");
            _partial.Write(page.Data, offset, size); offset += size;
            if (size < 255) { packets.Add(_partial.ToArray()); _partial.SetLength(0); }
        }
        return packets;
    }

    private void Enqueue(Page page, List<byte[]> packets)
    {
        long frames = packets.Sum(p => (long)PacketFrames(p));
        long end = checked(_cursor + frames);
        if (packets.Count > 0 && ((page.Flags & 4) == 0 ? page.Granule != end
            : page.Granule > end || page.Granule < end - PacketFrames(packets[^1])))
            throw new InvalidDataException("Invalid Opus page duration.");
        foreach (var packet in packets) _packets.Enqueue(packet);
        if ((page.Flags & 4) != 0)
        {
            if (_partial.Length != 0 || page.Granule != _endGranule) throw new InvalidDataException("Invalid Opus ending.");
            _ended = true;
        }
    }

    public int Read(float[] samples, CancellationToken cancellation)
    {
        while (_pcmOffset == _pcmEnd)
        {
            cancellation.ThrowIfCancellationRequested();
            while (_packets.Count == 0)
            {
                if (_ended) return 0;
                var page = ReadPage(cancellation);
                Enqueue(page, Packets(page));
            }
            byte[] packet = _packets.Dequeue();
            int frames = PacketFrames(packet), channels = WaveFormat.Channels;
            if (_decoder.Decode(packet.AsSpan(), _pcm.AsSpan(0, frames * channels), frames, false) != frames)
                throw new InvalidDataException("Opus packet decoded an unexpected sample count.");
            long start = _cursor; _cursor += frames;
            int skip = (int)Math.Clamp(_skipUntil - start, 0, frames);
            int end = (int)Math.Clamp(_endGranule - start, skip, frames);
            _pcmOffset = skip * channels;
            _pcmEnd = end * channels;
        }
        int read = Math.Min(samples.Length, _pcmEnd - _pcmOffset);
        for (int i = 0; i < read; i++) samples[i] = _pcm[_pcmOffset + i] / 32768f * _gain;
        _pcmOffset += read;
        return read;
    }

    private Page FindFinalPage(CancellationToken cancellation)
    {
        long start = Math.Max(0, _file.Length - 65536);
        byte[] tail = new byte[(int)(_file.Length - start)]; _file.Position = start; _file.ReadExactly(tail);
        for (int i = tail.Length - 27; i >= 0; i--)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!tail.AsSpan(i, 4).SequenceEqual("OggS"u8)) continue;
            try { _file.Position = start + i; var page = ReadPage(cancellation); if (page.End == _file.Length) return page; }
            catch (Exception ex) when (ex is IOException or InvalidDataException) { }
        }
        throw new NotSupportedException("Opus duration is unavailable.");
    }

    private byte[]? _pageSearch;

    private Page? FindPage(long offset, CancellationToken cancellation)
    {
        _file.Position = offset;
        var search = (_pageSearch ??= new byte[65536]).AsSpan(0, (int)Math.Min(65536, _file.Length - offset));
        _file.ReadExactly(search);
        for (int i = 0; i + 27 <= search.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!search.Slice(i, 4).SequenceEqual("OggS"u8)) continue;
            try
            {
                _file.Position = offset + i; var page = ReadPage(cancellation);
                if (page.Serial == _serial) return page;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException) { }
        }
        return null;
    }

    public void Seek(long sampleFrame, CancellationToken cancellation)
    {
        _packets.Clear(); _partial.SetLength(0); _pcmOffset = _pcmEnd = 0; _sequence = null;
        _decoder.ResetState(); _ended = sampleFrame == SampleFrames;
        if (_ended) return;
        long target = _initialGranule + _preSkip + sampleFrame, preroll = target - 3840;
        long low = _firstAudioPage, high = _file.Length, best = _firstAudioPage;
        while (high - low > 65536)
        {
            cancellation.ThrowIfCancellationRequested();
            long middle = low + (high - low) / 2;
            var page = FindPage(middle, cancellation);
            if (page == null || page.Granule < 0 || page.Granule > preroll) high = middle;
            else
            {
                if ((page.Flags & 5) == 0) best = page.Offset;
                low = page.End;
            }
        }
        while (low < high)
        {
            var page = FindPage(low, cancellation);
            if (page == null || page.Granule > preroll) break;
            if (page.Granule >= 0 && (page.Flags & 5) == 0) best = page.Offset;
            low = page.End;
        }
        _file.Position = best;
        var first = ReadPage(cancellation);
        var packets = Packets(first);
        _cursor = best == _firstAudioPage ? _initialGranule : first.Granule - packets.Sum(p => (long)PacketFrames(p));
        _skipUntil = target;
        Enqueue(first, packets);
    }

    public void Dispose() { _partial.Dispose(); _file.Dispose(); }
}
