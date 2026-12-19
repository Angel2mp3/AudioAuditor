namespace AudioQualityChecker.Services;

/// <summary>Immutable window coefficients and the current frequency bands for one renderer.</summary>
public sealed class VisualizerSpectrumTables
{
    private readonly double[] _window;
    private readonly bool _clampHighToLow;
    private (int Low, int High)[] _bands = [];
    private int _sampleRate;
    private TwiddleTable?[] _twiddles = [];

    public readonly record struct TwiddleTable(double[] Cos, double[] Sin);

    public VisualizerSpectrumTables(int fftSize, bool clampHighToLow = true)
    {
        _clampHighToLow = clampHighToLow;
        _window = new double[fftSize];
        for (int i = 0; i < fftSize; i++)
            _window[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (fftSize - 1)));
    }

    public ReadOnlySpan<double> Window => _window;

    public TwiddleTable Twiddles(int size)
    {
        int stage = (int)Math.Log2(size) - 1;
        if (_twiddles.Length <= stage) Array.Resize(ref _twiddles, stage + 1);
        if (_twiddles[stage] is not { } existing)
        {
            int count = size / 2;
            var cos = new double[count];
            var sin = new double[count];
            for (int i = 0; i < count; i++)
            {
                double angle = -2.0 * Math.PI * i / size;
                cos[i] = Math.Cos(angle); sin[i] = Math.Sin(angle);
            }
            _twiddles[stage] = existing = new TwiddleTable(cos, sin);
        }
        return existing;
    }

    public ReadOnlySpan<(int Low, int High)> Bands(int sampleRate, int bars)
    {
        if (_sampleRate == sampleRate && _bands.Length == bars) return _bands;

        int bins = _window.Length / 2;
        double logMin = Math.Log10(20);
        double logMax = Math.Log10(sampleRate / 2.0);
        var bands = new (int Low, int High)[bars];
        for (int b = 0; b < bars; b++)
        {
            double low = Math.Pow(10, logMin + (logMax - logMin) * b / bars);
            double high = Math.Pow(10, logMin + (logMax - logMin) * (b + 1) / bars);
            int binLow = Math.Clamp((int)(low / (sampleRate / 2.0) * bins), 0, bins - 1);
            int binHigh = Math.Clamp((int)(high / (sampleRate / 2.0) * bins), _clampHighToLow ? binLow : 0, bins - 1);
            bands[b] = (binLow, binHigh);
        }
        _sampleRate = sampleRate;
        _bands = bands;
        return bands;
    }
}
