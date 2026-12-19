using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace AudioQualityChecker.Services;

/// <summary>
/// Detects a lossy MDCT source hiding inside a lossless container, WITHOUT relying on a spectral
/// cutoff.
///
/// The cutoff check in <see cref="AudioAnalyzer"/> measures where the spectrum ends and how sharply
/// it stops. That catches lowpassed sources, which is nearly all of them, but an encoder run with
/// its lowpass disabled leaves content all the way to the top and passes the full-band gate.
///
/// This works on a different signal entirely. An MDCT codec quantises transform coefficients, and
/// quantisation sends many of them to (near) zero. Those zeros survive decoding: re-run the same
/// transform over the decoded PCM — same 2048-sample block, same window, same sample-exact
/// alignment — and the zeroed bins reappear as holes. Genuine lossless audio has no preferred
/// alignment, so its hole density is flat across every offset.
///
/// The statistic is therefore a RATIO, never an absolute count — real music is full of natural
/// spectral nulls, and a file that simply has a quiet top end would otherwise look guilty:
///
///     peakRatio = holeDensity(best offset) / median holeDensity(decoy offsets)
///
/// Because numerator and denominator use the same band, the same threshold and the same frame
/// count, the ratio is free of every per-file scale factor. Genuine files sit near 1.
///
/// MEASURED on this implementation (19 genuine CD-rip FLACs, and ffmpeg round-trips of six of them):
///
///     genuine lossless        1.001 - 1.085   (median 1.036)
///     ffmpeg AAC 320k         2.156 - 2.786   (median 2.471)   detected, 6/6
///     ffmpeg Vorbis q8        1.215 - 2.228   (median 1.550)   NOT reliably detected, 1/6
///     ffmpeg AAC 128k         not measured — cutoff 17.4 kHz, handled by the spectral rules
///
/// KNOWN BLIND SPOTS — this is not a universal transcode detector, and callers must not present it
/// as one:
///   • Vorbis is a near miss in practice. The window hypothesis is right (it wins the offset search
///     on Vorbis material) but q8 leaves too few zeroed coefficients to clear a safe threshold, so
///     most Vorbis transcodes read as genuine here. Do not claim Vorbis coverage.
///   • Apple CoreAudio AAC at 256/320k produces almost no quantisation structure and reads the same
///     as genuine. Not detectable.
///   • Opus is unmeasurable: CELT transforms at 48 kHz whatever you feed it, so a 44.1 kHz source is
///     resampled in and back out, and resampling destroys the sample-exact alignment this depends on.
///   • MP3 is not covered. Its hybrid polyphase+MDCT filterbank cannot be inverted with a plain
///     2048-sample MDCT, so MP3 zeros do not reappear here.
///   • Any resample, or any DSP that adds noise, after the lossy decode destroys the alignment.
///
/// So in practice this closes one specific hole: ffmpeg-family AAC at a bitrate high enough that the
/// spectrum has no cutoff to give it away. That is a real hole — those files read as fully genuine to
/// every other check in this app — but it is one hole, not the whole class.
///
/// High precision, low recall. A negative result means "found nothing", never "this is genuine".
/// </summary>
public static class MdctAlignmentDetector
{
    /// <summary>MDCT block length (2N). AAC/Vorbis long block.</summary>
    public const int BlockSize = 2048;

    /// <summary>MDCT hop / coefficient count (N). Also the number of distinct alignments.</summary>
    public const int HopSize = BlockSize / 2;

    /// <summary>Lowest frequency counted. Below this, coefficients are essentially never zeroed and only dilute the statistic.</summary>
    private const double BandLowHz = 8000.0;

    /// <summary>Minimum usable band width, in bins. Narrower than this and the density is too noisy to trust.</summary>
    private const int MinBandBins = 128;

    private const int Stage1Frames = 4;
    private const int Stage2Frames = 64;
    private const int Stage2Candidates = 8;
    private const int DecoyOffsets = 16;

    /// <summary>Offsets within this distance of a candidate are excluded from the decoy set — they leak signal into the denominator.</summary>
    private const int GuardBand = 8;

