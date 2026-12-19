using NAudio.Wave;

namespace AudioQualityChecker.Services;

internal sealed class PlaybackMpegDecoder : IPlaybackPcmDecoder
{
    private readonly FileStream _file;
    private readonly Mp3FileReaderBase _reader;
    private byte[] _buffer = [];
    private long _skipBytes;

    internal PlaybackMpegDecoder(string path)
    {
        _file = File.OpenRead(path);
        try
        {
            _reader = new Mp3FileReaderBase(_file, format => new MpegFrameReader(format));
            if (_reader.Length <= 0)
                throw new InvalidDataException("No MPEG audio frames found.");
        }
        catch
        {
            _reader?.Dispose();
            _file.Dispose();
            throw;
        }
    }

    public WaveFormat WaveFormat => _reader.WaveFormat;
    public long SampleFrames => _reader.Length / WaveFormat.BlockAlign;

    public void Seek(long sampleFrame, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        // Decode a short lead-in to refill the Layer III bit reservoir before the target.
        const int leadInFrames = 10 * 1152;
        _reader.Position = Math.Max(0, sampleFrame - leadInFrames) * WaveFormat.BlockAlign;
        _skipBytes = sampleFrame * WaveFormat.BlockAlign - _reader.Position;
    }

    public int Read(float[] samples, CancellationToken cancellation)
    {
        int bytes = samples.Length * sizeof(float);
        if (_buffer.Length < bytes) _buffer = new byte[bytes];
        while (_skipBytes > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            int skipped = _reader.Read(_buffer, 0, (int)Math.Min(bytes, _skipBytes));
            if (skipped == 0) return 0;
            _skipBytes -= skipped;
        }
        cancellation.ThrowIfCancellationRequested();
        int read = _reader.Read(_buffer, 0, bytes);
        Buffer.BlockCopy(_buffer, 0, samples, 0, read);
        return read / sizeof(float);
    }

    public void Dispose()
    {
        _reader.Dispose();
        _file.Dispose();
    }
}
