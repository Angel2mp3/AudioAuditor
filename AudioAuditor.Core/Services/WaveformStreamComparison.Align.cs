using System.Numerics;

namespace AudioQualityChecker.Services;

public static partial class WaveformStreamComparison
{
    private const double MaxOffsetSeconds = 10;
    private const int CoarseRate = 6000;

    /// <summary>
    /// Compares two recordings after bringing them to the lower of their sample rates and lining them
    /// up, up to ten seconds apart. Files that already line up give the same numbers as <see cref="Measure"/>.
    /// </summary>
    public static WaveformStreamMeasurement Align(string fileA, string fileB, CancellationToken token = default)
    {
        int rateA, rateB;
        using (var a = new MonoReader(fileA, token)) rateA = a.Rate;
        using (var b = new MonoReader(fileB, token)) rateB = b.Rate;
        int rate = Math.Min(rateA, rateB);
        double offset = FindOffset(fileA, fileB, rate, token);
        // An offset that is only rounding would needlessly interpolate files that already match.
        if (Math.Abs(offset) * rate < 0.02) offset = 0;
        using var first = new ResampledReader(fileA, rate, Math.Max(0, -offset), token);
        using var second = new ResampledReader(fileB, rate, Math.Max(0, offset), token);
        return Measure(first, second) with { OffsetSeconds = offset, SampleRate = rate, Resampled = rateA != rateB };
    }

    /// <summary>How much later the same sound comes in the second file, in seconds. 0 when they do not match.</summary>
    private static double FindOffset(string fileA, string fileB, int rate, CancellationToken token)
    {
        int coarse = Math.Min(rate, CoarseRate);
        double sound = FirstSound(fileA, token);
        // Whole seconds, so both files are averaged from the same sample and equal files stay equal.
        // The second file gets a second of silence in front, as its sound may begin before "start" does.
        double start = Math.Floor(sound);
        double lead = Math.Min(start, MaxOffsetSeconds);
        const double window = 30;
        var a = ReadCoarse(fileA, coarse, start, window, token);
        float[] b = [.. new float[coarse], .. ReadCoarse(fileB, coarse, start - lead, window + lead + MaxOffsetSeconds, token)];
        int zero = (int)Math.Round(lead * coarse) + coarse;
        if (Best(a, b, zero, -zero, (int)(MaxOffsetSeconds * coarse), token) is not { } found) return 0;

        // The coarse rate is only good to a fraction of a millisecond, so look again at full rate.
        start = Math.Round(sound * rate) / rate;
        double near = Math.Round(Math.Max(0, start + found / coarse - 0.01) * rate) / rate;
        a = ReadPart(fileA, rate, start, 10, token);
        b = ReadPart(fileB, rate, near, 10.03, token);
        double shift = (near - start) * rate;
        int middle = (int)Math.Round(found / coarse * rate - shift), reach = rate / coarse * 2 + 2;
        return Best(a, b, 0, Math.Max(0, middle - reach), middle + reach, token) is { } fine ? (fine + shift) / rate : 0;
    }

