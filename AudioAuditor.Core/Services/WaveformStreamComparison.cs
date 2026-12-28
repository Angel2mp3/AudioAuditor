using NAudio.Wave;

namespace AudioQualityChecker.Services;

public sealed record WaveformStreamMeasurement(long FramesA, long FramesB, long ComparedSamples,
    double Correlation, double RmsDifference, double PeakDifference)
{
    /// <summary>How much later the same sound comes in the second file; negative when it comes earlier.</summary>
    public double OffsetSeconds { get; init; }
    public int SampleRate { get; init; }
    public bool Resampled { get; init; }

    /// <summary>What was done to line the files up, or nothing when they already did.</summary>
    public string AlignmentNote => string.Join("  |  ", new[]
    {
        OffsetSeconds == 0 ? "" : FormattableString.Invariant($"Second file starts {Math.Abs(OffsetSeconds):0.000} s {(OffsetSeconds > 0 ? "later" : "earlier")}"),
        Resampled ? FormattableString.Invariant($"Compared at {SampleRate / 1000.0:0.###} kHz") : ""
    }.Where(part => part.Length > 0));
}

public static partial class WaveformStreamComparison
{
    public static WaveformStreamMeasurement Measure(string fileA, string fileB, CancellationToken token = default)
    {
        using var a = new MonoReader(fileA, token);
        using var b = new MonoReader(fileB, token);
        return Measure(a, b) with { SampleRate = a.Rate };
    }

    private static WaveformStreamMeasurement Measure(ISampleSource a, ISampleSource b)
    {
        long count = 0;
        double sumA = 0, sumB = 0, sumAB = 0, sumA2 = 0, sumB2 = 0, sumDiffSquared = 0, peak = 0;
        while (a.TryRead(out double x) && b.TryRead(out double y))
        {
            double difference = Math.Abs(x - y);
            if (difference > peak) peak = difference;
            sumDiffSquared += difference * difference;
            sumA += x;
            sumB += y;
            sumAB += x * y;
            sumA2 += x * x;
            sumB2 += y * y;
            count++;
        }
        a.Drain();
        b.Drain();

        double n = count;
        double varianceA = Math.Max(0, n * sumA2 - sumA * sumA);
        double varianceB = Math.Max(0, n * sumB2 - sumB * sumB);
        double denominator = Math.Sqrt(varianceA * varianceB);
        double correlation = denominator < 1e-20 ? 0 : (n * sumAB - sumA * sumB) / denominator;
        return new(a.FramesRead, b.FramesRead, count, correlation,
            count == 0 ? 0 : Math.Sqrt(sumDiffSquared / count), peak);
    }

    public static WaveformPoint[] ReadEnvelope(string file, long frames, int points, CancellationToken token = default)
    {
        if (frames <= 0 || points <= 0) return [];
        using var reader = new MonoReader(file, token);
        var envelope = new WaveformPoint[points];
        double framesPerPoint = (double)frames / points;
        for (int i = 0; i < points; i++)
        {
            long end = Math.Min((long)((i + 1) * framesPerPoint), frames);
            double min = 0, max = 0;
            while (reader.FramesRead < end)
            {
                if (!reader.TryRead(out double sample))
                    throw new IOException("The recording changed while its waveform was being read.");
                if (sample < min) min = sample;
                if (sample > max) max = sample;
            }
            envelope[i] = new WaveformPoint(min, max);
        }
        // Floating-point rounding may leave part of the final sample outside the displayed bins.
        while (reader.FramesRead < frames && reader.TryRead(out _)) { }
        if (reader.FramesRead != frames || reader.TryRead(out _))
            throw new IOException("The recording changed while its waveform was being read.");
        return envelope;
    }

    private interface ISampleSource
    {
        long FramesRead { get; }
        bool TryRead(out double value);
        void Drain();
    }

    private sealed class MonoReader : ISampleSource, IDisposable
    {
        private readonly IDisposable _owner;
        private readonly ISampleProvider _samples;
        private readonly CancellationToken _token;
        private readonly float[] _buffer;
        private readonly int _channels;
        private int _offset, _end;
        private bool _eof;
        public long FramesRead { get; private set; }
        public int Rate { get; }

        public MonoReader(string file, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var (owner, samples, format) = AudioAnalyzer.OpenAudioFile(file, token);
            if (owner == null || samples == null || format == null)
            {
                owner?.Dispose();
                throw new IOException("The recording could not be decoded.");
            }
            try
            {
                token.ThrowIfCancellationRequested();
                _owner = owner;
                _samples = samples;
                _channels = format.Channels;
                Rate = format.SampleRate;
                _buffer = new float[checked(8192 * _channels)];
                _token = token;
            }
            catch { owner.Dispose(); throw; }
        }

        public bool TryRead(out double value)
        {
            value = 0;
            while (_offset == _end)
            {
                if (_eof) return false;
                _token.ThrowIfCancellationRequested();
                int read = _samples.Read(_buffer, 0, _buffer.Length);
                if (read <= 0)
                {
                    _eof = true;
                    return false;
                }
                _offset = 0;
                _end = read - read % _channels;
            }
            for (int ch = 0; ch < _channels; ch++) value += _buffer[_offset++];
            value /= _channels;
            FramesRead++;
            return true;
        }

        public void Drain()
        {
            while (TryRead(out _)) { }
        }

        public void Dispose() => _owner.Dispose();
    }
}
