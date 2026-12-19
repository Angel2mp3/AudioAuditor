using System;
using System.Collections.Generic;
using AudioQualityChecker.Abstractions;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// The audio-visualizer DSP: captured samples in, 64 smoothed 0-1 band values out, plus the
    /// bar-colour rules every style shares.
    ///
    /// This is a straight extraction of the WPF build's inline pipeline in
    /// <c>Windows/Spectrogram.cs</c> (<c>Visualizer_Tick</c>, <c>GetBarColor</c>,
    /// <c>BoostVizColor</c>, <c>HsvToColor</c>, <c>VisualizerFFT</c>). Every constant is WPF's:
    /// the 2048-point transform, the Hann window, the 20 Hz-to-Nyquist logarithmic band split,
    /// the -60 dBFS floor over a 60 dB range, and the 0.7/0.15 attack/decay pair. Re-deriving any
    /// of them would put the two builds' visualizers visibly out of step for the same audio.
    ///
    /// WPF still runs its own copy — this file is additive, and that copy converges whenever
    /// <c>Spectrogram.cs</c> is next touched, the same arrangement <c>NpGlowMotion</c> has.
    ///
    /// One instance per surface. It owns its buffers because the caller runs at 60 Hz, where a
    /// fresh set of arrays per frame is roughly a megabyte a second of pure garbage.
    /// </summary>
    public sealed class VisualizerSpectrum
    {
        /// <summary>Transform size. Must stay a power of two.</summary>
        public const int FftSize = 2048;

        /// <summary>Number of frequency bands the styles draw.</summary>
        public const int BarCount = 64;

        private const double MinDb = -60;   // silence floor, dBFS
        private const double DbRange = 60;

        private readonly double[] _real = new double[FftSize];
        private readonly double[] _imag = new double[FftSize];
        private readonly double[] _mags = new double[FftSize / 2];
        private readonly double[] _bars = new double[BarCount];
        private readonly double[] _smoothed = new double[BarCount];
        private readonly VisualizerSpectrumTables _tables = new(FftSize);

        /// <summary>
        /// Smoothed band energies, 0-1, low frequency first. Owned by this instance and
        /// overwritten by every <see cref="Update"/> — read it, do not keep it.
        /// </summary>
        public IReadOnlyList<double> Bars => _smoothed;

        /// <summary>Drops the smoothing history, so the next frame starts from silence.</summary>
        public void Reset() => Array.Clear(_smoothed);

        /// <summary>
        /// Runs one frame: windows the most recent <see cref="FftSize"/> samples of
        /// <paramref name="samples"/>, transforms them, groups the magnitudes into
        /// <see cref="BarCount"/> logarithmic bands and folds the result into the smoothing state.
        /// </summary>
        /// <param name="samples">Capture buffer from the player's visualizer snapshot.</param>
        /// <param name="sampleCount">How much of <paramref name="samples"/> is live.</param>
        /// <param name="sampleRate">Capture rate; 44100 is assumed when it is not yet known.</param>
        /// <param name="capturedVolume">User volume the capture was taken at.</param>
        /// <param name="fullVolumeCompensation">
        /// The <c>VisualizerFullVolume</c> setting: divides out <paramref name="capturedVolume"/>
        /// so the bars keep their height when the user turns the music down.
        /// </param>
        public void Update(
            float[] samples,
            int sampleCount,
            int sampleRate,
            float capturedVolume,
            bool fullVolumeCompensation)
        {
            if (samples == null) throw new ArgumentNullException(nameof(samples));

            Array.Clear(_real);
            Array.Clear(_imag);

            // The newest FftSize samples, Hann-windowed.
            int offset = Math.Max(0, sampleCount - FftSize);
            int available = Math.Min(sampleCount, samples.Length);
            var window = _tables.Window;
            for (int i = 0; i < FftSize && (offset + i) < available; i++)
                _real[i] = samples[offset + i] * window[i];

            // Only inside the window: at 0 the capture is silent anyway, and at 1 there is
            // nothing to compensate for.
            if (fullVolumeCompensation && capturedVolume > 0.01f && capturedVolume < 1f)
            {
                double gain = 1.0 / capturedVolume;
                for (int i = 0; i < FftSize; i++)
                    _real[i] *= gain;
            }

            Fft(_real, _imag, _tables);

            int specLen = FftSize / 2;
            double halfN = FftSize / 2.0;
            for (int i = 0; i < specLen; i++)
            {
                double mag = Math.Sqrt(_real[i] * _real[i] + _imag[i] * _imag[i]) / halfN;
                _mags[i] = mag > 1e-10 ? 20.0 * Math.Log10(mag) : -100;
            }

            int sr = sampleRate > 0 ? sampleRate : 44100;
            var bands = _tables.Bands(sr, BarCount);

            for (int b = 0; b < BarCount; b++)
            {
                var (binLow, binHigh) = bands[b];

                double sum = 0;
                int count = 0;
                for (int i = binLow; i <= binHigh; i++) { sum += _mags[i]; count++; }
                _bars[b] = count > 0 ? sum / count : -100;
            }

            for (int b = 0; b < BarCount; b++)
                _bars[b] = Math.Clamp((_bars[b] - MinDb) / DbRange, 0, 1);

            // Fast attack, slow decay — a bar shoots up on a transient and falls back gently.
            for (int b = 0; b < BarCount; b++)
            {
                _smoothed[b] = _bars[b] > _smoothed[b]
                    ? _bars[b] * 0.7 + _smoothed[b] * 0.3
                    : _bars[b] * 0.15 + _smoothed[b] * 0.85;
            }
        }

        /// <summary>
        /// In-place radix-2 Cooley-Tukey transform. <paramref name="real"/> and
        /// <paramref name="imag"/> must be the same power-of-two length.
        /// </summary>
        public static void Fft(double[] real, double[] imag)
        {
            int n = real.Length;
            if (n == 0) return;
            int bits = (int)Math.Log2(n);

            for (int i = 0; i < n; i++)
            {
                int j = 0, v = i;
                for (int b = 0; b < bits; b++) { j = (j << 1) | (v & 1); v >>= 1; }
                if (j > i) { (real[i], real[j]) = (real[j], real[i]); (imag[i], imag[j]) = (imag[j], imag[i]); }
            }

            for (int size = 2; size <= n; size *= 2)
            {
                int half = size / 2;
                double step = -2.0 * Math.PI / size;
                for (int i = 0; i < n; i += size)
                    for (int j = 0; j < half; j++)
                    {
                        double a = step * j, cos = Math.Cos(a), sin = Math.Sin(a);
                        int ei = i + j, oi = i + j + half;
                        double tr = real[oi] * cos - imag[oi] * sin;
                        double ti = real[oi] * sin + imag[oi] * cos;
                        real[oi] = real[ei] - tr; imag[oi] = imag[ei] - ti;
                        real[ei] += tr; imag[ei] += ti;
                    }
            }
        }

        public static void Fft(double[] real, double[] imag, VisualizerSpectrumTables tables)
        {
            int n = real.Length;
            if (n == 0) return;
            int bits = (int)Math.Log2(n);

            for (int i = 0; i < n; i++)
            {
                int j = 0, v = i;
                for (int b = 0; b < bits; b++) { j = (j << 1) | (v & 1); v >>= 1; }
                if (j > i) { (real[i], real[j]) = (real[j], real[i]); (imag[i], imag[j]) = (imag[j], imag[i]); }
            }

            for (int size = 2; size <= n; size *= 2)
            {
                int half = size / 2;
                var (cos, sin) = tables.Twiddles(size);
                for (int i = 0; i < n; i += size)
                    for (int j = 0; j < half; j++)
                    {
                        int ei = i + j, oi = i + j + half;
                        double tr = real[oi] * cos[j] - imag[oi] * sin[j];
                        double ti = real[oi] * sin[j] + imag[oi] * cos[j];
                        real[oi] = real[ei] - tr; imag[oi] = imag[ei] - ti;
                        real[ei] += tr; imag[ei] += ti;
                    }
            }
        }
    }

    /// <summary>
    /// What the bars are painted with for one frame. Exactly one of the three sources applies,
    /// in the order the WPF build resolves them: album colours when Now Playing's ColorMatch is
    /// on, then the rainbow sweep, then the theme's three-stop gradient.
    /// </summary>
    /// <param name="Gradient">
    /// The playbar/visualizer gradient. Three stops are read; shorter lists are clamped.
    /// </param>
    /// <param name="Rainbow">The "Rainbow Bars" visualizer theme.</param>
    /// <param name="MatchPrimary">ColorMatch low-energy colour, already luminance-raised.</param>
    /// <param name="MatchSecondary">ColorMatch high-energy colour.</param>
    public readonly record struct VisualizerPalette(
        IReadOnlyList<AppColor> Gradient,
        bool Rainbow = false,
        AppColor? MatchPrimary = null,
        AppColor? MatchSecondary = null)
    {
        /// <summary>
        /// The colour for one bar. <paramref name="value"/> is that bar's 0-1 energy and
        /// <paramref name="timeSeconds"/> only moves the rainbow sweep.
        /// </summary>
        public AppColor BarColor(int barIndex, int barCount, double value, double timeSeconds)
        {
            if (MatchPrimary is { } prim)
            {
                // Saturate before brightening, or album colours come out washed-out grey.
                var c1 = Boost(prim, 60);
                var c2 = Boost(MatchSecondary ?? prim, 80);
                return Lerp(c1, c2, value) with { A = 255 };
            }

            if (Rainbow)
            {
                double hue = ((double)barIndex / Math.Max(1, barCount) + timeSeconds * 0.15 + value * 0.3) % 1.0;
                if (hue < 0) hue += 1.0;
                return FromHsv(hue * 360, 0.85 + value * 0.15, 0.5 + value * 0.5);
            }

            var stops = Gradient;
            if (stops == null || stops.Count == 0) return new AppColor(255, 0, 191, 255);

            AppColor Stop(int i) => stops[Math.Min(i, stops.Count - 1)];

            return value < 0.5
                ? Lerp(Stop(0), Stop(1), value / 0.5)
                : Lerp(Stop(1), Stop(2), (value - 0.5) / 0.5);
        }

        /// <summary>
        /// The colour for one fountain spark. Deliberately not <see cref="BarColor"/>: WPF tints
        /// a spark by where in the spectrum it came from rather than by how loud that band is
        /// now, and its rainbow variant is more saturated and dimmer so a cloud of sparks does
        /// not read as white. The spark's fade lands in the alpha.
        /// </summary>
        /// <param name="bandNorm">The spark's band as a 0-1 position across the spectrum.</param>
        /// <param name="alpha">The spark's 0-1 fade.</param>
        public AppColor FountainColor(double bandNorm, double alpha, double timeSeconds)
        {
            byte a = (byte)(Math.Clamp(alpha, 0, 1) * 255);

            if (MatchPrimary is not null)
                return BarColor(0, 1, bandNorm, timeSeconds) with { A = a };

            if (Rainbow)
            {
                double hue = (bandNorm + timeSeconds * 0.15) % 1.0;
                if (hue < 0) hue += 1.0;
                return FromHsv(hue * 360, 0.9, 0.6 + alpha * 0.4) with { A = a };
            }

            var stops = Gradient;
            if (stops == null || stops.Count == 0) return new AppColor(a, 0, 191, 255);

            AppColor Stop(int i) => stops[Math.Min(i, stops.Count - 1)];

            var c = bandNorm < 0.5
                ? Lerp(Stop(0), Stop(1), bandNorm / 0.5)
                : Lerp(Stop(1), Stop(2), (bandNorm - 0.5) / 0.5);

            return c with { A = a };
        }

        private static AppColor Lerp(AppColor from, AppColor to, double t) => new(
            (byte)(from.A + (to.A - from.A) * t),
            (byte)(from.R + (to.R - from.R) * t),
            (byte)(from.G + (to.G - from.G) * t),
            (byte)(from.B + (to.B - from.B) * t));

        /// <summary>
        /// Raises saturation and value so an album-matched colour reads as a colour rather than
        /// as grey. Near-neutral colours (saturation under 0.10) are left unsaturated — pushing
        /// those would invent a hue the artwork does not have.
        /// </summary>
        public static AppColor Boost(AppColor c, int brighten)
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double delta = max - min;
            double h = 0, s = max == 0 ? 0 : delta / max, v = max;

            if (delta > 0)
            {
                if (max == r) h = 60 * (((g - b) / delta) % 6);
                else if (max == g) h = 60 * ((b - r) / delta + 2);
                else h = 60 * ((r - g) / delta + 4);
                if (h < 0) h += 360;
            }

            if (s >= 0.10)
                s = Math.Max(s, 0.5);

            v = Math.Min(1.0, v + brighten / 255.0);

            return FromHsv(h, s, v);
        }

        /// <summary>Hue 0-360, saturation and value 0-1, to an opaque colour.</summary>
        public static AppColor FromHsv(double h, double s, double v)
        {
            h %= 360;
            if (h < 0) h += 360;
            double c = v * s;
            double x = c * (1 - Math.Abs((h / 60) % 2 - 1));
            double m = v - c;
            double r, g, b;

            if (h < 60) { r = c; g = x; b = 0; }
            else if (h < 120) { r = x; g = c; b = 0; }
            else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; }
            else if (h < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }

            return new AppColor(255, (byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
        }
    }
}
