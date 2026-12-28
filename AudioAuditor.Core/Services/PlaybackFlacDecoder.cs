using System.Buffers.Binary;
using NAudio.Wave;

namespace AudioQualityChecker.Services;

internal sealed class PlaybackFlacDecoder : IPlaybackPcmDecoder
{
    private readonly FileStream _file;
    private readonly byte[] _encoded;
    private readonly long _audioStart;
    private readonly int _bits, _fixedBlockSize;
    private readonly List<(long Sample, long Offset)> _seekPoints = [(0, 0)];
    private float[] _frame = [];
    private int _frameOffset;
    private long _nextFrame;
    private byte[]? _seekBuffer;
    // Concealment (analysis only): a damaged stretch plays as silence up to the next intact frame.
    private readonly bool _conceal;
    private long _gapEnd, _gapOffset;

    /// <param name="conceal">
    /// Skip damaged frames instead of failing, as Media Foundation does. Analysis wants a measurement
    /// of the intact audio (integrity checking reports the damage); playback keeps failing loudly.
    /// </param>
    internal PlaybackFlacDecoder(string path, CancellationToken cancellation, bool conceal = false)
    {
        _conceal = conceal;
        _file = File.OpenRead(path);
        try
        {
            byte[] header = new byte[4]; _file.ReadExactly(header);
            if (!header.AsSpan().SequenceEqual("fLaC"u8)) throw new NotSupportedException("Not a native FLAC stream.");
            int maxFrameBytes = 0;
            bool last;
            do
            {
                cancellation.ThrowIfCancellationRequested();
                _file.ReadExactly(header);
                last = (header[0] & 128) != 0;
                int type = header[0] & 127, length = (header[1] << 16) | (header[2] << 8) | header[3];
                if (length > _file.Length - _file.Position) throw new InvalidDataException("Truncated FLAC metadata.");
                if (type == 0)
                {
                    if (WaveFormat != null || length != 34) throw new InvalidDataException("Invalid FLAC STREAMINFO.");
                    byte[] info = new byte[34]; _file.ReadExactly(info);
                    _fixedBlockSize = BinaryPrimitives.ReadUInt16BigEndian(info.AsSpan(2));
                    maxFrameBytes = (info[7] << 16) | (info[8] << 8) | info[9];
                    ulong format = BinaryPrimitives.ReadUInt64BigEndian(info.AsSpan(10));
                    int rate = (int)(format >> 44), channels = (int)((format >> 41) & 7) + 1;
                    _bits = (int)((format >> 36) & 31) + 1;
                    SampleFrames = (long)(format & 0xFFFFFFFFF);
                    if (rate <= 0 || _bits > 24 || _fixedBlockSize == 0)
                        throw new NotSupportedException("FLAC stream requires the compatibility decoder.");
                    WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
                }
                else if (type == 3 && length % 18 == 0 && length <= 18 * 32768)
                {
                    byte[] point = new byte[18];
                    for (int i = 0; i < length / 18; i++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        _file.ReadExactly(point);
                        long sample = BinaryPrimitives.ReadInt64BigEndian(point), offset = BinaryPrimitives.ReadInt64BigEndian(point.AsSpan(8));
                        if (sample > 0 && offset >= 0 && offset < _file.Length) _seekPoints.Add((sample, offset));
                    }
                }
                else _file.Seek(length, SeekOrigin.Current);
            } while (!last);
            if (WaveFormat == null) throw new InvalidDataException("Missing FLAC STREAMINFO.");
            _audioStart = _file.Position;
            _seekPoints.Sort((a, b) => a.Sample.CompareTo(b.Sample));
            // A legal frame is bounded by its sample count, channel count and residual coding.
            int ceiling = checked(_fixedBlockSize * WaveFormat.Channels * 8 + 65536);
            if (maxFrameBytes > ceiling) throw new NotSupportedException("FLAC frame exceeds the playback buffer limit.");
            _encoded = new byte[maxFrameBytes > 0 ? maxFrameBytes : ceiling];
            // An encoder writing to a pipe never learns the total and stores zero.
            if (SampleFrames == 0) SampleFrames = LengthFromLastFrame(cancellation);
            _seekPoints.RemoveAll(point => point.Sample >= SampleFrames);
            _file.Position = _audioStart;
        }
        catch { _file.Dispose(); throw; }
    }