    /// <summary>
    /// Threshold below which a coefficient counts as a hole, expressed as a multiple of the
    /// measured 5th-percentile magnitude of the file's own high band.
    ///
    /// Deriving the floor from the data rather than from bit depth is what makes this work on both
    /// 16- and 24-bit files. A 16-bit export rounds the decoder's float output, so codec zeros come
    /// back as rounding noise near -96 dBFS rather than as exact zeros; a fixed absolute floor tuned
    /// for one bit depth is unreachable at the other.
    /// </summary>
    public const double DefaultHoleThresholdFactor = 2.0;

    /// <summary>
    /// Live value of the hole threshold factor. Exposed only so the CLI's mdct-scan can sweep it
    /// during calibration — it trades sensitivity against the genuine baseline, and the right value
    /// is the one that maximises the GAP between genuine and transcoded, which cannot be reasoned
    /// out from first principles. Normal analysis never touches it.
    /// </summary>
    public static double HoleThresholdFactor { get; set; } = DefaultHoleThresholdFactor;

    public sealed class Result
    {
        public required double PeakRatio { get; init; }
        public required string Hypothesis { get; init; }
        public required int BestOffset { get; init; }
        public required double BestDensity { get; init; }
        public required double MedianDensity { get; init; }
    }

    /// <summary>
    /// Measures the alignment peak ratio for one channel of decoded audio.
    /// </summary>
    /// <param name="mono">
    /// One channel of CONTIGUOUS decoded samples. Contiguity is not optional: offsets are absolute
    /// positions modulo <see cref="HopSize"/>, and a gap of unknown length destroys the alignment
    /// the whole statistic rests on.
    /// </param>
    /// <param name="sampleRate">Sample rate of <paramref name="mono"/>.</param>
    /// <param name="cutoffHz">Measured spectral cutoff, used as the top of the analysis band.</param>
    /// <returns>The stronger of the AAC and Vorbis readings, or null when the file cannot be measured.</returns>
    public static Result? Analyze(float[] mono, int sampleRate, int cutoffHz)
    {
        if (mono == null || sampleRate <= 0) return null;

        // Every stage needs a full block at the largest offset, plus room to spread its frames.
        int minimumSamples = BlockSize + HopSize + Stage2Frames * HopSize;
        if (mono.Length < minimumSamples) return null;

        double binHz = (double)sampleRate / BlockSize;
        int kLo = (int)Math.Ceiling(BandLowHz / binHz);
        double bandTopHz = Math.Min(cutoffHz > 0 ? cutoffHz : sampleRate / 2.0, sampleRate / 2.0 * 0.98);
        int kHi = (int)Math.Floor(bandTopHz / binHz);
        if (kHi > HopSize) kHi = HopSize;
        if (kHi - kLo < MinBandBins) return null;

        Result? best = null;
        foreach (var (name, window) in new[]
                 {
                     ("aac-kbd", KbdWindow()),
                     ("vorbis", VorbisWindow()),
                 })
        {
            var result = AnalyzeWithWindow(mono, window, name, kLo, kHi);
            if (result != null && (best == null || result.PeakRatio > best.PeakRatio))
                best = result;
        }

        return best;
    }

