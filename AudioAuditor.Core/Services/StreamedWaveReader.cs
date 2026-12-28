using System.Buffers.Binary;
using System.Text;
using NAudio.Wave;

namespace AudioQualityChecker.Services;

/// <summary>
/// Reads a WAV whose length was never stored. Tools that write WAV to a pipe cannot go back and
/// fill it in, so the header keeps a placeholder and the audio simply runs to the end of the file.
/// </summary>
internal sealed class StreamedWaveReader : WaveStream
{
    // FFmpeg writes 0xFFFFFFFF, SoX 0x7FFFF000 and several others 0x7FFFFFFF. Only these exact
    // values count: any other size that runs past the end of the file is a damaged recording.
    private static bool IsPlaceholder(uint size) => size is uint.MaxValue or 0x7FFFF000 or int.MaxValue;

    private readonly FileStream _file;
    private readonly long _dataStart;

    private StreamedWaveReader(FileStream file, long dataStart, long length, WaveFormat source, WaveFormat samples)
    {
        _file = file;
        _dataStart = dataStart;
        Length = length;
        SourceFormat = source;
        WaveFormat = samples;
        file.Position = dataStart;
    }

    /// <summary>The format chunk as stored, including any speaker mask.</summary>
    internal WaveFormat SourceFormat { get; }
    /// <summary>The same samples described as plain PCM or float, which every converter accepts.</summary>
    public override WaveFormat WaveFormat { get; }
    /// <summary>The audio that is really there, in whole sample frames.</summary>
    public override long Length { get; }

    public override long Position
    {
        get => _file.Position - _dataStart;
        set => _file.Position = _dataStart + Math.Clamp(value - value % WaveFormat.BlockAlign, 0, Length);
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        _file.Read(buffer, offset, (int)Math.Min(count, Math.Max(0, Length - Position)));

    protected override void Dispose(bool disposing)
    {
        if (disposing) _file.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>False for every WAV with a real length, and for sample formats this reader does not know.</summary>
    internal static bool TryOpen(string path, out StreamedWaveReader? reader)
    {
        reader = null;
        FileStream? file = null;
        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            if (!FindAudio(file, out long dataStart, out var source) || source == null
                || SampleFormat(source) is not { } samples) return false;
            long length = file.Length - dataStart;
            length -= length % samples.BlockAlign;
            if (length <= 0) return false;
            reader = new StreamedWaveReader(file, dataStart, length, source, samples);
            file = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or FormatException) { return false; }
        finally { file?.Dispose(); }
    }

    /// <summary>Whether the audio chunk stores a placeholder instead of its length. Leaves the position unchanged.</summary>
    internal static bool HasPlaceholderLength(FileStream file)
    {
        long position = file.Position;
        try { return FindAudio(file, out _, out _); }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or FormatException or EndOfStreamException) { return false; }
        finally { file.Position = position; }
    }

    private static bool FindAudio(FileStream file, out long dataStart, out WaveFormat? format)
    {
        dataStart = 0;
        format = null;
        var header = new byte[12];
        file.Position = 0;
        // RF64 keeps its real sizes in a separate table, so 0xFFFFFFFF is normal there.
        if (file.ReadAtLeast(header, 12, throwOnEndOfStream: false) < 12
            || !header.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !header.AsSpan(8, 4).SequenceEqual("WAVE"u8)) return false;
        while (file.ReadAtLeast(header.AsSpan(0, 8), 8, throwOnEndOfStream: false) == 8)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
            long remaining = file.Length - file.Position;
            if (header.AsSpan(0, 4).SequenceEqual("data"u8))
            {
                dataStart = file.Position;
                return IsPlaceholder(size) && size > remaining;
            }
            if (size > remaining) return false;
            long next = file.Position + size + (size & 1);
            if (header.AsSpan(0, 4).SequenceEqual("fmt "u8) && size is >= 16 and <= 1024)
            {
                using var chunk = new BinaryReader(file, Encoding.ASCII, leaveOpen: true);
                format = WaveFormat.FromFormatChunk(chunk, (int)size);
            }
            file.Position = next;
        }
        return false;
    }

    private static WaveFormat? SampleFormat(WaveFormat source)
    {
        var encoding = source.Encoding;
        if (encoding == WaveFormatEncoding.Extensible)
        {
            Guid subtype = source switch
            {
                WaveFormatExtensible extensible => extensible.SubFormat,
                WaveFormatExtraData { ExtraSize: >= 22 } extra => new Guid(extra.ExtraData.AsSpan(6, 16)),
                _ => Guid.Empty
            };
            encoding = subtype == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_PCM ? WaveFormatEncoding.Pcm
                : subtype == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT ? WaveFormatEncoding.IeeeFloat
                : WaveFormatEncoding.Unknown;
        }
        bool supported = encoding == WaveFormatEncoding.Pcm && source.BitsPerSample is 8 or 16 or 24 or 32
            || encoding == WaveFormatEncoding.IeeeFloat && source.BitsPerSample is 32 or 64;
        int align = source.Channels * source.BitsPerSample / 8;
        if (!supported || source.Channels < 1 || source.SampleRate <= 0 || source.BlockAlign != align) return null;
        return WaveFormat.CreateCustomFormat(encoding, source.SampleRate, source.Channels, source.SampleRate * align, align, source.BitsPerSample);
    }
}
