using AudioQualityChecker.Services.Analysis;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Experimental AI detection using spectral/waveform analysis.
    /// Eight checks:
    ///   1. Ultrasonic energy excess (spectral rolloff extrapolation)
    ///   2. High-frequency stereo correlation
    ///   3. Spectral regularity (roughness + frame similarity)
    ///   4. Spectral centroid stability
    ///   5. Dynamic uniformity (RMS coefficient of variation)
    ///   6. Peak saturation / hard limiting artifact
    ///   7. Crest factor homogeneity (uniform dynamic compression)
    ///   8. Spectral grid peaks (deconvolution / upsampling artifact)
    ///
    /// Audio is sampled from three regions of the track rather than from the
    /// head, and every check spreads its frame budget across that buffer —
    /// see <see cref="FrameOffset"/> for why that matters.
    ///
    /// Checks 6-7 target obfuscation: deliberate hard-clipping or
    /// aggressive limiting applied to AI audio to destroy embedded
    /// watermarks. They are supporting-only flags (weight ≤0.20) and
    /// will never trigger Suspicious on their own.
    ///
    /// WARNING: This is heuristic-based and WILL produce false positives.
    /// It should only be enabled as an opt-in experimental feature.
    /// </summary>
    public static partial class ExperimentalAiDetector
    {
        private const int FftSize = 4096;
        private const int MaxFramesPerCheck = 30;

        // Three 10-second regions instead of 30 seconds from the head. Same decode budget, but an
        // intro is the least representative part of a track: measuring "does this vary" over one
        // sparse opening section is how a slow build-up reads as machine-uniform.
        private const int RegionSeconds = 10;
        private static readonly double[] RegionStarts = { 0.10, 0.50, 0.85 };

        public class ExperimentalResult
        {
            public bool Suspicious { get; set; }
            public double Confidence { get; set; }
            public List<string> Flags { get; set; } = new();
            public string Summary { get; set; } = "";

            /// <summary>
            /// True when the analysis threw rather than completing. Analyze() does not propagate
            /// the exception — callers rely on it returning — but a failed pass returned an empty
            /// result that was indistinguishable from "measured the file and found nothing", so
            /// the failure disappeared between the detector and the report.
            /// </summary>
            public bool Failed { get; set; }

            public string FailureReason { get; set; } = "";

            /// <summary>
            /// Every indicator's raw measurement, recorded whether or not it crossed its threshold.
            ///
            /// Only check 8 exposed its numbers, and the other seven surfaced solely as flag text
            /// when they fired — so there was no way to see where a threshold sits relative to real
            /// human recordings, and no way to move one on evidence rather than by guessing.
            /// <c>AiDetectionCalibration</c> writes these to CSV.
            /// </summary>
            public Dictionary<string, double> Measurements { get; set; } = new();
        }

        /// <summary>
        /// Runs experimental spectral AI detection on an audio file.
        /// Returns a result with confidence score and flags describing what was found.
        /// </summary>
        public static ExperimentalResult Analyze(string filePath) => Analyze(filePath, null);

        /// <param name="shared">
        /// Decoder already opened by <see cref="AudioAnalyzer.AnalyzeFile(string, IAnalysisSettings, CancellationToken)"/>,
        /// rewound and reused instead of opening a fourth one for this file. Null (the public
        /// overload, and every caller outside the analyzer) opens its own exactly as before.
        /// </param>
        internal static ExperimentalResult Analyze(string filePath, SharedAudioSource? shared, CancellationToken token = default)
        {
            var result = new ExperimentalResult();
            var flags = new List<(string flag, double weight)>();
            int primaryFlagCount = 0;   // checks 1-5; checks 6-7 are supporting-only

            try
            {
                using var lease = AudioLease.Open(filePath, shared, token);
                IDisposable disposable = lease.Reader;
                ISampleProvider samples = lease.Samples;
                WaveFormat waveFormat = lease.Format;

                int sampleRate = waveFormat.SampleRate;
                int channels = waveFormat.Channels;

                // Read interleaved samples from three regions of the track
                var (monoSamples, leftChannel, rightChannel) = ReadAnalysisChannels(disposable, samples, sampleRate, channels, token);
                if (monoSamples.Length < FftSize)
                    return result; // Too short to analyze

                double[][]? sharedSpectra = null;
                int available = monoSamples.Length / FftSize;
                if (available >= 5)
                {
                    int frames = Math.Min(available, MaxFramesPerCheck);
                    sharedSpectra = new double[frames][];
                    for (int frame = 0; frame < frames; frame++)
                    {
                        token.ThrowIfCancellationRequested();
                        sharedSpectra[frame] = ComputeMagnitudeSpectrum(monoSamples,
                            FrameOffset(frame, frames, monoSamples.Length, FftSize), FftSize);
                    }
                }

                // ── Check 1: Ultrasonic energy excess ──
                var ultraResult = CheckUltrasonicEnergy(monoSamples, sampleRate, result.Measurements, sharedSpectra, token);
                if (ultraResult.HasValue)
                    flags.Add(ultraResult.Value);

                // ── Check 2: HF stereo correlation (stereo files only) ──
                if (leftChannel != null && rightChannel != null)
                {
                    var stereoResult = CheckStereoCorrelation(
                        leftChannel, rightChannel, sampleRate, result.Measurements, token);
                    if (stereoResult.HasValue)
                        flags.Add(stereoResult.Value);
                }

                // ── Check 3: Spectral regularity ──
                var regularityResult = CheckSpectralRegularity(monoSamples, sampleRate, result.Measurements, sharedSpectra);
                if (regularityResult.HasValue)
                    flags.Add(regularityResult.Value);

                // ── Check 4: Spectral centroid stability ──
                var centroidResult = CheckSpectralCentroidStability(
                    monoSamples, sampleRate, result.Measurements, sharedSpectra);
                if (centroidResult.HasValue)
                    flags.Add(centroidResult.Value);

                // ── Check 5: Dynamic uniformity ──
                var dynamicsResult = CheckDynamicUniformity(monoSamples, sampleRate, result.Measurements, token);
                if (dynamicsResult.HasValue)
                    flags.Add(dynamicsResult.Value);

                // ── Check 8: Spectral grid peaks (deconvolution artifact) ──
                var gridResult = CheckSpectralGridPeaks(monoSamples, sampleRate, result.Measurements, token);
                if (gridResult.HasValue)
                    flags.Add(gridResult.Value);

                primaryFlagCount = flags.Count;

                // ── Check 6: Hard limiting / peak saturation artifact ──
                var limitResult = CheckHardLimitingArtifact(monoSamples, result.Measurements, token);
                if (limitResult.HasValue)
                    flags.Add(limitResult.Value);

                // ── Check 7: Crest factor homogeneity ──
                var crestResult = CheckCrestFactorHomogeneity(monoSamples, sampleRate, result.Measurements, token);
                if (crestResult.HasValue)
                    flags.Add(crestResult.Value);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                result.Failed = true;
                result.FailureReason = ex.Message;
                return result;
            }

            // Aggregate results
            if (flags.Count > 0)
            {
                double totalWeight = flags.Sum(f => f.weight);
                result.Confidence = Math.Min(totalWeight, 1.0);
                result.Flags = flags.Select(f => f.flag).ToList();

                // Require 2 flags or one very strong flag — and at least one PRIMARY flag
                // (checks 1-5). Checks 6-7 only describe aggressive limiting, which is the norm on
                // loudness-war human masters; letting the pair of them alone reach `flags.Count >= 2`
                // made those files suspicious on their own, which this class's contract rules out.
                if (primaryFlagCount > 0 && (flags.Count >= 2 || totalWeight >= 0.6))
                {
                    result.Suspicious = true;
                    result.Summary = string.Join(", ", result.Flags);
                }
            }

            return result;
        }


        // ══════════════════════════════════════════════════════════════
        //  DSP Helpers
        // ══════════════════════════════════════════════════════════════

        /// <summary>
        /// Reads <see cref="RegionSeconds"/> from each of <see cref="RegionStarts"/> and returns the
        /// regions concatenated as one interleaved buffer. Falls back to a plain sequential read
        /// when the track is too short to hold three distinct regions.
        /// </summary>
        private static float[] ReadRegions(IDisposable? disposable, ISampleProvider provider, int sampleRate, int channels)
            => ReadRegionSamples(disposable, provider, sampleRate, channels, default);

        private static (float[] Mono, float[]? Left, float[]? Right) ReadAnalysisChannels(
            IDisposable? disposable, ISampleProvider provider, int sampleRate, int channels, CancellationToken token)
        {
            float[] samples = ReadRegionSamples(disposable, provider, sampleRate, channels, token);
            if (channels == 1) return (samples, null, null);
            int frames = samples.Length / channels;
            var mono = new float[frames];
            var left = new float[frames];
            var right = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                left[i] = samples[i * channels];
                right[i] = samples[i * channels + 1];
                mono[i] = (left[i] + right[i]) * 0.5f;
            }
            return (mono, left, right);
        }

        private static float[] ReadRegionSamples(IDisposable? disposable, ISampleProvider provider, int sampleRate, int channels, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (channels < 1) throw new InvalidDataException("The recording has no audio channels.");
            long regionFrames = (long)sampleRate * RegionSeconds;
            var seekable = disposable as WaveStream;
            long totalFrames = seekable != null && seekable.WaveFormat.BlockAlign > 0
                ? seekable.Length / seekable.WaveFormat.BlockAlign
                : 0;

            // Short track, or a decoder that cannot seek and reports no length: one straight read
            // covering the same budget is the honest fallback.
            if (totalFrames < regionFrames * RegionStarts.Length)
                return ReadSequential(provider, checked((int)(regionFrames * RegionStarts.Length * channels)), token);

            var all = new float[checked((int)(regionFrames * RegionStarts.Length * channels))];
            int count = 0;
            foreach (double position in RegionStarts)
            {
                token.ThrowIfCancellationRequested();
                long startFrame = (long)(totalFrames * position);
                if (startFrame + regionFrames > totalFrames)
                    startFrame = totalFrames - regionFrames;
                if (startFrame < 0) startFrame = 0;

                seekable!.Position = startFrame * seekable.WaveFormat.BlockAlign;
                count += ReadSamples(provider, all, count, checked((int)(regionFrames * channels)), channels, token);
            }

            if (count != all.Length) Array.Resize(ref all, count);
            return all;
        }

        /// <summary>
        /// Downmixes an interleaved buffer to mono from the front L/R pair. Returns the input
        /// unchanged when already mono.
        ///
        /// Front pair only, not an average of every channel: folding a band-limited LFE and the
        /// surrounds into the sum would drag the spectral centroid down and add low-frequency
        /// energy that no check here is calibrated for.
        /// </summary>
        private static float[] ToMono(float[] interleaved, int channels)
        {
            if (channels <= 1) return interleaved;

            var mono = new float[interleaved.Length / channels];
            for (int i = 0; i < mono.Length; i++)
                mono[i] = (interleaved[i * channels] + interleaved[i * channels + 1]) * 0.5f;
            return mono;
        }

        private static float[] ReadSequential(ISampleProvider provider, int maxSamples, CancellationToken token)
        {
            var all = new float[maxSamples];
            int count = ReadSamples(provider, all, 0, maxSamples, provider.WaveFormat.Channels, token);
            if (count != all.Length) Array.Resize(ref all, count);
            return all;
        }

        private static int ReadSamples(ISampleProvider provider, float[] destination, int start, int limit, int channels, CancellationToken token)
        {
            int chunk = Math.Max(channels, 8192 - 8192 % channels);
            int total = 0;
            while (total < limit)
            {
                token.ThrowIfCancellationRequested();
                int toRead = Math.Min(chunk, limit - total);
                int read = provider.Read(destination, start + total, toRead);
                if (read <= 0) break;
                total += read;
            }
            return total;
        }

        private static double[]? ComputeAverageSpectrum(float[] mono, int fftSize, int maxFrames,
            double[][]? sharedSpectra = null, CancellationToken token = default)
        {
            int halfFft = fftSize / 2;
            int available = mono.Length / fftSize;
            if (available < 3) return null;

            int numFrames = Math.Min(available, maxFrames);
            var avgSpectrum = new double[halfFft];

            for (int frame = 0; frame < numFrames; frame++)
            {
                token.ThrowIfCancellationRequested();
                var mag = sharedSpectra?[frame]
                    ?? ComputeMagnitudeSpectrum(mono, FrameOffset(frame, numFrames, mono.Length, fftSize), fftSize);
                for (int i = 0; i < halfFft; i++)
                    avgSpectrum[i] += mag[i];
            }

            for (int i = 0; i < halfFft; i++)
                avgSpectrum[i] /= numFrames;

            return avgSpectrum;
        }

        /// <summary>
        /// Sample offset of frame <paramref name="frame"/> when <paramref name="numFrames"/> frames
        /// are spread evenly across the whole buffer.
        ///
        /// Every check here asks "how much does this track vary". Taking frames consecutively from
        /// offset 0 — which is what these checks used to do — answered that over the first ~3
        /// seconds and then generalised to the track, which is exactly how a sustained intro reads
        /// as machine-uniform. Spreading the same frame budget over the buffer measures the span
        /// the verdict actually claims to be about.
        /// </summary>
        private static int FrameOffset(int frame, int numFrames, int totalSamples, int frameSize)
        {
            long span = totalSamples - frameSize;
            if (span <= 0 || numFrames <= 1) return 0;
            return (int)(span * frame / (numFrames - 1));
        }

        private static readonly Lazy<double[]> MagnitudeHann = new(() => CreateMagnitudeWindow(FftSize));
        private static readonly Lazy<double[]> GridMagnitudeHann = new(() => CreateMagnitudeWindow(GridFftSize));

        private static double[] CreateMagnitudeWindow(int fftSize)
        {
            var window = new double[fftSize];
            for (int i = 0; i < fftSize; i++)
                window[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (fftSize - 1)));
            return window;
        }

        private static double[] ComputeMagnitudeSpectrum(float[] samples, int offset, int fftSize)
        {
            int halfFft = fftSize / 2;
            var fftBuffer = new NAudio.Dsp.Complex[fftSize];
            double[] coefficients = fftSize switch
            {
                FftSize => MagnitudeHann.Value,
                GridFftSize => GridMagnitudeHann.Value,
                _ => CreateMagnitudeWindow(fftSize)
            };

            // Apply Hann window and fill FFT buffer
            for (int i = 0; i < fftSize; i++)
            {
                double window = coefficients[i];
                fftBuffer[i].X = (float)(samples[offset + i] * window);
                fftBuffer[i].Y = 0;
            }

            // NAudio FFT (in-place, requires power-of-two)
            int m = (int)Math.Log2(fftSize);
            NAudio.Dsp.FastFourierTransform.FFT(true, m, fftBuffer);

            // Compute magnitude spectrum
            var mag = new double[halfFft];
            for (int i = 0; i < halfFft; i++)
            {
                double re = fftBuffer[i].X;
                double im = fftBuffer[i].Y;
                mag[i] = Math.Sqrt(re * re + im * im);
            }

            return mag;
        }

        private static double BandEnergy(double[] spectrum, int startBin, int endBin)
        {
            double sum = 0;
            endBin = Math.Min(endBin, spectrum.Length);
            for (int i = startBin; i < endBin; i++)
                sum += spectrum[i] * spectrum[i];
            return sum / Math.Max(1, endBin - startBin);
        }

        private static double PearsonCorrelation(double[] a, double[] b, int start, int end)
        {
            end = Math.Min(end, Math.Min(a.Length, b.Length));
            int n = end - start;
            if (n < 2) return double.NaN;

            double sumA = 0, sumB = 0, sumAB = 0, sumA2 = 0, sumB2 = 0;
            for (int i = start; i < end; i++)
            {
                sumA += a[i]; sumB += b[i];
                sumAB += a[i] * b[i];
                sumA2 += a[i] * a[i];
                sumB2 += b[i] * b[i];
            }

            double denomA = n * sumA2 - sumA * sumA;
            double denomB = n * sumB2 - sumB * sumB;
            if (denomA <= 0 || denomB <= 0) return double.NaN;

            return (n * sumAB - sumA * sumB) / Math.Sqrt(denomA * denomB);
        }

        private static double CosineSimilarity(double[] a, double[] b, int start, int end)
        {
            end = Math.Min(end, Math.Min(a.Length, b.Length));
            double dot = 0, magA = 0, magB = 0;
            for (int i = start; i < end; i++)
            {
                dot += a[i] * b[i];
                magA += a[i] * a[i];
                magB += b[i] * b[i];
            }
            if (magA < 1e-20 || magB < 1e-20) return double.NaN;
            return dot / (Math.Sqrt(magA) * Math.Sqrt(magB));
        }

        private static double ComputeSpectralRoughness(double[] spectrum, int length)
        {
            length = Math.Min(length, spectrum.Length);
            if (length < 3) return 0;

            // Roughness = std deviation of bin-to-bin differences
            var diffs = new double[length - 1];
            for (int i = 0; i < length - 1; i++)
                diffs[i] = spectrum[i + 1] - spectrum[i];

            double mean = diffs.Average();
            double variance = diffs.Sum(d => (d - mean) * (d - mean)) / diffs.Length;
            return Math.Sqrt(variance);
        }
    }
}
