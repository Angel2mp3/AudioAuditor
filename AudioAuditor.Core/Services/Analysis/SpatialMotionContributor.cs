using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services.Analysis;

/// <summary>
/// Detects "8D audio" from the left/right balance over time. An 8D mix moves the whole stereo
/// image around the listener in a slow, steady circle, so the level difference between the
/// channels swings back and forth with one dominant period (typically 3-20 s) for most of the
/// track. Ordinary mixes keep a stable balance; ping-pong delays and brief autopan effects move it
/// too fast, too irregularly or for too little of the track.
/// </summary>
internal sealed class SpatialMotionContributor : IFullFileAnalysisContributor
{
    internal const double HopSeconds = 0.1;
    /// <summary>Part of the scan-cache key while 8D detection is on; bump when thresholds change.</summary>
    internal const int Revision = 1;

    // Thresholds, calibrated with SpatialMotionTests.CalibrationTable on 55 ordinary stereo songs and
    // on 8D renders of real songs (10-20 s rotations). The renders scored repetition 0.99-1.00,
    // swing 14-15 dB and coverage 1.00. No ordinary song reached both repetition 0.45 and coverage
    // 0.6; the nearest were 0.57/0.15 and 0.26/0.70. Rhythmic panning in ordinary songs repeats
    // at 2-2.3 s, so rotations faster than 3 s are not searched.
    /// <summary>Shortest and longest rotation period searched, in seconds.</summary>
    internal const double MinPeriod = 3.0, MaxPeriod = 30.0;
    /// <summary>Autocorrelation at the period: 1 is a perfectly repeating circle.</summary>
    internal const double DetectedPeriodicity = 0.45, PossiblePeriodicity = 0.35;
    /// <summary>Balance swing either side of centre, in dB.</summary>
    internal const double DetectedSwingDb = 4.0, PossibleSwingDb = 4.0;
    /// <summary>Fraction of 10-second windows whose balance moves by at least <see cref="MovingWindowStdDb"/>.</summary>
    internal const double DetectedCoverage = 0.6, PossibleCoverage = 0.45;
    internal const double MovingWindowStdDb = 2.0;
    /// <summary>
    /// Balance correlation between neighbouring 0.1 s hops. A circling source moves smoothly, so this
    /// stays high; a fast ping-pong flips side between hops and would otherwise alias into a
    /// "period" at a multiple of its own.
    /// </summary>
    internal const double MinimumSmoothness = 0.6;
    /// <summary>Hops quieter than this (about -60 dBFS) carry no usable balance.</summary>
    private const double SilentPower = 1e-6;
    private const double MinimumSeconds = 30;

    private readonly int _hopFrames;
    private readonly float _alpha;
    private readonly CancellationToken _token;
    private readonly List<float> _balance = new();
    private double _sumL, _sumR;
    private int _count;
    private float _inL, _outL, _inR, _outR;

    public SpatialMotionContributor(int sampleRate, CancellationToken token = default)
    {
        _token = token;
        _hopFrames = Math.Max(1, (int)(sampleRate * HopSeconds));
        // One-pole high-pass near 200 Hz: bass is usually centred and would mask the motion above it.
        double rc = 1.0 / (2 * Math.PI * 200);
        _alpha = (float)(rc / (rc + 1.0 / sampleRate));
    }

    public void ProcessBlock(float[] buffer, float[] maxAbs, int frames, int channels)
    {
        if (channels != 2) return;
        for (int i = 0; i < frames; i++)
        {
            float l = buffer[2 * i], r = buffer[2 * i + 1];
            _outL = _alpha * (_outL + l - _inL); _inL = l;
            _outR = _alpha * (_outR + r - _inR); _inR = r;
            _sumL += _outL * _outL;
            _sumR += _outR * _outR;
            if (++_count < _hopFrames) continue;
            double powerL = _sumL / _count, powerR = _sumR / _count;
            _balance.Add(powerL + powerR < SilentPower ? float.NaN
                : (float)Math.Clamp(10 * Math.Log10((powerL + 1e-12) / (powerR + 1e-12)), -30, 30));
            _sumL = _sumR = 0;
            _count = 0;
        }
    }

