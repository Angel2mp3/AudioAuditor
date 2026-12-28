using NAudio.Wave;

namespace AudioQualityChecker.Services.Analysis;

// Spectral analysis seeks between windows. A playback worker would decode ahead into
// a two-second buffer that is discarded at the next seek.
internal sealed class FlacWindowStream : WaveStream
{
    private readonly PlaybackFlacDecoder _decoder;
    private readonly CancellationToken _token;
    private readonly float[] _buffer;
    private int _offset, _available;
    private long _position;

    internal FlacWindowStream(string path, CancellationToken token)
    {
        _token = token;
        _decoder = new PlaybackFlacDecoder(path, token, conceal: true);
        try
        {
            Length = checked(_decoder.SampleFrames * WaveFormat.BlockAlign);
            _buffer = new float[4096 * WaveFormat.Channels];
            // Match the progressive reader's startup validation before accepting this decoder.
            long prime = Math.Min(Length, WaveFormat.AverageBytesPerSecond / 4);
            while (prime > 0)
            {
                int read = _decoder.Read(_buffer, token);
                if (read == 0) break;
                prime -= read * sizeof(float);
            }
            _needsSeek = true;
        }
        catch { _decoder.Dispose(); throw; }
    }

    public override WaveFormat WaveFormat => _decoder.WaveFormat;
    public override long Length { get; }
    private bool _needsSeek;
    public override long Position
    {
        get => _position;
        set
        {
            _position = Math.Clamp(value, 0, Length) / WaveFormat.BlockAlign * WaveFormat.BlockAlign;
            _available = 0;
            _needsSeek = true;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var destination = buffer.AsSpan(offset, count);
        int written = 0;
        while (!destination.IsEmpty && _position < Length)
        {
            _token.ThrowIfCancellationRequested();
            if (_needsSeek)
            {
                _decoder.Seek(_position / WaveFormat.BlockAlign, _token);
                _needsSeek = false;
            }
            if (_available == 0)
            {
                _available = _decoder.Read(_buffer, _token) * sizeof(float);
                if (_available == 0) break;
                _offset = 0;
            }
            int take = Math.Min(destination.Length, _available);
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(_buffer.AsSpan()).Slice(_offset, take).CopyTo(destination);
            _offset += take;
            _available -= take;
            written += take;
            _position += take;
            destination = destination[take..];
        }
        return written;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _decoder.Dispose();
        base.Dispose(disposing);
    }
}
