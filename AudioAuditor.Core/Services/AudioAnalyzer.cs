using AudioQualityChecker.Services.Analysis;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AudioQualityChecker.Abstractions;
using AudioQualityChecker.Models;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NAudio.Vorbis;
using TagLib;

namespace AudioQualityChecker.Services
{
    public static partial class AudioAnalyzer
    {
        internal const int FftSize = 4096;
        internal const int AnalysisSegments = 100;
        internal const float ClippingThreshold = 0.9999f;

        /// <summary>Set to true to enable BPM detection. Defaults to false for performance.</summary>
        public static bool EnableBpmDetection { get; set; } = false;
        public static bool EnableExperimentalAi { get; set; }
        public static bool EnableSilenceDetection { get; set; }
        public static bool EnableFakeStereoDetection { get; set; } = true;
        public static bool EnableDynamicRange { get; set; }
        public static bool EnableTruePeak { get; set; }
        public static bool EnableLufs { get; set; }
        public static bool EnableClippingDetection { get; set; } = true;
        public static bool EnableMqaDetection { get; set; } = true;
        public static bool EnableBitDepthAnalysis { get; set; } = true;
        /// <summary>Off by default: it needs FFmpeg and decodes each eligible file a second time.</summary>
        public static bool EnableHdcdDetection { get; set; }
        /// <summary>Off by default: it needs the whole recording decoded, like DR and LUFS.</summary>
        public static bool Enable8DDetection { get; set; }
        /// <summary>
        /// Opt-in MDCT frame-alignment check. Off by default: it costs about a second per file and
        /// only earns that on a library someone actually suspects.
        /// </summary>
        public static bool EnableMdctAlignmentCheck { get; set; }
        public static bool EnableDefaultAiDetection { get; set; }
        public static AiDetectionMode DefaultAiDetectionMode { get; set; } = AiDetectionMode.Standard;

        // Silence detection fine-tuning (defaults mirror ThemeManager initial values)
        public static bool SilenceMinGapEnabled { get; set; }
        public static double SilenceMinGapSeconds { get; set; } = 0.5;
        public static bool SilenceSkipEdgesEnabled { get; set; }
        public static double SilenceSkipEdgeSeconds { get; set; } = 5.0;

        // Forces the full-file audio pass even when all per-feature detectors are disabled
        public static bool AlwaysFullAnalysis { get; set; }

        /// <summary>When set, RunFullFilePass cooperatively pauses at safe checkpoints.</summary>
        public static System.Threading.ManualResetEventSlim? PauseEvent { get; set; }

        internal static void WaitIfPaused(CancellationToken ct)
        {
            var pauseEvent = PauseEvent;
            while (pauseEvent != null && !pauseEvent.Wait(0))
            {
                Thread.Sleep(10);
                ct.ThrowIfCancellationRequested();
                pauseEvent = PauseEvent;
            }
            ct.ThrowIfCancellationRequested();
        }

        // Frequency cutoff allow-listing: skip quality downgrade for files above threshold
        public static bool FrequencyCutoffAllowEnabled { get; set; }
        public static int FrequencyCutoffAllowHz { get; set; } = 19600;
        public static bool FlagHiResUpsamplingAsFake { get; set; } = true;

        public static IAnalysisSettings ActiveSettings { get; set; } = new StaticAnalysisSettings();

        private sealed class StaticAnalysisSettings : IAnalysisSettings
        {
            public bool EnableBpmDetection => AudioAnalyzer.EnableBpmDetection;
            public bool EnableExperimentalAi => AudioAnalyzer.EnableExperimentalAi;
            public bool EnableSilenceDetection => AudioAnalyzer.EnableSilenceDetection;
            public bool EnableFakeStereoDetection => AudioAnalyzer.EnableFakeStereoDetection;
            public bool EnableDynamicRange => AudioAnalyzer.EnableDynamicRange;
            public bool EnableTruePeak => AudioAnalyzer.EnableTruePeak;
            public bool EnableLufs => AudioAnalyzer.EnableLufs;
            public bool EnableClippingDetection => AudioAnalyzer.EnableClippingDetection;
            public bool EnableMqaDetection => AudioAnalyzer.EnableMqaDetection;
            public bool EnableBitDepthAnalysis => AudioAnalyzer.EnableBitDepthAnalysis;
            public bool EnableHdcdDetection => AudioAnalyzer.EnableHdcdDetection;
            public bool Enable8DDetection => AudioAnalyzer.Enable8DDetection;
            public bool EnableDefaultAiDetection => AudioAnalyzer.EnableDefaultAiDetection;
            public AiDetectionMode AiDetectionMode => AudioAnalyzer.DefaultAiDetectionMode;
            public bool AlwaysFullAnalysis => AudioAnalyzer.AlwaysFullAnalysis;
            public bool FrequencyCutoffAllowEnabled => AudioAnalyzer.FrequencyCutoffAllowEnabled;
            public int FrequencyCutoffAllowHz => AudioAnalyzer.FrequencyCutoffAllowHz;
            public bool FlagHiResUpsamplingAsFake => AudioAnalyzer.FlagHiResUpsamplingAsFake;
            public bool EnableMdctAlignmentCheck => AudioAnalyzer.EnableMdctAlignmentCheck;
            public SilenceSettings Silence => new(
                AudioAnalyzer.SilenceMinGapEnabled,
                AudioAnalyzer.SilenceMinGapSeconds,
                AudioAnalyzer.SilenceSkipEdgesEnabled,
                AudioAnalyzer.SilenceSkipEdgeSeconds);
        }

        public static AudioFileInfo AnalyzeFile(string filePath, CancellationToken ct = default)
        {
            return AnalyzeFile(filePath, ActiveSettings, ct);
        }

        public static AudioFileInfo AnalyzeFile(string filePath, IAnalysisSettings settings, CancellationToken ct = default)
            => AnalyzeFile(filePath, settings, ct, deferLocalNeuralChecks: false);