    public WaveFormat WaveFormat { get; } = null!;
    public long SampleFrames { get; }
    internal long AudioBytes => _file.Length - _audioStart;

    // The last frame that decodes intact names its own position, so its end is the recording's length.
    private long LengthFromLastFrame(CancellationToken cancellation)
    {
        // Far more than any tag or damaged stretch at the end, without reading a whole file of garbage.
        const long maximumSearch = 64L * 1024 * 1024;
        int channels = WaveFormat.Channels;
        // The header's largest frame size can be wrong, and tiny steps would take minutes.
        int step = Math.Max(_encoded.Length, 65536);
        var buffer = new byte[step * 2];
        for (long end = _file.Length; end > _audioStart && _file.Length - end < maximumSearch; end -= step)
        {
            long start = Math.Max(_audioStart, end - step);
            _file.Position = start;
            int length = Fill(buffer, cancellation);
            for (int offset = (int)Math.Min(length, end - start) - 1; offset >= 0; offset--)
            {
                if (!FlacFileReader.TryReadPlaybackFrameHeader(buffer, length, channels, _bits, WaveFormat.SampleRate, offset, out _, out _)) continue;
                try
                {
                    var frame = FlacFileReader.DecodePlaybackFrame(buffer, length, channels, _bits, WaveFormat.SampleRate, offset);
                    return checked((frame.Variable ? frame.FrameNumber : frame.FrameNumber * _fixedBlockSize) + frame.Samples.Length / channels);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException) { }
            }
        }
        throw new NotSupportedException("FLAC stream requires the compatibility decoder.");
    }