    public void Complete(AudioFileInfo info) => info.SpatialMotion = Analyze(_balance, _token);

    internal static SpatialMotionResult Analyze(IReadOnlyList<float> balanceDb, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        int n = balanceDb.Count;
        int valid = balanceDb.Count(v => !float.IsNaN(v));
        if (valid * HopSeconds < MinimumSeconds)
            return new SpatialMotionResult { NotCheckedReason = "Too short (or too quiet) to judge a rotation; 30 seconds of audio are needed." };

        // Remove the static balance and slow drift with a 30-second centred moving average.
        int half = (int)(15 / HopSeconds);
        var prefix = new double[n + 1];
        var counts = new int[n + 1];
        for (int i = 0; i < n; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            bool ok = !float.IsNaN(balanceDb[i]);
            prefix[i + 1] = prefix[i] + (ok ? balanceDb[i] : 0);
            counts[i + 1] = counts[i] + (ok ? 1 : 0);
        }
        var x = new double[n];
        for (int i = 0; i < n; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (float.IsNaN(balanceDb[i])) continue;
            int from = Math.Max(0, i - half), to = Math.Min(n, i + half + 1);
            x[i] = balanceDb[i] - (prefix[to] - prefix[from]) / Math.Max(1, counts[to] - counts[from]);
        }

        double variance = x.Sum(v => v * v) / valid;
        double swing = Math.Sqrt(variance) * Math.Sqrt(2); // amplitude of an equivalent sine

        int minLag = (int)(MinPeriod / HopSeconds), maxLag = Math.Min((int)(MaxPeriod / HopSeconds), n / 3);
        double best = 0;
        int bestLag = 0;
        var r = new double[maxLag + 2];
        double Correlation(int lag)
        {
            double cross = 0, a = 0, b = 0;
            for (int i = 0; i + lag < n; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                cross += x[i] * x[i + lag];
                a += x[i] * x[i];
                b += x[i + lag] * x[i + lag];
            }
            return a > 0 && b > 0 ? cross / Math.Sqrt(a * b) : 0;
        }
        for (int lag = minLag - 1; lag <= maxLag + 1 && lag < n; lag++) r[lag] = Correlation(lag);
        bool smooth = Correlation(1) >= MinimumSmoothness;
        for (int lag = minLag; lag <= maxLag; lag++)
            if (r[lag] >= r[lag - 1] && r[lag] >= r[lag + 1] && r[lag] > best) { best = r[lag]; bestLag = lag; }

        int window = (int)(10 / HopSeconds), step = window / 2, windows = 0, moving = 0;
        for (int start = 0; start + window <= n; start += step)
        {
            token.ThrowIfCancellationRequested();
            double sum = 0, sumSq = 0;
            int count = 0;
            for (int i = start; i < start + window; i++)
            {
                if (float.IsNaN(balanceDb[i])) continue;
                sum += balanceDb[i]; sumSq += balanceDb[i] * balanceDb[i]; count++;
            }
            if (count < window / 2) continue;
            windows++;
            double mean = sum / count;
            if (Math.Sqrt(Math.Max(0, sumSq / count - mean * mean)) >= MovingWindowStdDb) moving++;
        }
        token.ThrowIfCancellationRequested();
        double coverage = windows == 0 ? 0 : (double)moving / windows;

        bool detected = smooth && best >= DetectedPeriodicity && swing >= DetectedSwingDb && coverage >= DetectedCoverage;
        bool possible = !detected && smooth && best >= PossiblePeriodicity && swing >= PossibleSwingDb && coverage >= PossibleCoverage;
        return new SpatialMotionResult
        {
            Detected = detected, Possible = possible,
            PeriodSeconds = bestLag > 0 ? Math.Round(bestLag * HopSeconds, 1) : 0,
            SwingDb = Math.Round(swing, 1), Periodicity = Math.Round(best, 2), Coverage = Math.Round(coverage, 2)
        };
    }
}