    private static Result? AnalyzeWithWindow(float[] mono, double[] window, string name, int kLo, int kHi)
    {
        var scratch = new Scratch();

        double threshold = EstimateHoleThreshold(mono, window, kLo, kHi, scratch);
        if (threshold <= 0) return null;

        int stage1Stride = FrameStride(mono.Length, Stage1Frames);
        int stage2Stride = FrameStride(mono.Length, Stage2Frames);
        if (stage1Stride <= 0 || stage2Stride <= 0) return null;

        // ── Stage 1: every alignment, few frames. Cheap and noisy; only used to shortlist. ──
        // A coarse stride over offsets would be cheaper still and completely wrong: alignment is
        // sample-exact, so stepping by anything > 1 steps over the peak.
        var coarse = new double[HopSize];
        for (int offset = 0; offset < HopSize; offset++)
            coarse[offset] = Density(mono, offset, stage1Stride, Stage1Frames, window, threshold, kLo, kHi, scratch);

        var candidates = TopOffsets(coarse, Stage2Candidates);
        if (candidates.Length == 0) return null;

        // ── Stage 2: shortlist and decoys, both at the full frame count. ──
        // Numerator and denominator MUST be measured the same way. Taking the denominator from the
        // stage-1 densities instead would compare a 64-frame measurement against 4-frame ones and
        // bake the difference in sampling noise straight into the ratio.
        double bestDensity = -1;
        int bestOffset = -1;
        foreach (int offset in candidates)
        {
            double d = Density(mono, offset, stage2Stride, Stage2Frames, window, threshold, kLo, kHi, scratch);
            if (d > bestDensity) { bestDensity = d; bestOffset = offset; }
        }

        if (bestOffset < 0 || bestDensity < 0) return null;

        var decoys = DecoyOffsetsFor(bestOffset, candidates);
        var decoyDensities = new List<double>(decoys.Count);
        foreach (int offset in decoys)
        {
            double d = Density(mono, offset, stage2Stride, Stage2Frames, window, threshold, kLo, kHi, scratch);
            if (d >= 0) decoyDensities.Add(d);
        }

        if (decoyDensities.Count < 4) return null;

        decoyDensities.Sort();
        double median = decoyDensities[decoyDensities.Count / 2];

        // A file with no holes anywhere at any offset has nothing to measure. Reporting a ratio off
        // a near-zero denominator would manufacture a huge number out of rounding noise.
        if (median < 1e-4) return null;

        return new Result
        {
            PeakRatio = bestDensity / median,
            Hypothesis = name,
            BestOffset = bestOffset,
            BestDensity = bestDensity,
            MedianDensity = median,
        };
    }

    /// <summary>
    /// Frame spacing that spreads <paramref name="frames"/> blocks across the whole excerpt.
    /// Always a multiple of <see cref="HopSize"/> — anything else would move each frame into a
    /// different alignment class and smear the very peak we are looking for.
    /// </summary>
    private static int FrameStride(int length, int frames)
    {
        int span = length - BlockSize - HopSize;
        if (span <= 0 || frames <= 1) return HopSize;
        int stride = (span / (frames - 1)) / HopSize * HopSize;
        return stride < HopSize ? HopSize : stride;
    }

    /// <summary>
    /// Hole threshold for the whole file: twice the 5th-percentile high-band magnitude, sampled at
    /// arbitrary alignments.
    ///
    /// The absolute value barely matters — it cancels in the ratio — but it must land in the regime
    /// where quantised-to-zero bins fall below and real content does not, and that level depends on
    /// bit depth and programme level. Measuring it beats hard-coding it.
    /// </summary>
    private static double EstimateHoleThreshold(float[] mono, double[] window, int kLo, int kHi, Scratch scratch)
    {
        const int ProbeOffsets = 16;
        const int ProbeFrames = 8;

        int stride = FrameStride(mono.Length, ProbeFrames);
        var magnitudes = new List<double>(ProbeOffsets * ProbeFrames * (kHi - kLo));

        for (int p = 0; p < ProbeOffsets; p++)
        {
            int offset = p * (HopSize / ProbeOffsets);
            for (int f = 0; f < ProbeFrames; f++)
            {
                int start = offset + f * stride;
                if (start + BlockSize > mono.Length) break;
                Transform(mono, start, window, scratch);
                for (int k = kLo; k < kHi; k++)
                    magnitudes.Add(Math.Abs(scratch.Coefficients[k]));
            }
        }

        if (magnitudes.Count < 64) return 0;

        magnitudes.Sort();
        double percentile5 = magnitudes[(int)(magnitudes.Count * 0.05)];
        return percentile5 * HoleThresholdFactor;
    }