    /// <summary>The lag, to a fraction of a sample, at which b (from zero + lag) looks most like a. Null when none does.</summary>
    private static double? Best(float[] a, float[] b, int zero, int from, int to, CancellationToken token)
    {
        to = Math.Min(to, b.Length - zero - 1);
        if (a.Length == 0 || to < from) return null;
        var products = Correlate(a, b, zero + from, to - from + 1, token);
        var energyA = Energy(a); var energyB = Energy(b);
        double Score(int i)
        {
            int at = zero + from + i, length = Math.Min(a.Length, b.Length - at);
            // A few leftover samples at the very end can match anything.
            if (length < a.Length / 4) return 0;
            double power = energyA[length] * (energyB[at + length] - energyB[at]);
            return power <= 1e-12 ? 0 : products[i] / Math.Sqrt(power);
        }
        int best = 0; double bestScore = 0;
        for (int i = 0; i < products.Length; i++)
        {
            // Inverted copies line up too. A repeating sound matches at many places: keep the smallest shift.
            double score = Math.Abs(Score(i));
            bool closer = Math.Abs(from + i) < Math.Abs(from + best);
            if (score > bestScore * 1.0001 || closer && score > bestScore * 0.9999) { best = i; bestScore = Math.Max(score, bestScore); }
        }
        if (bestScore < 0.3) return null;
        double fraction = 0;
        if (best > 0 && best < products.Length - 1)
        {
            double left = Math.Abs(Score(best - 1)), mid = Math.Abs(Score(best)), right = Math.Abs(Score(best + 1));
            double bend = left - 2 * mid + right;
            if (bend < 0) fraction = Math.Clamp((left - right) / (2 * bend), -0.5, 0.5);
        }
        return from + best + fraction;
    }

    private static double[] Energy(float[] samples)
    {
        var sum = new double[samples.Length + 1];
        for (int i = 0; i < samples.Length; i++) sum[i + 1] = sum[i] + (double)samples[i] * samples[i];
        return sum;
    }

