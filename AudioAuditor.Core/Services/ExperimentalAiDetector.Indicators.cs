using System;
using System.Collections.Generic;
using System.Linq;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// The eight acoustic indicators themselves, split out of <c>ExperimentalAiDetector.cs</c> so
    /// that file holds the orchestration and the DSP primitives rather than all three concerns at
    /// once. Pure move: thresholds, weights, and flag text are unchanged, and
    /// <c>AiDetectionDspTests</c> pins them.
    ///
    /// Checks 1-5 and 8 are primary; 6 and 7 are supporting only, because aggressive limiting is
    /// the norm on loudness-war human masters and must never accuse a file on its own.
    /// </summary>
    public static partial class ExperimentalAiDetector
    {
        // ══════════════════════════════════════════════════════════════
        //  Check 1: Ultrasonic Energy Excess
        //  Extrapolates natural rolloff from 8-16kHz bands and checks
        //  if energy above 16kHz exceeds what's expected. AI generators
        //  often leave excess ultrasonic energy from their synthesis.
        // ══════════════════════════════════════════════════════════════

        private static (string flag, double weight)? CheckUltrasonicEnergy(
            float[] mono, int sampleRate, IDictionary<string, double>? measured = null,
            double[][]? sharedSpectra = null, CancellationToken token = default)
        {
            if (sampleRate < 40000) return null; // Need at least ~40kHz SR to analyze ultrasonic

            int halfFft = FftSize / 2;
            double binHz = (double)sampleRate / FftSize;

            // Frequency band boundaries in bins
            int bin8k = (int)(8000 / binHz);
            int bin12k = (int)(12000 / binHz);
            int bin16k = (int)(16000 / binHz);
            int binNyquist = halfFft - 1;

            if (bin16k >= binNyquist - 2) return null; // Not enough resolution above 16kHz

            // Compute average spectrum across multiple frames
            var avgSpectrum = ComputeAverageSpectrum(mono, FftSize, MaxFramesPerCheck, sharedSpectra, token);
            if (avgSpectrum == null) return null;

            // Measure energy in bands
            double energy8to12 = BandEnergy(avgSpectrum, bin8k, bin12k);
            double energy12to16 = BandEnergy(avgSpectrum, bin12k, bin16k);
            double energyAbove16 = BandEnergy(avgSpectrum, bin16k, binNyquist);

            if (energy8to12 < 1e-10 || energy12to16 < 1e-10) return null; // Too quiet

            // Extrapolate expected rolloff: if energy drops from 8-12k to 12-16k,
            // continue that rate above 16kHz
            double rolloffRate = energy12to16 / energy8to12;
            double expectedAbove16 = energy12to16 * rolloffRate;

            if (expectedAbove16 < 1e-12) expectedAbove16 = 1e-12;
            double excess = energyAbove16 / expectedAbove16;

            measured?.TryAdd("ultrasonicExcess", excess);

            // Threshold: excess > 3.0 suggests unnatural ultrasonic content
            if (excess > 3.0)
            {
                double weight = Math.Min((excess - 3.0) / 7.0, 0.4) + 0.15;
                return ($"Ultrasonic excess ({excess:F1}x)", weight);
            }

            return null;
        }

        // ══════════════════════════════════════════════════════════════
        //  Check 2: High-Frequency Stereo Correlation
        //  AI generators often produce nearly identical L/R content
        //  in the high-frequency band (>4kHz). Natural recordings have
        //  lower correlation due to room acoustics and mic placement.
        //  Threshold: correlation > 0.96 in HF band is suspicious.
        // ══════════════════════════════════════════════════════════════

        private static (string flag, double weight)? CheckStereoCorrelation(
            float[] left, float[] right, int sampleRate, IDictionary<string, double>? measured = null, CancellationToken token = default)
        {
            if (left.Length < FftSize || right.Length < FftSize) return null;

            // Simple windowed cross-correlation in HF band
            // We'll use FFT-based approach: compute magnitude spectra for both channels
            // and correlate them in the HF region
            int halfFft = FftSize / 2;
            double binHz = (double)sampleRate / FftSize;
            int bin4k = (int)(4000 / binHz);

            int numFrames = Math.Min(left.Length / FftSize, 20); // Up to 20 frames
            if (numFrames < 3) return null;

            var correlations = new List<double>();

            for (int frame = 0; frame < numFrames; frame++)
            {
                token.ThrowIfCancellationRequested();
                int offset = FrameOffset(frame, numFrames, Math.Min(left.Length, right.Length), FftSize);
                if (offset + FftSize > left.Length || offset + FftSize > right.Length) break;

                var leftMag = ComputeMagnitudeSpectrum(left, offset, FftSize);
                var rightMag = ComputeMagnitudeSpectrum(right, offset, FftSize);

                // Correlate HF region only (above 4kHz)
                double corr = PearsonCorrelation(leftMag, rightMag, bin4k, halfFft);
                if (!double.IsNaN(corr))
                    correlations.Add(corr);
            }

            if (correlations.Count < 3) return null;

            double avgCorrelation = correlations.Average();

            measured?.TryAdd("hfStereoCorrelation", avgCorrelation);

            // Very high HF stereo correlation is suspicious
            if (avgCorrelation > 0.96)
            {
                double weight = Math.Min((avgCorrelation - 0.96) / 0.04, 1.0) * 0.35 + 0.1;
                return ($"HF stereo correlation ({avgCorrelation:F3})", weight);
            }

            return null;
        }

        // ══════════════════════════════════════════════════════════════
        //  Check 3: Spectral Regularity
        //  AI-generated audio tends to have very smooth, regular spectra
        //  with high similarity between frames. Natural audio has more
        //  variation (spectral roughness) and more diverse frames.
        //  Requires BOTH low roughness AND high similarity to flag.
        //  Frames are spread across the sampled regions, so the similarity
        //  term compares parts of the track that are seconds apart rather
        //  than adjacent windows — the question is whether verse and chorus
        //  look alike, not whether 93 ms of audio resembles the next 93 ms.
        // ══════════════════════════════════════════════════════════════

        private static (string flag, double weight)? CheckSpectralRegularity(
            float[] mono, int sampleRate, IDictionary<string, double>? measured = null, double[][]? sharedSpectra = null)
        {
            if (mono.Length < FftSize * 5) return null; // Need at least 5 frames

            int halfFft = FftSize / 2;
            int numFrames = Math.Min(mono.Length / FftSize, 30);
            if (numFrames < 5) return null;

            var allSpectra = sharedSpectra ?? new double[numFrames][];
            var roughnessValues = new List<double>();

            for (int frame = 0; frame < numFrames; frame++)
            {
                int offset = FrameOffset(frame, numFrames, mono.Length, FftSize);
                if (offset + FftSize > mono.Length) break;

                var mag = allSpectra[frame] ?? ComputeMagnitudeSpectrum(mono, offset, FftSize);
                allSpectra[frame] = mag;

                // Spectral roughness: std deviation of differences between adjacent bins
                double roughness = ComputeSpectralRoughness(mag, halfFft);
                roughnessValues.Add(roughness);
            }

            if (roughnessValues.Count < 5) return null;

            double avgRoughness = roughnessValues.Average();

            // Frame-to-frame cosine similarity
            var similarities = new List<double>();
            for (int i = 1; i < numFrames; i++)
            {
                if (allSpectra[i] == null || allSpectra[i - 1] == null) continue;
                double sim = CosineSimilarity(allSpectra[i - 1], allSpectra[i], 0, halfFft);
                if (!double.IsNaN(sim))
                    similarities.Add(sim);
            }

            if (similarities.Count < 3) return null;

            double avgSimilarity = similarities.Average();

            // Both must be suspicious: very smooth spectrum AND very similar frames
            bool lowRoughness = avgRoughness < 0.02;
            bool highSimilarity = avgSimilarity > 0.985;

            measured?.TryAdd("spectralRoughness", avgRoughness);
            measured?.TryAdd("spectralSimilarity", avgSimilarity);

            if (lowRoughness && highSimilarity)
            {
                double weight = 0.3;
                if (avgSimilarity > 0.995) weight += 0.1;
                if (avgRoughness < 0.01) weight += 0.1;
                return ($"Spectral regularity (rough={avgRoughness:F4}, sim={avgSimilarity:F4})", weight);
            }

            return null;
        }

        // ══════════════════════════════════════════════════════════════
        //  Check 4: Spectral Centroid Stability
        //  The spectral centroid (weighted mean frequency) naturally
        //  shifts across sections in real music (verse/chorus, dynamics,
        //  instrument changes). AI generators tend to produce a
        //  suspiciously stable centroid throughout the track.
        //  Threshold: coefficient of variation < 0.02 over 10+ frames.
        // ══════════════════════════════════════════════════════════════

        private static (string flag, double weight)? CheckSpectralCentroidStability(
            float[] mono, int sampleRate, IDictionary<string, double>? measured = null, double[][]? sharedSpectra = null)
        {
            if (mono.Length < FftSize * 10) return null;

            int halfFft = FftSize / 2;
            int numFrames = Math.Min(mono.Length / FftSize, 30);
            if (numFrames < 10) return null;

            double binHz = (double)sampleRate / FftSize;
            var centroids = new List<double>();

            for (int frame = 0; frame < numFrames; frame++)
            {
                int offset = FrameOffset(frame, numFrames, mono.Length, FftSize);
                if (offset + FftSize > mono.Length) break;

                var mag = sharedSpectra?[frame] ?? ComputeMagnitudeSpectrum(mono, offset, FftSize);

                // Weighted mean frequency (spectral centroid)
                double weightedSum = 0, totalWeight = 0;
                for (int i = 1; i < halfFft; i++)
                {
                    double power = mag[i] * mag[i];
                    weightedSum += i * binHz * power;
                    totalWeight += power;
                }

                if (totalWeight > 1e-10)
                    centroids.Add(weightedSum / totalWeight);
            }

            if (centroids.Count < 10) return null;

            double mean = centroids.Average();
            if (mean < 200) return null; // Near-silent or sub-bass only

            double variance = centroids.Sum(c => (c - mean) * (c - mean)) / centroids.Count;
            double cv = Math.Sqrt(variance) / mean;

            measured?.TryAdd("centroidCv", cv);

            // Very stable centroid (CV < 0.02) is suspicious for real music
            if (cv < 0.02)
            {
                double weight = Math.Min((0.02 - cv) / 0.02, 1.0) * 0.15 + 0.1;
                return ($"Centroid stability (CV={cv:F4})", weight);
            }

            return null;
        }

        // ══════════════════════════════════════════════════════════════
        //  Check 5: Dynamic Uniformity
        //  Natural music has loudness variation across sections (intro,
        //  verse, chorus, breakdown, etc.). AI generators often produce
        //  audio with unnaturally uniform RMS across the whole track.
        //  Uses ~500ms frames; coefficient of variation < 0.04 is
        //  suspicious. Low weight — mainly a supporting indicator.
        // ══════════════════════════════════════════════════════════════

        private static (string flag, double weight)? CheckDynamicUniformity(
            float[] mono, int sampleRate, IDictionary<string, double>? measured = null, CancellationToken token = default)
        {
            int frameSize = sampleRate / 2; // ~500ms per frame
            if (mono.Length < frameSize * 8) return null; // Require at least 4 seconds

            int numFrames = Math.Min(mono.Length / frameSize, 20);
            if (numFrames < 8) return null;

            var rmsValues = new List<double>();
            for (int frame = 0; frame < numFrames; frame++)
            {
                token.ThrowIfCancellationRequested();
                int offset = FrameOffset(frame, numFrames, mono.Length, frameSize);
                if (offset + frameSize > mono.Length) break;

                double sumSq = 0;
                for (int i = 0; i < frameSize; i++)
                    sumSq += mono[offset + i] * (double)mono[offset + i];

                double rms = Math.Sqrt(sumSq / frameSize);
                if (rms > 1e-5)
                    rmsValues.Add(rms);
            }

            if (rmsValues.Count < 8) return null;

            double mean = rmsValues.Average();
            if (mean < 5e-4) return null; // Too quiet overall

            double variance = rmsValues.Sum(r => (r - mean) * (r - mean)) / rmsValues.Count;
            double cv = Math.Sqrt(variance) / mean;

            measured?.TryAdd("dynamicsCv", cv);

            // Natural music typically has CV > 0.08 from section-to-section dynamics
            // Very low CV (< 0.04) suggests unnaturally flat dynamics
            if (cv < 0.04)
            {
                double weight = Math.Min((0.04 - cv) / 0.04, 1.0) * 0.15 + 0.1;
                return ($"Dynamic uniformity (CV={cv:F4})", weight);
            }

            return null;
        }

        // ══════════════════════════════════════════════════════════════
        //  Check 6: Hard Limiting / Peak Saturation Artifact
        //  When AI audio is deliberately hard-clipped or limited to
        //  destroy embedded watermarks that live in loud transients,
        //  it leaves a characteristic "ceiling saturation" — a disproportionate
        //  fraction of samples at or very near ±1.0.
        //  Professional mastering limiters target -0.1 to -0.3 dBFS
        //  (keeping true ceiling samples <0.1%); >0.5% suggests hard
        //  clipping intervention.
        //  NOTE: Supporting flag only — never triggers Suspicious alone.
        //  Natural false positives: heavily clipped rock records (Death
        //  Magnetic-style mastering), distortion effects, overdriven sources.
        // ══════════════════════════════════════════════════════════════

        private static (string flag, double weight)? CheckHardLimitingArtifact(
            float[] mono, IDictionary<string, double>? measured = null, CancellationToken token = default)
        {
            if (mono.Length < 2205) return null;

            int ceilingSamples = 0;
            for (int i = 0; i < mono.Length; i++)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                if (Math.Abs(mono[i]) >= 0.9990f)
                    ceilingSamples++;
            }

            double ceilingRatio = (double)ceilingSamples / mono.Length;

            measured?.TryAdd("ceilingRatio", ceilingRatio);

            // Professional limiters prevent true ceiling saturation.
            // >0.5% of samples at ±1.0 suggests hard clipping.
            if (ceilingRatio > 0.005)
            {
                double weight = Math.Min((ceilingRatio - 0.005) / 0.045, 1.0) * 0.12 + 0.08;
                return ($"Peak saturation ({ceilingRatio:P1} at ceiling)", weight);
            }

            return null;
        }

        // ══════════════════════════════════════════════════════════════
        //  Check 7: Crest Factor Homogeneity
        //  When AI audio is uniformly compressed or limited to suppress
        //  peaks (and any embedded dynamic watermarks), the short-term
        //  crest factor (peak/RMS per 20ms window) becomes suspiciously
        //  uniform. Real music has high crest factor variation: loud
        //  transients, quiet passages, and section changes all produce
        //  widely varying ratios. Aggressively limited audio has every
        //  window at nearly the same peak-to-RMS ratio.
        //  Threshold: CV < 0.08 AND mean CF < 8 dB (both required).
        //  NOTE: Supporting flag only. Distorted/EDM genres can trigger
        //  this legitimately — always check in combination with other flags.
        // ══════════════════════════════════════════════════════════════

        private static (string flag, double weight)? CheckCrestFactorHomogeneity(
            float[] mono, int sampleRate, IDictionary<string, double>? measured = null, CancellationToken token = default)
        {
            int windowSize = sampleRate * 20 / 1000; // ~20ms windows
            if (windowSize < 2) windowSize = 2;
            if (mono.Length < windowSize * 20) return null;

            int numWindows = Math.Min(mono.Length / windowSize, 100);
            var crestFactors = new List<double>();

            for (int w = 0; w < numWindows; w++)
            {
                token.ThrowIfCancellationRequested();
                int offset = FrameOffset(w, numWindows, mono.Length, windowSize);
                float peak = 0;
                double sumSq = 0;

                for (int i = 0; i < windowSize; i++)
                {
                    float s = Math.Abs(mono[offset + i]);
                    if (s > peak) peak = s;
                    sumSq += s * s;
                }

                double rms = Math.Sqrt(sumSq / windowSize);
                if (rms < 1e-6 || peak < 0.01f) continue; // Skip silent windows

                crestFactors.Add(peak / rms);
            }

            if (crestFactors.Count < 20) return null;

            double mean = crestFactors.Average();
            double variance = crestFactors.Sum(c => (c - mean) * (c - mean)) / crestFactors.Count;
            double cv = Math.Sqrt(variance) / mean;
            double meanCfDb = 20.0 * Math.Log10(Math.Max(mean, 1e-10));

            // Linear equivalent of 8 dB: 10^(8/20) ≈ 2.512
            // Combined requirement: low variation AND low absolute crest factor.
            // Either alone is common in normal audio; together they suggest
            // uniform aggressive limiting rather than natural dynamics.
            measured?.TryAdd("crestCv", cv);
            measured?.TryAdd("crestMeanDb", meanCfDb);

            const double limit8dB = 2.511886;
            if (cv < 0.08 && mean < limit8dB)
            {
                double weight = Math.Min((0.08 - cv) / 0.08, 1.0) * 0.12 + 0.08;
                return ($"Crest factor homogeneity (CF={meanCfDb:F1}dB, CV={cv:F3})", weight);
            }

            return null;
        }

        // ══════════════════════════════════════════════════════════════
        //  Check 8: Spectral Grid Peaks (deconvolution artifact)
        //
        //  Transposed-convolution / upsampling stacks leave narrow spectral
        //  ridges at an architecture-fixed spacing — the audio equivalent of
        //  the checkerboard artifact in generated images (Afchar et al.,
        //  ISMIR 2025, arXiv:2506.19108, validated on Suno and Udio).
        //
        //  This asks a different question from check 1. Check 1 asks "is
        //  there too much energy above 16 kHz", which is unanswerable on
        //  lossy files because the encoder's lowpass removed the evidence.
        //  This asks "are there evenly spaced ridges", which lives in the
        //  mid band that survives encoding.
        //
        //  KNOWN CONFOUND: musical harmonics are also evenly spaced. The
        //  discriminator is that harmonics move with the melody and smear
        //  out of a spectrum averaged across the whole track, while a
        //  generator artifact sits at a fixed frequency and survives
        //  averaging. Sustained single-key drones are therefore the
        //  realistic false positive, which is why this stays inside the
        //  0.5-capped spectral tier and cannot accuse a file on its own.
        // ══════════════════════════════════════════════════════════════

        private const int GridFftSize = 16384;      // ~2.7 Hz/bin at 44.1 kHz
        private const int GridMaxFrames = 120;      // spread across the whole buffer
        private const double GridBandBottomHz = 500.0;
        private const double GridBandTopHz = 16000.0;
        private const double GridContinuumRadiusHz = 60.0;  // median filter half-width
        private const double GridPeakProminenceDb = 4.0;
        private const int GridMinPeaks = 6;
        private const double GridMinSpacingHz = 20.0;
        private const double GridMaxSpacingHz = 2000.0;

        // Calibrated against a 6-file labeled set (3 Suno-family, 3 human), each lossless input also
        // measured as a 320 kbps transcode so the codec could not be doing the separating:
        //   AI   0.227 – 0.301
        //   human 0.094 – 0.146  (FLAC and MP3 within 0.02 of each other)
        // Threshold sits in that gap, 30 % above the highest human value. Six files is a smoke
        // test, not a validation set — re-run AiDetectionCalibration before moving this.
        private const double GridPeriodicityThreshold = 0.19;

        internal readonly record struct GridPeakMeasurement(
            double Periodicity,   // 0–1, strongest normalised autocorrelation of the residual
            double SpacingHz,     // median gap between ridges
            int PeakCount);       // residual peaks clearing the prominence floor

        /// <summary>
        /// Measures evenly spaced narrow ridges in an averaged magnitude spectrum. Pure function of
        /// its inputs — bin width is derived from <paramref name="spectrum"/>.Length, so any FFT
        /// size works and the behaviour can be pinned with synthetic spectra.
        /// </summary>
        internal static GridPeakMeasurement MeasureSpectralGridPeaks(double[] spectrum, int sampleRate, CancellationToken token = default)
        {
            var none = new GridPeakMeasurement(0, 0, 0);
            int specLen = spectrum.Length;
            if (specLen < 512 || sampleRate <= 0) return none;

            double binHz = (double)sampleRate / (2 * specLen);

            // Stop below the codec's lowpass. A brick wall is an enormous step in the residual and
            // would manufacture periodicity out of an encoder artifact — the single most likely
            // false positive in this check, so the band ends well short of it.
            int cutoffHz = AudioAnalyzer.FindCutoffFrequency(spectrum, sampleRate, out _);
            double topHz = cutoffHz > 0 ? Math.Min(GridBandTopHz, cutoffHz * 0.95) : GridBandTopHz;

            int lo = (int)(GridBandBottomHz / binHz);
            int hi = (int)Math.Min(topHz / binHz, specLen - 1);
            int n = hi - lo;
            if (n < 256) return none;

            var db = new double[n];
            for (int i = 0; i < n; i++)
                db[i] = 20.0 * Math.Log10(Math.Max(spectrum[lo + i], 1e-12));

            // Residual against a median continuum. Median, not mean: it follows the spectral
            // envelope without being dragged up by the very peaks we are trying to isolate.
            int radius = Math.Max(3, (int)(GridContinuumRadiusHz / binHz));
            var residual = new double[n];
            var window = new double[radius * 2 + 1];
            for (int i = 0; i < n; i++)
            {
                if ((i & 31) == 0) token.ThrowIfCancellationRequested();
                int start = Math.Max(0, i - radius);
                int end = Math.Min(n - 1, i + radius);
                int count = end - start + 1;
                Array.Copy(db, start, window, 0, count);
                Array.Sort(window, 0, count);
                residual[i] = db[i] - window[count / 2];
            }

            // Peak pick: local maxima clearing the prominence floor.
            var peakBins = new List<int>();
            for (int i = 1; i < n - 1; i++)
            {
                if (residual[i] >= GridPeakProminenceDb
                    && residual[i] >= residual[i - 1]
                    && residual[i] > residual[i + 1])
                {
                    peakBins.Add(i);
                }
            }

            // A ridge landing on fs/4, fs/8 or fs/16 is not measured here. The paper calls that grid
            // out, but on the calibration set it fired on half the human files too: with dozens of
            // ridges in band, one landing near a given frequency is chance, not architecture.
            if (peakBins.Count < 2)
                return new GridPeakMeasurement(0, 0, peakBins.Count);

            // Periodicity via autocorrelation of the mean-removed residual. Cheaper and far more
            // testable than fitting a grid to the peak list, and it answers the same question:
            // does the residual repeat at a fixed spacing.
            double mean = 0;
            for (int i = 0; i < n; i++) mean += residual[i];
            mean /= n;
            for (int i = 0; i < n; i++) residual[i] -= mean;

            int lagMin = Math.Max(2, (int)(GridMinSpacingHz / binHz));
            int lagMax = Math.Min(n / 3, (int)(GridMaxSpacingHz / binHz));
            if (lagMax <= lagMin) return none;

            double bestR = 0;
            for (int lag = lagMin; lag <= lagMax; lag++)
            {
                token.ThrowIfCancellationRequested();
                double dot = 0, energyA = 0, energyB = 0;
                for (int i = 0; i + lag < n; i++)
                {
                    double a = residual[i];
                    double b = residual[i + lag];
                    dot += a * b;
                    energyA += a * a;
                    energyB += b * b;
                }

                double denom = Math.Sqrt(energyA * energyB);
                if (denom < 1e-12) continue;

                // Pearson-style per lag rather than dividing by total energy: the biased form
                // decays with lag and would systematically hide wide ridge spacings.
                double r = dot / denom;
                if (r > bestR) bestR = r;
            }

            // Spacing comes from the peak positions, not from the winning lag. A comb correlates
            // just as well at every multiple of its spacing, and when the true spacing is not a
            // whole number of bins the integer lag that wins is usually a harmonic of it — a
            // 200 Hz grid reported as 2000 Hz. The median gap between ridges is the direct
            // measurement and shrugs off a few spurious peaks.
            var gaps = new double[peakBins.Count - 1];
            for (int i = 1; i < peakBins.Count; i++)
                gaps[i - 1] = (peakBins[i] - peakBins[i - 1]) * binHz;
            Array.Sort(gaps);

            return new GridPeakMeasurement(bestR, gaps[gaps.Length / 2], peakBins.Count);
        }

        /// <summary>
        /// Runs the grid-peak measurement over a file and returns the raw numbers whether or not
        /// they clear the threshold. Threshold calibration needs to see the values that did *not*
        /// fire, which the flag list by definition never shows.
        /// </summary>
        internal static GridPeakMeasurement MeasureFileGridPeaks(string filePath)
        {
            var (disposable, samples, waveFormat) = AudioAnalyzer.OpenAudioFile(filePath);
            using var _ = disposable;

            int channels = waveFormat.Channels;
            float[] raw = ReadRegions(disposable, samples, waveFormat.SampleRate, channels);
            float[] mono = ToMono(raw, channels);
            if (mono.Length < GridFftSize * 3) return default;

            var avgSpectrum = ComputeAverageSpectrum(mono, GridFftSize, GridMaxFrames);
            return avgSpectrum == null
                ? default
                : MeasureSpectralGridPeaks(avgSpectrum, waveFormat.SampleRate);
        }

        private static (string flag, double weight)? CheckSpectralGridPeaks(
            float[] mono, int sampleRate, IDictionary<string, double>? measured = null, CancellationToken token = default)
        {
            if (mono.Length < GridFftSize * 3) return null;

            var avgSpectrum = ComputeAverageSpectrum(mono, GridFftSize, GridMaxFrames, token: token);
            if (avgSpectrum == null) return null;

            var m = MeasureSpectralGridPeaks(avgSpectrum, sampleRate, token);
            measured?.TryAdd("gridPeriodicity", m.Periodicity);
            measured?.TryAdd("gridSpacingHz", m.SpacingHz);
            measured?.TryAdd("gridPeakCount", m.PeakCount);

            if (m.Periodicity <= GridPeriodicityThreshold || m.PeakCount < GridMinPeaks)
                return null;

            // Scaled so the measured AI range (r ≈ 0.23–0.30) lands around 0.25–0.39. This is the
            // strongest single signal in the tier, but the tier's 0.5 cap still means one flag on
            // its own cannot push the combined verdict past "No" — check 8 corroborates, it does
            // not accuse.
            double weight = 0.20 + Math.Min((m.Periodicity - GridPeriodicityThreshold) / 0.15, 1.0) * 0.25;
            string flag = $"Spectral grid peaks (Δf={m.SpacingHz:F0} Hz, {m.PeakCount} peaks, r={m.Periodicity:F2})";

            return (flag, Math.Min(weight, 0.45));
        }
    }
}