    private void DecodeFrame(CancellationToken cancellation)
    {
        // Loops only when concealing: each pass resumes at least one byte further on.
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            if (_nextFrame < _gapEnd)
            {
                int silent = (int)Math.Min(_gapEnd - _nextFrame, 4096);
                _frame = new float[silent * WaveFormat.Channels]; _frameOffset = 0;
                _nextFrame += silent;
                if (_nextFrame == _gapEnd) _file.Position = _gapOffset;
                return;
            }
            long offset = _file.Position;
            try
            {
                int length = Fill(_encoded, cancellation);
                if (length == 0) throw new EndOfStreamException("FLAC ended before its declared duration.");
                var frame = FlacFileReader.DecodePlaybackFrame(_encoded, length, WaveFormat.Channels, _bits, WaveFormat.SampleRate);
                long sample = frame.Variable ? frame.FrameNumber : checked(frame.FrameNumber * _fixedBlockSize);
                if (sample != _nextFrame || frame.Samples.Length / WaveFormat.Channels > SampleFrames - sample)
                    throw new InvalidDataException("FLAC frame positions do not match the stream duration.");
                _file.Position = offset + frame.Bytes;
                _frame = frame.Samples; _frameOffset = 0;
                _nextFrame = sample + _frame.Length / WaveFormat.Channels;
                return;
            }
            catch (Exception ex) when (_conceal && ex is IOException or InvalidDataException)
            {
                Resync(offset + 1, cancellation);
                if (_nextFrame >= SampleFrames) { _frame = []; _frameOffset = 0; return; }
            }
        }
    }

    private int Fill(byte[] buffer, CancellationToken cancellation)
    {
        int length = 0;
        while (length < buffer.Length)
        {
            cancellation.ThrowIfCancellationRequested();
            int read = _file.Read(buffer, length, buffer.Length - length);
            if (read == 0) break;
            length += read;
        }
        return length;
    }

    // Finds the next frame at or after `from` that decodes intact and continues the stream, and
    // schedules silence up to it. With none left, the stream ends where the damage starts.
    private void Resync(long from, CancellationToken cancellation)
    {
        int channels = WaveFormat.Channels;
        var buffer = _seekBuffer ??= new byte[_encoded.Length * 2];
        for (long chunk = from; chunk < _file.Length; chunk += _encoded.Length)
        {
            _file.Position = chunk;
            int length = Fill(buffer, cancellation);
            // Candidates start in the first half only; a whole frame (at most _encoded.Length) still fits.
            for (int offset = 0; offset < Math.Min(length, _encoded.Length) && offset + 8 < length; offset++)
            {
                if (!FlacFileReader.TryReadPlaybackFrameHeader(buffer, length, channels, _bits, WaveFormat.SampleRate,
                    offset, out long number, out bool variable)) continue;
                if (variable ? number > SampleFrames : number > SampleFrames / _fixedBlockSize) continue;
                long sample = variable ? number : number * _fixedBlockSize;
                if (sample < _nextFrame || sample >= SampleFrames) continue;
                try
                {
                    // The same checks DecodeFrame applies, so the frame resumed at is sure to decode.
                    var frame = FlacFileReader.DecodePlaybackFrame(buffer, length, channels, _bits, WaveFormat.SampleRate, offset);
                    if (frame.Samples.Length / channels > SampleFrames - sample) continue;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException) { continue; }
                _gapEnd = sample; _gapOffset = chunk + offset;
                _file.Position = _gapOffset;
                return;
            }
        }
        _gapEnd = _nextFrame = SampleFrames;
    }

    public int Read(float[] samples, CancellationToken cancellation)
    {
        if (_frameOffset == _frame.Length)
        {
            if (_nextFrame >= SampleFrames) return 0;
            DecodeFrame(cancellation);
        }
        int read = Math.Min(samples.Length, _frame.Length - _frameOffset);
        Array.Copy(_frame, _frameOffset, samples, 0, read);
        _frameOffset += read;
        return read;
    }

    public void Seek(long sampleFrame, CancellationToken cancellation)
    {
        var table = _seekPoints.Last(p => p.Sample <= sampleFrame);
        var point = Bisect(table, sampleFrame, cancellation);
        try { DecodeTo(point, sampleFrame, cancellation); }
        // A header that passed CRC-8 by chance inside compressed data: walk from the seek table instead.
        catch (Exception ex) when (point != table && ex is IOException or InvalidDataException) { DecodeTo(table, sampleFrame, cancellation); }
    }

    // Narrows the byte range holding sampleFrame by reading frame headers only; decoding candidate
    // frames here cost most of an analysis scan's CPU.
    private (long Sample, long Offset) Bisect((long Sample, long Offset) point, long sampleFrame, CancellationToken cancellation)
    {
        if (sampleFrame - point.Sample <= WaveFormat.SampleRate * 2L) return point;
        var next = _seekPoints.FirstOrDefault(p => p.Sample > sampleFrame, (Sample: SampleFrames, Offset: _file.Length - _audioStart));
        long low = _audioStart + point.Offset, high = _audioStart + next.Offset, highSample = next.Sample;
        _seekBuffer ??= new byte[_encoded.Length * 2];
        while (high - low > _seekBuffer.Length)
        {
            cancellation.ThrowIfCancellationRequested();
            long middle = low + (high - low) / 2;
            _file.Position = middle;
            int length = _file.ReadAtLeast(_seekBuffer, (int)Math.Min(_seekBuffer.Length, _file.Length - middle), throwOnEndOfStream: false);
            bool found = false;
            for (int offset = 0; offset + 8 < length; offset++)
            {
                if (!FlacFileReader.TryReadPlaybackFrameHeader(_seekBuffer, length, WaveFormat.Channels, _bits, WaveFormat.SampleRate,
                    offset, out long number, out bool variable)) continue;
                if (variable ? number > SampleFrames : number > SampleFrames / _fixedBlockSize) continue;
                long sample = variable ? number : number * _fixedBlockSize;
                // Frames between the bounds must number between them; anything else is a false sync.
                if (sample <= point.Sample || sample >= highSample) continue;
                if (sample <= sampleFrame) { point = (sample, middle + offset - _audioStart); low = middle + offset; }
                else { high = middle; highSample = sample; }
                found = true; break;
            }
            if (!found) high = middle;
        }
        return point;
    }

    private void DecodeTo((long Sample, long Offset) point, long sampleFrame, CancellationToken cancellation)
    {
        _file.Position = checked(_audioStart + point.Offset);
        _nextFrame = point.Sample; _frame = []; _frameOffset = 0; _gapEnd = 0;
        while (_nextFrame < sampleFrame)
        {
            DecodeFrame(cancellation);
            long start = _nextFrame - _frame.Length / WaveFormat.Channels;
            _frameOffset = (int)Math.Min(_frame.Length, (sampleFrame - start) * WaveFormat.Channels);
        }
    }

    public void Dispose() => _file.Dispose();
}