        public static AudioFileInfo AnalyzeFile(string filePath, IAnalysisSettings settings, CancellationToken ct,
            bool deferLocalNeuralChecks)
        {
            ct.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(settings);
            var trueHdSelection = TrueHdAudio.IsRaw(filePath) || TrueHdAudio.IsContainer(filePath)
                ? TrueHdAudio.GetSelection(filePath) : null;
            using var trueHdScope = TrueHdAudio.BeginFileScope(filePath, trueHdSelection);
            using var decodedCopy = DecodedCopyScope.Begin(filePath);
            var analysisSettings = AnalysisSettingsSnapshot.From(settings);

            var info = new AudioFileInfo
            {
                AudioDefects = analysisSettings.EnableAudioDefects ? new AudioDefectResult
                {
                    Status = AudioDefectStatus.Unavailable, Sensitivity = analysisSettings.AudioDefectSensitivity,
                    Details = "A complete decoded waveform was not available for defect scanning."
                } : null,
                // Each check clears its own mark when it finishes.
                ClippingNotChecked = true, SilenceNotChecked = true, FakeStereoNotChecked = true, MqaNotChecked = true,
                TrueHdSelection = trueHdSelection,
                FilePath = filePath,
                FileName = Path.GetFileName(filePath),
                Extension = Path.GetExtension(filePath).ToLowerInvariant(),
                FolderPath = Path.GetDirectoryName(filePath) ?? ""
            };

            TagLib.File? sharedTagFile = null;
            // Opened lazily right before the first pass that decodes audio, so files that fail
            // metadata or never reach the spectral pass do not pay for a decoder open.
            SharedAudioSource? sharedAudio = null;
            AudioLease? initialAudio = null;
            try
            {
                ReadHeader(filePath, info, ct, ref sharedTagFile);
                TrueHdAudio.PopulateInfo(filePath, info, ct);
                bool sequential;
                bool sequentialOptimized;
                bool mqaScanned;
                MqaDetector.MqaResult? capturedMqa;
                using (MeasurePhase("sequential"))
                    sequential = SequentialFileAnalysis.TryRun(info, analysisSettings, ct, out sequentialOptimized,
                        out mqaScanned, out capturedMqa, sharedTagFile);
                if (!sequential && analysisSettings.EnableBpmDetection)
                {
                    try
                    {
                        using var phase = MeasurePhase("bpm");
                        info.TempoAnalysis = BpmAnalysisService.Analyze(filePath, info.DurationSeconds, ct);
                        if (info.Bpm <= 0 && info.DetectedBpm is { } detected) info.Bpm = (int)Math.Round(detected);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }

                // ── Spectral analysis via NAudio ──
                if (!sequential)
                {
                    try
                    {
                        using (MeasurePhase("decoder-open"))
                        {
                            try
                            {
                                // At smaller spacings the spectral pass reads consecutive windows.
                                // Keep the existing buffered reader when there is no read-ahead to discard.
                                if (info.Extension is ".flac" or ".fla" && info.BitsPerSample == 16
                                    && info.DurationSeconds * info.SampleRate * 0.90 > (AnalysisSegments + 1) * FftSize
                                    && !analysisSettings.EnableMdctAlignmentCheck && SharedAudioSource.Enabled)
                                {
                                    try
                                    {
                                        var windows = new FlacWindowStream(filePath, ct);
                                        initialAudio = AudioLease.Own(windows, new NAudio.Wave.SampleProviders.WaveToSampleProvider(windows), windows.WaveFormat);
                                    }
                                    catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or InvalidDataException) { }
                                }
                                if (initialAudio == null) sharedAudio = SharedAudioSource.OpenForAnalysis(filePath, ct, out initialAudio);
                            }
                            catch (OperationCanceledException) { throw; }
                            catch { /* Preserve the spectral pass's fresh-open retry after an initial failure. */ }
                        }
                        var initial = initialAudio;
                        initialAudio = null; // The spectral pass takes ownership before its first checkpoint.
                        using var phase = MeasurePhase("spectral");
                        AnalyzeSpectralContent(filePath, info, analysisSettings, ct, sharedAudio, initial);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch
                    {
                        info.Status = AudioStatus.Unknown;

                        // Say which of the two it is. "Cannot decode audio data" reads like the file is
                        // damaged, when for these formats it only means no decoder ships for them —
                        // tags, duration and renaming all still work. Installing ffmpeg is the fix, so
                        // the message says so rather than leaving it looking permanent.
                        // On Windows the Matroska containers are excluded from the set above because
                        // Media Foundation opens them — but only when it also has a codec for what is
                        // *inside*, which it does not for Vorbis or Opus without Web Media Extensions.
                        // That lands here as "Cannot decode audio data", which reads like a damaged
                        // file rather than a missing codec, so give them the ffmpeg wording too.
                        bool matroskaWithoutFfmpeg = info.Extension is ".mka" or ".webm"
                                                  && !FfmpegDecoder.IsAvailable;

                        if (info.CodecProfile == AudioCodecProfile.MpegH || SupportedFormats.NoDecoderExists.Contains(info.Extension))
                            info.ErrorMessage = info.CodecProfile == AudioCodecProfile.MpegH
                                ? "MPEG-H 3D Audio can be identified but not decoded (metadata only)"
                                : $"{info.Extension.TrimStart('.').ToUpperInvariant()} can be identified but not decoded (metadata only)";
                        else if (OptimFrog.IsOptimFrogExtension(info.Extension))
                            info.ErrorMessage = OptimFrog.IsAvailable
                                ? "OptimFROG could not decode this file"
                                : "OptimFROG is not installed — install it from losslessaudio.org to decode this file (metadata only)";
                        else if (info.CodecProfile == AudioCodecProfile.XheAac)
                            info.ErrorMessage = "No decoder on this system handles this xHE-AAC stream (metadata only). Windows 11 22H2 or newer decodes xHE-AAC fully; FFmpeg's support is partial.";
                        else if (SupportedFormats.AnalysisUnsupportedExtensions.Contains(info.Extension) || matroskaWithoutFfmpeg)
                            info.ErrorMessage = $"No {info.Extension.TrimStart('.').ToUpperInvariant()} decoder available — install ffmpeg for full format support (metadata only)";
                        else if (info.SampleRate > 0)
                            info.ErrorMessage = "The audio could not be decoded for spectral analysis. The file may be truncated or damaged; an integrity check can confirm it.";
                        else
                            info.ErrorMessage = "Cannot decode audio data";

                        return info;
                    }
                }


                // Combined full-file pass (Silence + DR + True Peak + LUFS)
                bool fullFileFailed = false;
                if (!sequential && (analysisSettings.EnableAudioDefects || analysisSettings.AlwaysFullAnalysis
                    || analysisSettings.EnableSilenceDetection
                    || analysisSettings.EnableDynamicRange
                    || analysisSettings.EnableTruePeak
                    || analysisSettings.EnableLufs
                    || (analysisSettings.Enable8DDetection && info.Channels == 2)
                    || (analysisSettings.EnableBitDepthAnalysis && Analysis.BitDepthContributor.Applies(info))))
                {
                    fullFileFailed = !RunFullFilePassSafely(filePath, info, analysisSettings, ct, sharedAudio);
                }

                // Optimizer detection
                try
                {
                    bool optimized = false;
                    if (!fullFileFailed)
                        using (MeasurePhase("optimizer")) optimized = sequential ? sequentialOptimized : DetectOptimizer(info, sharedAudio, ct);
                    if (optimized)
                    {
                        info.Status = AudioStatus.Optimized;
                        ExplainQuality(info, analysisSettings, "optimizer.pattern", "The supported optimizer check found a processing pattern in this recording.");
                        return info;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { /* Optimizer detection is optional */ }

                // Quality verdict
                if (!fullFileFailed)
                {
                    DetermineQuality(info, analysisSettings);
                    if (analysisSettings.EnableBitDepthAnalysis) ClassifyHiRes(info);
                }

                // MQA detection runs after main analysis.
                if (analysisSettings.EnableMqaDetection)
                {
                    try
                    {
                        bool reuse = sequential && mqaScanned;
                        var mqaResult = (reuse ? capturedMqa : null)
                            ?? MqaDetector.Detect(filePath, sharedTagFile, !reuse && IsMqaSampleScanEligible(info), sharedAudio, ct);
                        info.MqaNotChecked = false;
                        if (mqaResult != null)
                        {
                            info.IsMqa = mqaResult.IsMqa;
                            info.IsMqaStudio = mqaResult.IsStudio;
                            info.MqaOriginalSampleRate = mqaResult.OriginalSampleRate;
                            info.MqaEncoder = mqaResult.Encoder;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { /* MQA detection is optional */ }
                }

                if (analysisSettings.EnableHdcdDetection && HdcdDetector.Eligible(info))
                {
                    try
                    {
                        using var phase = MeasurePhase("hdcd");
                        info.Hdcd = HdcdDetector.Detect(filePath, ct);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { /* HDCD detection is optional */ }
                }

                // AI provenance and declared-marker detection
                if (analysisSettings.EnableDefaultAiDetection)
                {
                    try
                    {
                        using var phase = MeasurePhase("local-provenance");
                        info.AiEvidenceReport = AiEvidencePipeline.Analyze(
                            filePath, sharedTagFile, analysisSettings.AiDetectionMode, ct, deferLocalNeuralChecks);

                        var confirmed = info.AiEvidenceReport.Evidence.FirstOrDefault(e => e.IsConfirmedEvidence);
                        if (confirmed != null)
                        {
                            info.IsAiGenerated = true;
                            info.AiSource = confirmed.Provider.Length > 0
                                ? $"{confirmed.Signal} ({confirmed.Provider})"
                                : confirmed.Signal;
                            info.AiSources = confirmed.Details.ToList();
                            info.AiConfidence = confirmed.Confidence ?? 1.0;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        // A detector that crashed must not be indistinguishable from one that
                        // looked and found nothing. Discarding this left "No supported signal"
                        // standing on a pipeline that never actually ran.
                        info.AiEvidenceReport.Add(new AiEvidenceRecord
                        {
                            DetectorId = "provenance-pipeline",
                            Kind = AiEvidenceKind.SignedProvenance,
                            Strength = AiEvidenceStrength.Cryptographic,
                            Outcome = AiEvidenceOutcome.Error,
                            Signal = "Provenance and marker detection",
                            CheckedAtUtc = DateTime.UtcNow,
                            Details = { $"The provenance pipeline failed: {ex.Message}" }
                        });
                    }
                }

                // Experimental AI detection
                try
                {
                    if (analysisSettings.EnableExperimentalAi)
                    {
                        var expResult = ExperimentalAiDetector.Analyze(filePath, sharedAudio, ct);
                        if (expResult != null)
                        {
                            // Record what was measured even when it falls short of Suspicious. The
                            // flags were computed either way, and discarding them meant a check
                            // that fired without corroboration left no trace anywhere — the
                            // evidence simply vanished between the detector and the report.
                            // Only Suspicious feeds the verdict; see AudioFileInfo.
                            info.ExperimentalAiSuspicious = expResult.Suspicious;
                            info.ExperimentalAiConfidence = expResult.Confidence;
                            info.ExperimentalAiFlags = expResult.Flags;
                            info.AiEvidenceReport.Add(new AiEvidenceRecord
                            {
                                DetectorId = "spectral-heuristics",
                                DetectorVersion = "1",
                                Kind = AiEvidenceKind.AcousticHeuristic,
                                // A pass that threw measured nothing, so it must not report the
                                // clean result an empty flag list would otherwise imply.
                                Outcome = expResult.Failed ? AiEvidenceOutcome.Error
                                    : expResult.Suspicious ? AiEvidenceOutcome.Detected
                                    : AiEvidenceOutcome.NotDetected,
                                Strength = AiEvidenceStrength.Heuristic,
                                Signal = "Acoustic spectral heuristics",
                                Confidence = expResult.Failed ? null : expResult.Confidence,
                                CheckedAtUtc = DateTime.UtcNow,
                                Details = expResult.Failed
                                    ? new List<string>
                                        { $"The spectral heuristics failed: {expResult.FailureReason}" }
                                    : expResult.Flags.ToList()
                            });
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    info.AiEvidenceReport.Add(new AiEvidenceRecord
                    {
                        DetectorId = "spectral-heuristics",
                        DetectorVersion = "1",
                        Kind = AiEvidenceKind.AcousticHeuristic,
                        Strength = AiEvidenceStrength.Heuristic,
                        Outcome = AiEvidenceOutcome.Error,
                        Signal = "Acoustic spectral heuristics",
                        CheckedAtUtc = DateTime.UtcNow,
                        Details = { $"The spectral heuristics failed: {ex.Message}" }
                    });
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                info.Status = AudioStatus.Unknown;
                info.ErrorMessage = $"Error: {ex.Message}";
            }
            finally
            {
                sharedTagFile?.Dispose();
                initialAudio?.Dispose();
                sharedAudio?.Dispose();
                TrueHdAudio.FinalizeInfo(info);
                AudioCodecProfile.FinalizeInfo(info, filePath);
                if (!ct.IsCancellationRequested) JudgeActualFormat(info, analysisSettings);
                if (analysisSettings.EnableIntegrityVerification && !ct.IsCancellationRequested)
                {
                    using var phase = MeasurePhase("integrity");
                    info.Integrity = AudioIntegrityService.Verify(filePath, ct);
                    if (info.Integrity.Status == AudioIntegrityStatus.Failed)
                    {
                        info.Status = AudioStatus.Corrupt;
                        info.ErrorMessage = info.Integrity.Details;
                    }
                }
                if ((info.QualityEvidence == null || info.Status == AudioStatus.Corrupt) && !ct.IsCancellationRequested)
                    info.QualityEvidence = new QualityEvidence
                    {
                        RuleId = "analysis.incomplete",
                        Summary = string.IsNullOrEmpty(info.ErrorMessage) ? "Analysis did not reach a quality decision." : info.ErrorMessage,
                        Limitations = new[] { "An incomplete analysis cannot establish the recording's quality." },
                        NextSteps = new[] { "Check decoder availability and file access, then refresh the result." }
                    };
                if (!ct.IsCancellationRequested) DescribeActualFormat(info);
                if (!ct.IsCancellationRequested)
                {
                    using var phase = MeasurePhase("dolby");
                    DolbyAudioService.PopulateInfo(filePath, info, ct);
                }
            }

            return info;
        }

        internal static bool RunFullFilePassSafely(string filePath, AudioFileInfo info, IAnalysisSettings settings,
            CancellationToken ct, SharedAudioSource? sharedAudio)
        {
            try
            {
                using var phase = MeasurePhase("full-file");
                RunFullFilePass(filePath, info, settings, ct, sharedAudio);
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                info.Status = AudioStatus.Unknown;
                info.ErrorMessage = "Full-file analysis failed: " + ex.Message;
                info.QualityEvidence = null;
                if (settings.EnableAudioDefects)
                    info.AudioDefects = new AudioDefectResult { Status = AudioDefectStatus.Incomplete,
                        Sensitivity = settings.AudioDefectSensitivity, Details = "Defect scanning could not finish: " + ex.Message };
                return false;
            }
        }

        // ═══════════════════════════════════════════════════════
        //  Spectral Analysis
        // ═══════════════════════════════════════════════════════

        private static void AnalyzeSpectralContent(string path, AudioFileInfo info, IAnalysisSettings settings,
            CancellationToken ct, SharedAudioSource? shared = null, AudioLease? initial = null) =>
            CompatibilitySpectralAnalysis.Run(path, info, settings, ct, shared, initial);


        // ═══════════════════════════════════════════════════════
        //  MDCT Frame Alignment
        // ═══════════════════════════════════════════════════════

        /// <summary>
        /// Cutoff below which the alignment check is not worth running: the spectral rules already
        /// separate those files cleanly, and the 8 kHz-to-cutoff band is too narrow to measure.
        /// </summary>
        internal const int MdctGateCutoffHz = 18000;

        private const int MdctExcerptSeconds = 20;

        /// <summary>
        /// Reads one unbroken excerpt from the middle of the file and measures its MDCT alignment.
        ///
        /// The read is contiguous and the excerpt is single, unlike the scattered segments the
        /// spectrum pass uses. That is not an optimisation choice — alignment is an absolute sample
        /// position modulo the 1024-sample hop, so a gap of unknown length between segments would
        /// scramble the very structure being measured.
        /// </summary>
        internal static void RunMdctAlignmentCheck(
            AudioFileInfo info,
            ISampleProvider samples,
            WaveStream seekableStream,
            int sampleRate,
            int channels,
            long totalFrames,
            CancellationToken ct)
        {
            int wanted = sampleRate * MdctExcerptSeconds;
            if (totalFrames < wanted / 2) return;

            long start = Math.Max(0, (totalFrames - wanted) / 2);
            seekableStream.Position = start * seekableStream.WaveFormat.BlockAlign;

            int capacity = (int)Math.Min(wanted, totalFrames - start);
            if (capacity <= 0) return;

            var mono = new float[capacity];
            var buffer = new float[4096 * channels];
            int filled = 0;
            while (filled < capacity)
            {
                WaitIfPaused(ct);
                int read = samples.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                int frames = read / channels;
                for (int i = 0; i < frames && filled < capacity; i++)
                    mono[filled++] = buffer[i * channels];
            }

            if (filled < mono.Length) Array.Resize(ref mono, filled);

            var result = MdctAlignmentDetector.Analyze(mono, sampleRate, info.EffectiveFrequency);
            if (result == null) return;

            info.MdctPeakRatio = result.PeakRatio;
            info.MdctHypothesis = result.Hypothesis;
            info.MdctBestOffset = result.BestOffset;
        }

        // ═══════════════════════════════════════════════════════

        internal const float SilenceThresholdLinear = 0.001f; // ~-60 dBFS

        // Quality / Cutoff / Bitrate Estimation - see AudioAnalyzer.Quality.cs
        // Optimizer Detection - see AudioAnalyzer.Optimizer.cs
        // ═══════════════════════════════════════════════════════
        //  FFT (Cooley-Tukey radix-2) — pre-computed twiddle factors
        // ═══════════════════════════════════════════════════════

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, (double[] cos, double[] sin)> _twiddleCache = new();

        private static (double[] cos, double[] sin) GetTwiddle(int halfSize)
        {
            return _twiddleCache.GetOrAdd(halfSize, h =>
            {
                var cos = new double[h];
                var sin = new double[h];
                double step = -2.0 * Math.PI / (h * 2);
                for (int j = 0; j < h; j++)
                {
                    double a = step * j;
                    cos[j] = Math.Cos(a);
                    sin[j] = Math.Sin(a);
                }
                return (cos, sin);
            });
        }

        // Only production lengths are retained; other lengths keep the original calculation.
        private static readonly Lazy<int[]> BitReversal1024 = new(() => CreateBitReversal(1024));
        private static readonly Lazy<int[]> BitReversal2048 = new(() => CreateBitReversal(2048));
        private static readonly Lazy<int[]> BitReversal4096 = new(() => CreateBitReversal(4096));

        private static int[] CreateBitReversal(int length)
        {
            int bits = (int)Math.Log2(length);
            var indices = new int[length];
            for (int i = 0; i < length; i++) indices[i] = ReverseBits(i, bits);
            return indices;
        }

        internal static void FFT(double[] real, double[] imag)
        {
            int n = real.Length;
            if (n == 0) return;
            int[]? indices = n switch
            {
                1024 => BitReversal1024.Value,
                2048 => BitReversal2048.Value,
                4096 => BitReversal4096.Value,
                _ => null
            };
            int bits = indices == null ? (int)Math.Log2(n) : 0;

            for (int i = 0; i < n; i++)
            {
                int j = indices == null ? ReverseBits(i, bits) : indices[i];
                if (j > i)
                {
                    (real[i], real[j]) = (real[j], real[i]);
                    (imag[i], imag[j]) = (imag[j], imag[i]);
                }
            }

            for (int size = 2; size <= n; size *= 2)
            {
                int half = size / 2;
                var (twCos, twSin) = GetTwiddle(half);
                for (int i = 0; i < n; i += size)
                {
                    for (int j = 0; j < half; j++)
                    {
                        double cos = twCos[j];
                        double sin = twSin[j];
                        int e = i + j, o = i + j + half;
                        double tr = real[o] * cos - imag[o] * sin;
                        double ti = real[o] * sin + imag[o] * cos;
                        real[o] = real[e] - tr;
                        imag[o] = imag[e] - ti;
                        real[e] += tr;
                        imag[e] += ti;
                    }
                }
            }
        }

        private static int ReverseBits(int v, int bits)
        {
            int r = 0;
            for (int i = 0; i < bits; i++) { r = (r << 1) | (v & 1); v >>= 1; }
            return r;
        }

        // ═══════════════════════════════════════════════════════
        //  Helpers
        // ═══════════════════════════════════════════════════════

        /// <summary>Length, bitrate, sample rate and tags as a scan lists them, without decoding the audio.</summary>
        public static AudioFileInfo ReadProperties(string filePath, CancellationToken ct = default)
        {
            var info = new AudioFileInfo
            {
                FilePath = filePath, FileName = Path.GetFileName(filePath),
                Extension = Path.GetExtension(filePath).ToLowerInvariant(), FolderPath = Path.GetDirectoryName(filePath) ?? ""
            };
            TagLib.File? tagFile = null;
            try { ReadHeader(filePath, info, ct, ref tagFile); }
            finally { tagFile?.Dispose(); }
            // Lossy audio has no bit depth of its own; readers fill in 16 for some formats.
            if (!IsLosslessFile(info)) info.BitsPerSample = 0;
            return info;
        }

        private static void ReadHeader(string filePath, AudioFileInfo info, CancellationToken ct, ref TagLib.File? sharedTagFile)
        {
            var fi = new FileInfo(filePath);
            info.FileSizeBytes = fi.Length;
            info.FileSize = FormatFileSize(fi.Length);
            info.DateModified = fi.LastWriteTime;
            info.DateCreated = fi.CreationTime;
            info.ActualFormat = AudioContentType.Mismatch(filePath);

            // ── Metadata via TagLib (kept open for reuse by MQA + AI watermark detectors) ──
            try
            {
                WaitIfPaused(ct);
                // TagLib picks its reader by extension, so a misnamed file needs the right one named.
                sharedTagFile = info.ActualFormat.Length == 0 ? TagLib.File.Create(filePath)
                    : TagLib.File.Create(filePath, AudioContentType.TagLibType(info.ActualFormat), TagLib.ReadStyle.Average);
                ReadTagIdentity(sharedTagFile, info);
                var sharedTags = TagFields.Of(sharedTagFile);
                info.TrackNumber = (int)Math.Min(sharedTags.Track, int.MaxValue);
                info.DiscNumber = (int)Math.Min(sharedTags.Disc, int.MaxValue);
                info.ReportedBitrate = sharedTagFile.Properties.AudioBitrate;
                info.SampleRate = sharedTagFile.Properties.AudioSampleRate;
                info.BitsPerSample = sharedTagFile.Properties.BitsPerSample;
                info.Channels = sharedTagFile.Properties.AudioChannels;
                info.Duration = FormatDuration(sharedTagFile.Properties.Duration);
                info.DurationSeconds = sharedTagFile.Properties.Duration.TotalSeconds;

                // Frequency (sample rate is the audio frequency)
                info.Frequency = sharedTagFile.Properties.AudioSampleRate;

                // Extract BPM from tag first
                if (sharedTags.BeatsPerMinute > 0)
                    info.Bpm = (int)sharedTags.BeatsPerMinute;
                info.ReportedBpm = info.Bpm > 0 ? info.Bpm : null;

                // Extract Replay Gain from tags
                ExtractReplayGain(sharedTagFile, info);

                long? matroskaAudioBytes = null;
                // Detect ALAC codec inside M4A/MP4 containers
                if (info.Extension is ".m4a" or ".m4b" or ".m4r" or ".mp4")
                {
                    try
                    {
                        if (DetectAlacCodec(filePath))
                        {
                            info.IsAlac = true;
                            // TagLib reports 0 for ALAC-in-MP4 bit depth/bitrate. Read the
                            // real values from the ALAC magic-cookie atom when that happens.
                            if (info.BitsPerSample <= 0 || info.ReportedBitrate <= 0)
                                PopulateAlacMetadata(filePath, info);
                        }
                    }
                    catch { /* ALAC detection is best-effort */ }
                }
                else if (info.Extension == ".alac")
                {
                    info.IsAlac = true;
                    if (info.BitsPerSample <= 0 || info.ReportedBitrate <= 0)
                    {
                        try { PopulateAlacMetadata(filePath, info); } catch { }
                    }
                }
                // Matroska names a container, not an encoder. Its bitrate must come from the
                // selected audio packets, never from attachments, other tracks or container overhead.
                else if (info.Extension is ".mka" or ".webm")
                {
                    try { matroskaAudioBytes = MatroskaCodec.Apply(filePath, info); } catch { /* codec read is best-effort */ }
                }

                if (info.ReportedBitrate <= 0 && info.DurationSeconds > 0)
                {
                    if (matroskaAudioBytes > 0)
                        info.ReportedBitrate = (int)(matroskaAudioBytes.Value * 8.0 / info.DurationSeconds / 1000.0);
                    else if (info.Extension is not (".mka" or ".webm") && info.FileSizeBytes > 0)
                        info.ReportedBitrate = (int)(info.FileSizeBytes * 8.0 / info.DurationSeconds / 1000.0);
                }

                // Album cover detection (reuse the already-open TagLib instance)
                info.HasAlbumCover = sharedTagFile.Tag.Pictures?.Length > 0;
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                // Metadata read failure is not fatal — audio may still decode fine via NAudio
                try { sharedTagFile?.Dispose(); } catch { /* keep the best-effort metadata path */ }
                sharedTagFile = null;
            }

            if (info.Extension is ".wav" or ".wave" or ".bwf" && StreamedWaveReader.TryOpen(filePath, out var streamedWave))
                using (streamedWave)
                {
                    info.DurationSeconds = streamedWave!.TotalTime.TotalSeconds;
                    info.Duration = FormatDuration(streamedWave.TotalTime);
                }

            if ((info.ActualFormat.Length > 0 ? info.ActualFormat is "AAC" or "MP3" or "MP2" or "MP1"
                    : info.Extension is ".aac" or ".mp3" or ".mp2" or ".mp1")
                && MpegStreamInfo.Read(filePath, ct) is { } frames)
            {
                info.DurationSeconds = frames.Duration.TotalSeconds;
                info.Duration = FormatDuration(frames.Duration);
                info.ReportedBitrate = frames.Bitrate;
            }

            if (info.Extension is ".flac" or ".fla" && info.DurationSeconds <= 0)
                try
                {
                    using var flac = new PlaybackFlacDecoder(filePath, ct);
                    info.DurationSeconds = (double)flac.SampleFrames / flac.WaveFormat.SampleRate;
                    info.Duration = FormatDuration(TimeSpan.FromSeconds(info.DurationSeconds));
                    if (info.ReportedBitrate <= 0) info.ReportedBitrate = (int)(flac.AudioBytes * 8 / info.DurationSeconds / 1000);
                }
                catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidDataException or ArgumentException) { }

            // Name the codec profile inside MP4-family files (xHE-AAC, HE-AAC, MPEG-H, IAMF):
            // "AAC decodes" is not evidence that every AAC profile does. Read outside the TagLib
            // block so a file TagLib rejects is still identified.
            if (AudioCodecProfile.Mp4Extensions.Contains(info.Extension))
                info.CodecProfile = AudioCodecProfile.Read(filePath, ct);
            // TagLib has no OptimFROG reader; its header names the format directly.
            if (OptimFrog.IsOptimFrogExtension(info.Extension))
                OptimFrog.PopulateInfo(filePath, info);
        }

        private static bool IsLosslessExtension(string ext)
            => ext is ".thd" or ".truehd" or ".mlp" or ".flac" or ".wav" or ".aiff" or ".aif"
                   or ".ape" or ".wv" or ".alac" or ".dsf" or ".dff"
                   or ".tak" or ".bwf"
                   // True Audio is lossless and was simply missing here, so a .tta measured a
                   // brick wall it never has and was judged against the MP3 curve.
                   or ".tta"
                   // OptimFROG; its DualStream sibling .ofs is lossy and deliberately absent.
                   or ".ofr";

        /// <summary>
        /// MQA lives only in lossless 44.1/48 kHz stereo. An .m4a/.mp4 qualifies only when it holds
        /// ALAC: scanning AAC samples for an MQA sync word cost a rewind and a full bit scan for nothing.
        /// </summary>
        internal static bool IsMqaSampleScanEligible(AudioFileInfo info)
            => info.Channels == 2
               && info.SampleRate is 44100 or 48000
               && info.Extension switch
               {
                   ".flac" or ".wav" or ".alac" or ".aiff" or ".aif" => true,
                   ".m4a" or ".m4b" or ".m4r" or ".mp4" => info.IsAlac,
                   _ => false
               };

        /// <summary>
        /// Checks if a file is lossless, accounting for codecs that live inside a container whose
        /// extension does not name them — ALAC in M4A, and anything in Matroska/WebM.
        /// </summary>
        internal static bool IsLosslessFile(AudioFileInfo info)
            => info.ActualFormat.Length > 0 && AudioContentType.IsLossless(info.ActualFormat) is { } actual ? actual
            : info.IsAlac
            || IsLosslessExtension(info.Extension)
            || (info.ContainerCodec.Length > 0 && IsLosslessExtension("." + info.ContainerCodec));

        /// <summary>Detects ALAC only from a structurally valid MP4 audio sample entry.</summary>
        private static bool DetectAlacCodec(string filePath)
        {
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return FindAlacSampleEntry(fs) >= 0;
            }
            catch { return false; }
        }

        /// <summary>Finds an ALAC sample entry in any track, never in free-form metadata bytes.</summary>
        private static long FindAlacSampleEntry(FileStream fs)
        {
            long moovEnd = FindBox(fs, 0, fs.Length, new[] { "moov" });
            if (moovEnd < 0) return -1;
            byte[] typeBuffer = new byte[4];
            while (fs.Position + 8 <= moovEnd)
            {
                long trackStart = fs.Position;
                long size = ReadUInt32BE(fs);
                if (fs.Read(typeBuffer, 0, 4) != 4) return -1;
                string trackType = System.Text.Encoding.ASCII.GetString(typeBuffer);
                long trackEnd = size == 1 ? trackStart + ReadUInt64BE(fs) : trackStart + size;
                long contentStart = fs.Position;
                if (size < 8 || trackEnd < contentStart || trackEnd > moovEnd) return -1;
                if (trackType == "trak")
                {
                    long stsdEnd = FindBox(fs, contentStart, trackEnd, new[] { "mdia", "minf", "stbl", "stsd" });
                    if (stsdEnd >= 0)
                    {
                        long stsdStart = fs.Position;
                        if (stsdStart + 8 > stsdEnd) return -1;
                        fs.Seek(stsdStart + 8, SeekOrigin.Begin); // version/flags and entry count
                        while (fs.Position + 8 <= stsdEnd)
                        {
                            long entryStart = fs.Position;
                            long entrySize = ReadUInt32BE(fs);
                            if (fs.Read(typeBuffer, 0, 4) != 4) return -1;
                            string entryType = System.Text.Encoding.ASCII.GetString(typeBuffer);
                            long entryEnd = entryStart + entrySize;
                            if (entrySize < 8 || entryEnd < entryStart || entryEnd > stsdEnd) return -1;
                            if (entryType == "alac" && entrySize >= 36) return entryStart;
                            fs.Seek(entryEnd, SeekOrigin.Begin);
                        }
                    }
                }
                fs.Seek(trackEnd, SeekOrigin.Begin);
            }
            return -1;
        }

        /// <summary>
        /// Reads real bit depth, sample rate, channel count, and average bitrate from the
        /// ALAC magic cookie (ALACSpecificConfig) inside an MP4/M4A container. TagLib reports
        /// 0 for these on ALAC, so we parse the box tree directly.
        ///
        /// Layout per Apple's ALAC spec: the 'alac' sample entry lives under
        /// moov/trak/mdia/minf/stbl/stsd. The entry contains a nested 'alac' box whose
        /// payload is the 24-byte ALACSpecificConfig:
        ///   frameLength(4) compatibleVersion(1) bitDepth(1) pb(1) mb(1) kb(1)
        ///   numChannels(1) maxRun(2) maxFrameBytes(4) avgBitRate(4) sampleRate(4)
        /// </summary>
        private static void PopulateAlacMetadata(string filePath, AudioFileInfo info)
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            long entryStart = FindAlacSampleEntry(fs);
            if (entryStart < 0) return;

            // AudioSampleEntry is 36 bytes including its size and type, then the nested config box.
            fs.Seek(entryStart + 36, SeekOrigin.Begin);
            byte[] buf = new byte[4];
            long cfgSize = ReadUInt32BE(fs);
            if (fs.Read(buf, 0, 4) != 4) return;
            string cfgType = System.Text.Encoding.ASCII.GetString(buf);
            if (cfgType != "alac" || cfgSize < 12 + 24) return;

            // Skip the 4-byte version/flags of the full box, then read the 24-byte config.
            fs.Seek(4, SeekOrigin.Current);
            byte[] cfg = new byte[24];
            if (fs.Read(cfg, 0, 24) != 24) return;

            int bitDepth = cfg[5];
            int numChannels = cfg[9];
            long avgBitRate = ((long)cfg[16] << 24) | ((long)cfg[17] << 16) | ((long)cfg[18] << 8) | cfg[19];
            long sampleRate = ((long)cfg[20] << 24) | ((long)cfg[21] << 16) | ((long)cfg[22] << 8) | cfg[23];

            if (bitDepth is > 0 and <= 32) info.BitsPerSample = bitDepth;
            if (numChannels is > 0 and <= 8 && info.Channels <= 0) info.Channels = numChannels;
            if (sampleRate is > 0 and <= 768000 && info.SampleRate <= 0)
            {
                info.SampleRate = (int)sampleRate;
                info.Frequency = (int)sampleRate;
            }
            if (info.ReportedBitrate <= 0)
            {
                if (avgBitRate > 0)
                    info.ReportedBitrate = (int)(avgBitRate / 1000);
                else if (info.DurationSeconds > 0)
                    info.ReportedBitrate = (int)(info.FileSizeBytes * 8 / info.DurationSeconds / 1000);
            }
        }

        /// <summary>
        /// Descends an MP4 box path (e.g. moov/trak/.../stsd). On success the stream is left
        /// positioned at the first byte of the final box's payload and the payload end offset
        /// is returned; returns -1 if any box in the path is missing.
        /// </summary>
        private static long FindBox(FileStream fs, long start, long end, string[] path)
        {
            long rangeStart = start, rangeEnd = end;
            long payloadEnd = -1;
            byte[] typeBuf = new byte[4];
            foreach (var want in path)
            {
                fs.Seek(rangeStart, SeekOrigin.Begin);
                bool found = false;
                while (fs.Position + 8 <= rangeEnd)
                {
                    long boxStart = fs.Position;
                    long size = ReadUInt32BE(fs);
                    if (fs.Read(typeBuf, 0, 4) != 4) return -1;
                    string type = System.Text.Encoding.ASCII.GetString(typeBuf);
                    long boxEnd = size == 1
                        ? boxStart + ReadUInt64BE(fs) // 64-bit largesize
                        : boxStart + size;
                    long contentStart = fs.Position;
                    if (size < 8 || boxEnd > rangeEnd) return -1;
                    if (type == want)
                    {
                        rangeStart = contentStart;
                        rangeEnd = boxEnd;
                        payloadEnd = boxEnd;
                        fs.Seek(contentStart, SeekOrigin.Begin);
                        found = true;
                        break;
                    }
                    fs.Seek(boxEnd, SeekOrigin.Begin);
                }
                if (!found) return -1;
            }
            return payloadEnd;
        }

        private static long ReadUInt32BE(FileStream fs)
        {
            byte[] b = new byte[4];
            if (fs.Read(b, 0, 4) != 4) return 0;
            return ((long)b[0] << 24) | ((long)b[1] << 16) | ((long)b[2] << 8) | b[3];
        }

        private static long ReadUInt64BE(FileStream fs)
        {
            byte[] b = new byte[8];
            if (fs.Read(b, 0, 8) != 8) return 0;
            long v = 0;
            for (int i = 0; i < 8; i++) v = (v << 8) | b[i];
            return v;
        }
        /// <summary>
        /// Artist, Title and Album exactly as a scan reads them from tags, for callers that need only
        /// those (the CLI's tag-based rename) and not an analysis of the audio.
        /// </summary>
        public static void ReadTagIdentity(TagLib.File tagFile, AudioFileInfo info)
        {
            var tag = TagFields.Of(tagFile);
            info.Artist = TagFields.ArtistOrAlbumArtist(tag);
            info.Title = tag.Title ?? "";
            info.Album = tag.Album ?? "";
        }

        private static void ExtractReplayGain(TagLib.File tagFile, AudioFileInfo info)
        {
            double stored = TrackReplayGainService.IsOpus(tagFile) ? TrackReplayGainService.Read(tagFile).TrackGain ?? double.NaN : tagFile.Tag.ReplayGainTrackGain;
            if (double.IsFinite(stored))
            {
                info.ReplayGain = Math.Round(stored, 2);
                info.HasReplayGain = true;
                return;
            }
            try
            {
                // Try ID3v2 TXXX frames
                if (tagFile.GetTag(TagLib.TagTypes.Id3v2) is TagLib.Id3v2.Tag id3)
                {
                    foreach (var frame in id3.GetFrames<TagLib.Id3v2.UserTextInformationFrame>())
                    {
                        if (frame.Description != null &&
                            frame.Description.Contains("REPLAYGAIN_TRACK_GAIN", StringComparison.OrdinalIgnoreCase))
                        {
                            if (TryParseReplayGain(frame.Text?.Length > 0 ? frame.Text[0] : null, out double gain))
                            {
                                info.ReplayGain = gain;
                                info.HasReplayGain = true;
                                return;
                            }
                        }
                    }
                }

                // Try Xiph Comment (FLAC, OGG, OPUS)
                if (tagFile.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment xiph)
                {
                    var fields = xiph.GetField("REPLAYGAIN_TRACK_GAIN");
                    if (fields != null && fields.Length > 0)
                    {
                        if (TryParseReplayGain(fields[0], out double gain))
                        {
                            info.ReplayGain = gain;
                            info.HasReplayGain = true;
                            return;
                        }
                    }
                }

                // Try APE tag
                if (tagFile.GetTag(TagLib.TagTypes.Ape) is TagLib.Ape.Tag ape)
                {
                    var item = ape.GetItem("REPLAYGAIN_TRACK_GAIN");
                    if (item != null)
                    {
                        if (TryParseReplayGain(item.ToString(), out double gain))
                        {
                            info.ReplayGain = gain;
                            info.HasReplayGain = true;
                            return;
                        }
                    }
                }

                // Try Matroska SimpleTags (MKA, WebM). Read at TRACK level, inheriting the
                // album-level value when the file was only tagged once.
                if (TryParseReplayGain(MatroskaTagFields.Get(tagFile, "REPLAYGAIN_TRACK_GAIN"), out double mkaGain))
                {
                    info.ReplayGain = mkaGain;
                    info.HasReplayGain = true;
                    return;
                }
            }
            catch { }
        }

        private static bool TryParseReplayGain(string? value, out double gain)
        {
            gain = 0;
            if (string.IsNullOrWhiteSpace(value)) return false;
            // Strip " dB" suffix
            value = value.Trim().Replace(" dB", "", StringComparison.OrdinalIgnoreCase)
                                .Replace(" db", "", StringComparison.OrdinalIgnoreCase);
            // Older versions wrote a decimal comma under comma-decimal locales.
            if (!value.Contains('.') && value.Count(c => c == ',') == 1)
                value = value.Replace(',', '.');
            return double.TryParse(value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out gain);
        }

        /// <summary>
        /// Calculates gated BS.1770 loudness and writes REPLAYGAIN_TRACK_GAIN and REPLAYGAIN_TRACK_PEAK
        /// tags to the file via TagLib. Reference level: -18 LUFS.
        /// Returns (gain, peak) on success, or null on failure.
        /// </summary>
        public static (double Gain, double Peak)? CalculateAndWriteReplayGain(string filePath)
            => CalculateAndWriteReplayGain(filePath, CancellationToken.None);

        public static (double Gain, double Peak)? CalculateAndWriteReplayGain(string filePath, CancellationToken ct)
        {
            try
            {
                var measured = MeasureTrackReplayGain(filePath, ct);
                TrackReplayGainService.Write(filePath, measured, createBackup: false, ct);
                return (measured.Gain, measured.Peak);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return null; }
        }

        private static void SetOrAddTxxx(TagLib.Id3v2.Tag id3, string description, string value)
        {
            // Remove existing frame with same description
            foreach (var frame in id3.GetFrames<TagLib.Id3v2.UserTextInformationFrame>().ToArray())
            {
                if (frame.Description != null &&
                    frame.Description.Equals(description, StringComparison.OrdinalIgnoreCase))
                {
                    id3.RemoveFrame(frame);
                }
            }
            // Add new frame
            var newFrame = new TagLib.Id3v2.UserTextInformationFrame(description)
            {
                Text = new[] { value },
                TextEncoding = TagLib.StringType.UTF8
            };
            id3.AddFrame(newFrame);
        }

        /// <summary>
        /// ISampleProvider backed by NLayer's fully-managed MPEG decoder, so MP3/MP2 decode on
        /// every OS (Windows uses AudioFileReader/ACM; this is the Linux/macOS path).
        /// </summary>
        public static (IDisposable reader, ISampleProvider samples, WaveFormat format) OpenAudioFile(
            string filePath, CancellationToken ct = default) => AnalysisDecoder.Open(filePath, ct);

        private static string FormatFileSize(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
            if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
            return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
        }

        // True Peak + LUFS - see AudioAnalyzer.Loudness.cs

        internal static string FormatDuration(TimeSpan ts)
        {
            if (ts.TotalHours >= 1)
                return $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}";
            return $"{ts.Minutes}:{ts.Seconds:D2}";
        }
    }
}