    /// <summary>
    /// Fraction of high-band coefficients below the hole threshold, averaged over the frames at one
    /// alignment. Returns -1 when no frame carried enough high-band energy to judge.
    /// </summary>
    private static double Density(
        float[] mono, int offset, int stride, int frames,
        double[] window, double threshold, int kLo, int kHi, Scratch scratch)
    {
        long holes = 0;
        long counted = 0;

        for (int f = 0; f < frames; f++)
        {
            int start = offset + f * stride;
            if (start + BlockSize > mono.Length) break;

            Transform(mono, start, window, scratch);

            // Silent and HF-empty frames are all holes at every alignment. Counting them drags the
            // peak and the decoys towards each other and buries the signal.
            double sumSq = 0;
            for (int k = kLo; k < kHi; k++)
            {
                double c = scratch.Coefficients[k];
                sumSq += c * c;
            }
            double rms = Math.Sqrt(sumSq / (kHi - kLo));
            if (rms <= threshold) continue;

            for (int k = kLo; k < kHi; k++)
            {
                if (Math.Abs(scratch.Coefficients[k]) < threshold) holes++;
                counted++;
            }
        }

        return counted == 0 ? -1 : (double)holes / counted;
    }

    private static int[] TopOffsets(double[] densities, int count)
    {
        var order = new int[densities.Length];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        Array.Sort(order, (a, b) => densities[b].CompareTo(densities[a]));

        var picked = new List<int>(count);
        foreach (int offset in order)
        {
            if (densities[offset] < 0) continue;
            picked.Add(offset);
            if (picked.Count >= count) break;
        }
        return picked.ToArray();
    }

    /// <summary>
    /// Offsets spread evenly across the alignment space, skipping anything within
    /// <see cref="GuardBand"/> of a shortlisted candidate. A decoy sitting next to the true
    /// alignment picks up part of the peak and inflates the denominator, which would hide a real
    /// detection rather than cause a false one — but it still has to go.
    /// </summary>
    private static List<int> DecoyOffsetsFor(int bestOffset, int[] candidates)
    {
        var decoys = new List<int>(DecoyOffsets);
        int step = HopSize / DecoyOffsets;

        for (int i = 0; i < DecoyOffsets; i++)
        {
            int offset = (bestOffset + HopSize / 2 + i * step) % HopSize;
            bool tooClose = Distance(offset, bestOffset) <= GuardBand;
            foreach (int candidate in candidates)
                if (Distance(offset, candidate) <= GuardBand) { tooClose = true; break; }
            if (!tooClose) decoys.Add(offset);
        }

        return decoys;
    }

    /// <summary>Circular distance between two alignments.</summary>
    private static int Distance(int a, int b)
    {
        int d = Math.Abs(a - b);
        return Math.Min(d, HopSize - d);
    }

    // ═══════════════════════════════════════════════════════
    //  MDCT
    // ═══════════════════════════════════════════════════════

    /// <summary>
    /// Windowed MDCT of the 2048 samples at <paramref name="start"/>, into
    /// <c>scratch.Coefficients</c>.
    ///
    /// Computed as a pre-twiddle, one 2048-point complex FFT, and a post-twiddle:
    ///
    ///   X[k] = Re{ e^(-i·(pi/N)·n0·(k+1/2)) · SUM_n ( x[n]·e^(-i·pi·n/(2N)) )·e^(-i·2pi·nk/(2N)) }
    ///
    /// with N = 1024, 2N = 2048, n0 = 1/2 + N/2. That is four times the arithmetic of the optimal
    /// N/2-point formulation and it reuses <see cref="AudioAnalyzer.FFT"/> verbatim, which is worth
    /// far more here than the speed: the folded formulations are a nest of off-by-one index games
    /// that fail silently, producing a plausible-looking ratio computed from nothing.
    /// See MdctAlignmentDetectorTests for the brute-force check that pins this.
    /// </summary>
    internal static void Transform(float[] mono, int start, double[] window, Scratch scratch)
    {
        var (preCos, preSin) = PreTwiddle();
        var (postCos, postSin) = PostTwiddle();

        double[] real = scratch.Real;
        double[] imag = scratch.Imag;

        for (int n = 0; n < BlockSize; n++)
        {
            double x = mono[start + n] * window[n];
            real[n] = x * preCos[n];
            imag[n] = x * preSin[n];
        }

        AudioAnalyzer.FFT(real, imag);

        for (int k = 0; k < HopSize; k++)
            scratch.Coefficients[k] = real[k] * postCos[k] - imag[k] * postSin[k];
    }