    private static double[] Correlate(float[] a, float[] b, int from, int count, CancellationToken token)
    {
        var result = new double[count];
        if (count <= 64)
        {
            for (int lag = 0; lag < count; lag++)
            {
                token.ThrowIfCancellationRequested();
                int length = Math.Min(a.Length, b.Length - from - lag);
                double sum = 0;
                for (int i = 0; i < length; i++) sum += (double)a[i] * b[from + lag + i];
                result[lag] = sum;
            }
            return result;
        }
        int size = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)(a.Length + b.Length));
        // One transform for both: a in the real part, b in the imaginary part.
        var x = new Complex[size];
        for (int i = 0; i < b.Length; i++) x[i] = new(i < a.Length ? a[i] : 0, b[i]);
        for (int i = b.Length; i < a.Length; i++) x[i] = a[i];
        Transform(x);
        token.ThrowIfCancellationRequested();
        var product = new Complex[size];
        for (int k = 0; k < size; k++)
        {
            Complex p = x[k], q = Complex.Conjugate(x[(size - k) & (size - 1)]);
            Complex spectrumA = (p + q) / 2, spectrumB = (p - q) / new Complex(0, 2);
            // Conjugated, so the forward transform below also serves as the inverse.
            product[k] = Complex.Conjugate(Complex.Conjugate(spectrumA) * spectrumB);
        }
        Transform(product);
        for (int i = 0; i < count; i++) result[i] = product[from + i].Real / size;
        return result;
    }

    // NAudio's transform works in single precision with running twiddles, which drifts at this length.
    private static void Transform(Complex[] data)
    {
        int n = data.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (data[i], data[j]) = (data[j], data[i]);
        }
        var twiddles = new Complex[n / 2];
        for (int i = 0; i < twiddles.Length; i++) twiddles[i] = Complex.FromPolarCoordinates(1, -2 * Math.PI * i / n);
        for (int half = 1; half < n; half *= 2)
            for (int start = 0; start < n; start += half * 2)
                for (int k = 0; k < half; k++)
                {
                    Complex even = data[start + k], odd = data[start + k + half] * twiddles[k * (n / (half * 2))];
                    data[start + k] = even + odd;
                    data[start + k + half] = even - odd;
                }
    }

    private static double FirstSound(string file, CancellationToken token)
    {
        using var reader = new MonoReader(file, token);
        while (reader.TryRead(out double sample))
            if (Math.Abs(sample) > 0.003) return (double)(reader.FramesRead - 1) / reader.Rate;
        return 0;
    }

    /// <summary>Averages neighbouring samples: rough, but quick and the same for both files.</summary>
    private static float[] ReadCoarse(string file, int rate, double start, double seconds, CancellationToken token)
    {
        using var reader = new MonoReader(file, token);
        long skip = (long)Math.Round(start * reader.Rate);
        while (reader.FramesRead < skip && reader.TryRead(out _)) { }
        var samples = new List<float>((int)(seconds * rate) + 1);
        double sum = 0; int summed = 0;
        for (long i = 1; samples.Count < seconds * rate && reader.TryRead(out double value); i++)
        {
            sum += value; summed++;
            if (i * rate / reader.Rate <= samples.Count) continue;
            samples.Add((float)(sum / summed)); sum = 0; summed = 0;
        }
        return samples.ToArray();
    }

    private static float[] ReadPart(string file, int rate, double start, double seconds, CancellationToken token)
    {
        using var reader = new ResampledReader(file, rate, start, token);
        var samples = new List<float>((int)(seconds * rate));
        while (samples.Count < seconds * rate && reader.TryRead(out double value)) samples.Add((float)value);
        return samples.ToArray();
    }

    /// <summary>A mono stream at another rate and from any point in time, interpolated with a windowed sinc.</summary>
    private sealed class ResampledReader : ISampleSource, IDisposable
    {
        private const int Phases = 1024;
        private readonly MonoReader _reader;
        private readonly double _step;
        private readonly int _reach;
        private readonly double[]?[] _kernels = new double[]?[Phases + 1];
        private readonly double[] _recent;
        private double _position;
        private long _first, _read; // the frame numbers held: from _first up to _read
        private bool _ended;

        public ResampledReader(string file, int rate, double startSeconds, CancellationToken token)
        {
            _reader = new MonoReader(file, token);
            _step = (double)_reader.Rate / rate;
            _position = startSeconds * _reader.Rate;
            if (_step == 1 && Math.Abs(_position - Math.Round(_position)) < 0.02) _position = Math.Round(_position);
            _reach = (int)Math.Ceiling(24 * _step);
            _recent = new double[_reach * 2 + 8192];
        }

        public long FramesRead => _reader.FramesRead;
        public void Drain() => _reader.Drain();
        public void Dispose() => _reader.Dispose();

        public bool TryRead(out double value)
        {
            value = 0;
            long whole = (long)Math.Floor(_position);
            int phase = (int)Math.Round((_position - whole) * Phases);
            bool exact = _step == 1 && phase == 0;
            long need = whole + 1 + (exact ? 0 : _reach);
            while (_read < need && !_ended)
            {
                if (_read - _first == _recent.Length)
                {
                    int keep = _reach * 2;
                    Array.Copy(_recent, _recent.Length - keep, _recent, 0, keep);
                    _first = _read - keep;
                }
                if (_reader.TryRead(out double sample)) _recent[_read++ - _first] = sample;
                else _ended = true;
            }
            if (whole >= _read) return false;
            if (exact) value = _recent[whole - _first];
            else
            {
                var kernel = _kernels[phase] ??= Kernel(phase / (double)Phases);
                long from = whole - _reach + 1;
                int start = (int)Math.Max(0, _first - from), end = (int)Math.Min(kernel.Length, _read - from);
                int at = (int)(from - _first);
                for (int i = start; i < end; i++) value += _recent[at + i] * kernel[i];
            }
            _position += _step;
            return true;
        }

        private double[] Kernel(double fraction)
        {
            double cutoff = _step == 1 ? 1 : 0.95 / Math.Max(1, _step), sum = 0;
            var kernel = new double[_reach * 2];
            for (int i = 0; i < kernel.Length; i++)
            {
                double t = i - _reach + 1 - fraction, angle = Math.PI * t * cutoff;
                double window = Math.Max(0, 0.5 + 0.5 * Math.Cos(Math.PI * t / _reach));
                sum += kernel[i] = (Math.Abs(angle) < 1e-9 ? 1 : Math.Sin(angle) / angle) * window;
            }
            for (int i = 0; i < kernel.Length; i++) kernel[i] /= sum;
            return kernel;
        }
    }
}
