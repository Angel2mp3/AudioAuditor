namespace AudioQualityChecker.Services.Analysis;

// A ring retains only one window, including when adjacent windows overlap.
internal sealed class SampleWindowCollector
{
    private readonly long[] _starts;
    private readonly int _frames, _channels;
    private readonly float[] _ring, _window;
    private readonly Action<float[]> _consume;
    private long _position;
    private int _write, _next;
    internal SampleWindowCollector(long[] starts, int frames, int channels, Action<float[]> consume)
    {
        if (frames <= 0 || channels <= 0 || starts.Any(s => s < 0) || !starts.SequenceEqual(starts.Order()))
            throw new ArgumentException("Sample windows must have non-negative, ordered positions.");
        _starts = starts;
        _frames = frames;
        _channels = channels;
        _consume = consume;
        _ring = starts.Length == 0 ? Array.Empty<float>() : new float[checked(frames * channels)];
        _window = starts.Length == 0 ? Array.Empty<float>() : new float[_ring.Length];
    }

    internal bool Complete => _next == _starts.Length;

    internal static long[] SpectralPositions(long totalFrames)
    {
        int count = (int)Math.Min(AudioAnalyzer.AnalysisSegments, totalFrames / AudioAnalyzer.FftSize);
        if (count < 3)
            return[];
        long start = (long)(totalFrames * .05), end = (long)(totalFrames * .95);
        long range = end - start - AudioAnalyzer.FftSize;
        if (range < AudioAnalyzer.FftSize * 3)
        {
            start = 0;
            range = totalFrames - AudioAnalyzer.FftSize;
        }

        long step = range / count;
        return Enumerable.Range(0, count).Select(i => start + i * step).ToArray();
    }

    internal void Process(float[] buffer, int frames)
    {
        int consumed = 0;
        while (consumed < frames && !Complete)
        {
            long end = checked(_starts[_next] + _frames);
            int take = (int)Math.Min(frames - consumed, end - _position);
            int remaining = take * _channels, source = consumed * _channels;
            while (remaining > 0)
            {
                int copy = Math.Min(remaining, _ring.Length - _write);
                Array.Copy(buffer, source, _ring, _write, copy);
                _write = (_write + copy) % _ring.Length;
                source += copy;
                remaining -= copy;
            }

            consumed += take;
            _position += take;
            if (_position == end)
            {
                int tail = _ring.Length - _write;
                Array.Copy(_ring, _write, _window, 0, tail);
                Array.Copy(_ring, 0, _window, tail, _write);
                _consume(_window);
                _next++;
            }
        }
    }
}