    internal sealed class Scratch
    {
        public readonly double[] Real = new double[BlockSize];
        public readonly double[] Imag = new double[BlockSize];
        public readonly double[] Coefficients = new double[HopSize];
    }

    private static (double[] cos, double[] sin)? _preTwiddle;
    private static (double[] cos, double[] sin)? _postTwiddle;

    private static (double[] cos, double[] sin) PreTwiddle()
    {
        return _preTwiddle ??= Build();

        static (double[], double[]) Build()
        {
            var cos = new double[BlockSize];
            var sin = new double[BlockSize];
            for (int n = 0; n < BlockSize; n++)
            {
                double a = -Math.PI * n / BlockSize;
                cos[n] = Math.Cos(a);
                sin[n] = Math.Sin(a);
            }
            return (cos, sin);
        }
    }

    private static (double[] cos, double[] sin) PostTwiddle()
    {
        return _postTwiddle ??= Build();

        static (double[], double[]) Build()
        {
            var cos = new double[HopSize];
            var sin = new double[HopSize];
            double n0 = 0.5 + HopSize / 2.0;
            for (int k = 0; k < HopSize; k++)
            {
                double a = -(Math.PI / HopSize) * n0 * (k + 0.5);
                cos[k] = Math.Cos(a);
                sin[k] = Math.Sin(a);
            }
            return (cos, sin);
        }
    }

    // ═══════════════════════════════════════════════════════
    //  Windows
    // ═══════════════════════════════════════════════════════

    private static readonly ConcurrentDictionary<string, double[]> _windowCache = new();

    /// <summary>Kaiser-Bessel-derived window, alpha = 4 — the AAC long block ffmpeg-family encoders use.</summary>
    internal static double[] KbdWindow() => _windowCache.GetOrAdd("kbd4", static _ => BuildKbd(4.0));

    /// <summary>Vorbis window: sin(pi/2 · sin^2(pi/n · (i + 1/2))).</summary>
    internal static double[] VorbisWindow() => _windowCache.GetOrAdd("vorbis", static _ =>
    {
        var w = new double[BlockSize];
        for (int n = 0; n < BlockSize; n++)
        {
            double s = Math.Sin(Math.PI / BlockSize * (n + 0.5));
            w[n] = Math.Sin(Math.PI / 2.0 * s * s);
        }
        return w;
    });

    private static double[] BuildKbd(double alpha)
    {
        int half = BlockSize / 2;
        var kaiser = new double[half + 1];
        double denominator = BesselI0(Math.PI * alpha);
        for (int j = 0; j <= half; j++)
        {
            double r = 2.0 * j / half - 1.0;
            kaiser[j] = BesselI0(Math.PI * alpha * Math.Sqrt(Math.Max(0.0, 1.0 - r * r))) / denominator;
        }

        double total = 0;
        for (int j = 0; j <= half; j++) total += kaiser[j];

        var w = new double[BlockSize];
        double running = 0;
        for (int n = 0; n < half; n++)
        {
            running += kaiser[n];
            w[n] = Math.Sqrt(running / total);
            w[BlockSize - 1 - n] = w[n];
        }
        return w;
    }

    /// <summary>Modified Bessel function of the first kind, order 0: sum over k of ((x/2)^k / k!)^2.</summary>
    private static double BesselI0(double x)
    {
        double sum = 1.0;
        double term = 1.0;
        for (int i = 1; i < 64; i++)
        {
            term *= x / (2.0 * i);
            double squared = term * term;
            sum += squared;
            if (squared < sum * 1e-17) break;
        }
        return sum;
    }
}
