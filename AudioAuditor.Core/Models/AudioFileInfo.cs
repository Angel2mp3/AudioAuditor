using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace AudioQualityChecker.Models
{
    public enum AudioStatus
    {
        Analyzing,
        Valid,
        Fake,
        Unknown,
        Corrupt,
        Optimized
    }

    public class AudioFileInfo : INotifyPropertyChanged
    {
        private TrueHdAnalysis? _trueHd;
        public TrueHdAnalysis? TrueHd
        {
            get => _trueHd;
            set { _trueHd = value; OnPropertyChanged(); OnPropertyChanged(nameof(SurroundImmersiveDisplay)); OnPropertyChanged(nameof(SurroundImmersiveDetail)); }
        }
        public TrueHdSelection? TrueHdSelection { get; set; }
        private DolbyAudioAnalysis? _dolbyAudio;
        public DolbyAudioAnalysis? DolbyAudio
        {
            get => _dolbyAudio;
            set { _dolbyAudio = value; OnPropertyChanged(); OnPropertyChanged(nameof(SurroundImmersiveDisplay)); OnPropertyChanged(nameof(SurroundImmersiveDetail)); }
        }
        public string DolbyAudioDisplay => DolbyAudio?.Display ?? (TrueHd != null ? $"{TrueHd.Codec} (Atmos unknown)" : "-");
        public string DolbyAudioDetail => DolbyAudio == null && TrueHd == null ? "" : string.Join(Environment.NewLine + Environment.NewLine,
            new[] { DolbyAudio?.Detail ?? (TrueHd != null ? "Refresh this file to check its channel layout and Atmos signaling." : ""),
                TrueHd?.Summary ?? "", TrueHd == null ? "" : $"Selected decoded output: presentation {TrueHd.EffectivePresentation}; {TrueHd.Channels} channels at {TrueHd.SampleRate} Hz." }
            .Where(s => s.Length > 0));
        public string TrueHdSummary => TrueHd?.Summary ?? "";
        [System.Text.Json.Serialization.JsonIgnore]
        public string SurroundImmersiveDisplay
        {
            get
            {
                string surround = ReportValue("Surround / Immersive", "TrueHD")
                    ?? ReportValue("TrueHD / Atmos", "TrueHD / MLP") ?? DolbyAudioDisplay;
                string motion = SpatialMotionDisplay;
                bool positive = motion.StartsWith("8D", StringComparison.OrdinalIgnoreCase)
                    || motion.Equals("Possible 8D", StringComparison.OrdinalIgnoreCase);
                if (!positive || surround.Contains(motion, StringComparison.OrdinalIgnoreCase)) return surround;
                return surround == "-" || string.IsNullOrWhiteSpace(surround) ? motion : surround + " · " + motion;
            }
        }
        [System.Text.Json.Serialization.JsonIgnore]
        public bool HasSpatialMotionResult => SpatialMotion != null || ReportValue("8D") is { Length: > 0 } saved && saved != "-";
        [System.Text.Json.Serialization.JsonIgnore]
        public string SurroundImmersiveDetail => string.Join(Environment.NewLine + Environment.NewLine,
            new[] { DolbyAudioDetail, HasSpatialMotionResult
                ? "8D: " + SpatialMotionDisplay + (SpatialMotionDetails.Length > 0 ? Environment.NewLine + SpatialMotionDetails : "") : "",
                ImportedDisplayValues && DolbyAudioDetail.Length == 0 ? ReportValue("Surround / Immersive") ?? "" : "" }
            .Where(s => s.Length > 0));
        public string TrueHdDetail => TrueHd?.Detail ?? "";
        private AudioStatus _status = AudioStatus.Analyzing;

        public AudioStatus Status
        {
            get => _status;
            set { _status = value; OnPropertyChanged(); }
        }

        public string Artist { get; set; } = "";
        public string Title { get; set; } = "";
        /// <summary>The title to show: the tag, or the file name when the file is untagged.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? System.IO.Path.GetFileNameWithoutExtension(FileName) : Title;
        /// <summary>Screen readers announce grid rows by their item's text.</summary>
        public override string ToString() => FileName;
        public string Album { get; set; } = "";
        public string FileName { get; set; } = "";
        private string _filePath = "";
        public string FilePath
        {
            get => _filePath;
            set
            {
                if (_filePath == value) return;
                _filePath = value;
                OnPropertyChanged();
            }
        }
        public string FolderPath { get; set; } = "";
        // Original report values remain available even when an older display-only export is lossy.
        public string ImportedReportPath { get; set; } = "";
        public Dictionary<string, string>? ImportedReportFields { get; set; }
        public bool ImportedAudioUnavailable { get; set; }
        public bool ImportedDisplayValues { get; set; }
        private string? ReportValue(string label, string? alternative = null)
        {
            if (!ImportedDisplayValues || ImportedReportFields == null) return null;
            if (ImportedReportFields.TryGetValue(label, out string? value)) return value;
            if (alternative != null && ImportedReportFields.TryGetValue(alternative, out value)) return value;
            return null;
        }
        public int SampleRate { get; set; }
        public int BitsPerSample { get; set; }
        public string Duration { get; set; } = "";
        public double DurationSeconds { get; set; }
        public string FileSize { get; set; } = "";
        public long FileSizeBytes { get; set; }
        public int ReportedBitrate { get; set; }
        public int ActualBitrate { get; set; }
        public QualityEvidence? QualityEvidence { get; set; }
        public string QualitySummary => ReportValue("Quality Explanation") ?? QualityEvidence?.Summary
            ?? (!string.IsNullOrEmpty(ErrorMessage) ? ErrorMessage
                : "Quality explanation unavailable. Refresh this result to record the decision details.");
        public string QualityDetail => ReportValue("Quality Explanation") ?? QualityEvidence?.Detail ?? QualitySummary;
        public int EstimatedSourceBitrate { get; set; }
        public string Extension { get; set; } = "";
        public int EffectiveFrequency { get; set; }
        /// <summary>
        /// How steeply the spectrum falls across <see cref="EffectiveFrequency"/>, in dB.
        /// 0 means no discrete cutoff was found. A large value in a lossless container is the
        /// signature of an encoder lowpass that survived the conversion.
        /// </summary>
        public double CutoffDropDb { get; set; }
        // Temporary scan evidence. Only the final quality explanation goes into reports and the cache.
        internal sealed record QuietEdgeEvidence(int WallHz, double DropDb, int Windows);
        internal QuietEdgeEvidence? QuietEdge { get; set; }
        /// <summary>
        /// Sample rate the spectrum was actually measured at, which is the decoder's output rate
        /// and not always <see cref="SampleRate"/> (that one is what the container declares).
        /// DSD declares its 1-bit rate but decodes to PCM; Opus always decodes at 48 kHz. Comparing
        /// <see cref="EffectiveFrequency"/> against the wrong Nyquist is meaningless, so anything
        /// judging the cutoff must use this. 0 means unmeasured — fall back to SampleRate.
        /// </summary>
        public int AnalysisSampleRate { get; set; }
        /// <summary>
        /// MDCT frame-alignment peak ratio: how much denser the transform-coefficient holes are at
        /// the best sample alignment than at unrelated ones. 0 means the check did not run.
        ///
        /// Genuine lossless has no preferred alignment and sits near 1. A high value means the audio
        /// still carries an MDCT codec's quantisation grid, which is the one signature that survives
        /// when the encoder's lowpass was disabled and <see cref="CutoffDropDb"/> has nothing to show.
        /// See <see cref="Services.MdctAlignmentDetector"/> for what it cannot see.
        /// </summary>
        public double MdctPeakRatio { get; set; }
        /// <summary>Which transform matched — "aac-kbd" or "vorbis". Empty when the check did not run.</summary>
        public string MdctHypothesis { get; set; } = "";
        /// <summary>Sample offset of the winning alignment. Diagnostic only.</summary>
        public int MdctBestOffset { get; set; }
        public int Channels { get; set; }

        // File dates
        public DateTime DateModified { get; set; }
        public DateTime DateCreated { get; set; }

        // Clipping detection
        public bool HasClipping { get; set; }
        public double ClippingPercentage { get; set; }
        public long ClippingSamples { get; set; }
        public double MaxSampleLevel { get; set; } // 0.0 to 1.0 peak
        public double MaxSampleLevelDb { get; set; } // peak in dB
        public bool HasScaledClipping { get; set; } // clipping at reduced level
        public double ScaledClippingPercentage { get; set; }

        // BPM, Replay Gain, Frequency
        public int Bpm { get; set; }
        public double? ReportedBpm { get; set; }
        public BpmAnalysisResult? TempoAnalysis { get; set; }
        public AudioIntegrityResult? Integrity { get; set; }
        public AudioDefectResult? AudioDefects { get; set; }
        public string AudioDefectsDisplay => AudioDefects?.Summary ?? "Not checked";
        public string AudioDefectsDetails => AudioDefects?.Details ?? "Audio defect scanning has not been performed.";
        public double? DetectedBpm => TempoAnalysis?.Bpm;
        public string ReportedBpmDisplay => ReportedBpm?.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) ?? "-";
        public string DetectedBpmDisplay => DetectedBpm is { } bpm
            ? bpm.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + (TempoAnalysis?.Status == BpmDetectionStatus.Uncertain ? " ?" : "") : "-";
        public string BpmDetails => (TempoAnalysis?.Status == BpmDetectionStatus.Uncertain ? "Uncertain tempo estimate. " : "")
            + (TempoAnalysis?.Details ?? "Audio tempo detection has not been performed.")
            + (ReportedBpm == null && TempoAnalysis == null && Bpm > 0
                ? " Legacy BPM: " + Bpm.ToString(System.Globalization.CultureInfo.InvariantCulture) + ". Its source was not recorded." : "")
            + (ReportedBpm is { } reported && DetectedBpm is { } detected && Math.Abs(reported - detected) > detected * .03
                ? $" Reported BPM ({ReportedBpmDisplay}) differs from the audio estimate ({DetectedBpmDisplay})." : "")
            + (TempoAnalysis?.AlternateBpm is { } alternate ? " Alternative: " + alternate.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " BPM." : "");
        public string IntegrityDisplay => (Integrity?.Status ?? AudioIntegrityStatus.NotChecked) switch
        {
            AudioIntegrityStatus.NotChecked => "Not checked", _ => Integrity!.Status.ToString()
        };
        public string IntegrityDetails => Integrity == null ? "Deep integrity verification has not been performed."
            : Integrity.Checks + (string.IsNullOrEmpty(Integrity.Checks) ? "" : ". ") + Integrity.Details;

        private double _replayGain;
        public double ReplayGain
        {
            get => _replayGain;
            set { _replayGain = value; OnPropertyChanged(); OnPropertyChanged(nameof(ReplayGainDisplay)); }
        }

        private bool _hasReplayGain;
        public bool HasReplayGain
        {
            get => _hasReplayGain;
            set { _hasReplayGain = value; OnPropertyChanged(); OnPropertyChanged(nameof(ReplayGainDisplay)); }
        }

        // NOT a dominant/fundamental frequency despite the name — AudioAnalyzer assigns the
        // container's sample rate here, so this duplicates SampleRate. Left in place because the
        // scan cache persists it, but nothing should present it as a pitch measurement.
        public int Frequency { get; set; }

        // Error info for corrupt files
        public string ErrorMessage { get; set; } = "";

        // MQA detection
        private bool _isMqa;
        public bool IsMqa
        {
            get => _isMqa;
            set { if (_isMqa == value) return; _isMqa = value; OnPropertyChanged(); }
        }
        public bool IsMqaStudio { get; set; }
        public string MqaOriginalSampleRate { get; set; } = "";
        public string MqaEncoder { get; set; } = "";

        // Bit-depth / hi-res evidence and HDCD
        public ResolutionEvidence? Resolution { get; set; }
        public HdcdResult? Hdcd { get; set; }

        // "8D" spatial-motion detection (a stereo image circling the listener)
        private SpatialMotionResult? _spatialMotion;
        public SpatialMotionResult? SpatialMotion
        {
            get => _spatialMotion;
            set
            {
                _spatialMotion = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SpatialMotionDisplay));
                OnPropertyChanged(nameof(SpatialMotionDetails));
                OnPropertyChanged(nameof(Is8D));
                OnPropertyChanged(nameof(HasSpatialMotionResult));
                OnPropertyChanged(nameof(SurroundImmersiveDisplay));
                OnPropertyChanged(nameof(SurroundImmersiveDetail));
            }
        }

        // AI detection
        public bool IsAiGenerated { get; set; }
        public string AiSource { get; set; } = "";
        public List<string> AiSources { get; set; } = new();

        /// <summary>
        /// Marker-strength-weighted confidence (0–1) from <c>AiWatermarkDetector</c>. Strong,
        /// named-service or watermark markers score far higher than generic phrases, so this is
        /// not the same as "how many markers were found".
        /// </summary>
        public double AiConfidence { get; set; }

        /// <summary>
        /// Structured provenance, watermark, model, and heuristic observations. The legacy AI
        /// members above remain for compatibility, but new UI and exports should use this report.
        /// </summary>
        public AiDetectionReport AiEvidenceReport { get; set; } = new();

        private bool _isLocalAiPending;
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsLocalAiPending
        {
            get => _isLocalAiPending;
            set { _isLocalAiPending = value; OnPropertyChanged(); OnPropertyChanged(nameof(AiAssessmentDisplay)); }
        }

        // Experimental AI detection (spectral analysis)
        public bool ExperimentalAiSuspicious { get; set; }
        public double ExperimentalAiConfidence { get; set; }
        public List<string> ExperimentalAiFlags { get; set; } = new();

        /// <summary>
        /// COSMIC's answer for this file, when it gave one (a verdict, not a failure). COSMIC files
        /// its result as an evidence record like every other detector; this only finds it.
        /// </summary>
        private AiEvidenceRecord? CosmicVerdict => AiEvidenceReport.Evidence.FirstOrDefault(e =>
            e.DetectorId == Services.CosmicDetectionService.DetectorId
            && e.Outcome is AiEvidenceOutcome.Detected or AiEvidenceOutcome.NotDetected);

        // Album cover
        public bool HasAlbumCover { get; set; }

        // ALAC codec detected inside M4A container
        public bool IsAlac { get; set; }

        // Encoder family read out of a container that does not name one in its extension
        // (Matroska/WebM), e.g. "flac", "opus", "aac". Empty when unknown or not a container.
        // The quality verdict is keyed off this rather than the extension when it is set.
        public string ContainerCodec { get; set; } = "";

        // What the file really holds when its extension says otherwise ("MP3" in a .flac), else empty.
        public string ActualFormat { get; set; } = "";

        // Codec profile read from an MP4-family sample entry: the AAC object type ("AAC-LC",
        // "HE-AAC", "xHE-AAC", ...), "MPEG-H 3D Audio" or "IAMF". Display only; the quality
        // verdict keeps keying off ContainerCodec and the extension.
        public string CodecProfile { get; set; } = "";

        // Silence detection
        public double LeadingSilenceMs { get; set; }
        public double TrailingSilenceMs { get; set; }
        public int MidTrackSilenceGaps { get; set; } // number of gaps ≥ 500ms
        public double TotalMidSilenceMs { get; set; }
        public bool HasExcessiveSilence { get; set; }

        // These four checks have no result of their own to be missing, so a row records when one
        // was switched off or could not finish. False for rows that say nothing about it.
        public bool ClippingNotChecked { get; set; }
        public bool SilenceNotChecked { get; set; }
        public bool FakeStereoNotChecked { get; set; }
        public bool MqaNotChecked { get; set; }

        /// <summary>The names reports and the cache use for the checks above.</summary>
        public string[] GetChecksNotRun() => new[]
        {
            ClippingNotChecked ? "clipping" : "", SilenceNotChecked ? "silence" : "",
            FakeStereoNotChecked ? "fakeStereo" : "", MqaNotChecked ? "mqa" : ""
        }.Where(name => name.Length > 0).ToArray();

        public void SetChecksNotRun(IReadOnlyCollection<string> names)
        {
            ClippingNotChecked = names.Contains("clipping");
            SilenceNotChecked = names.Contains("silence");
            FakeStereoNotChecked = names.Contains("fakeStereo");
            MqaNotChecked = names.Contains("mqa");
        }

        // Dynamic Range
        public double DynamicRange { get; set; } // DR score (dB), 0 = not calculated
        public bool HasDynamicRange { get; set; }

        // Fake stereo detection
        public bool IsFakeStereo { get; set; }
        public string FakeStereoType { get; set; } = ""; // "Mono Duplicate", "Artificially Widened", ""
        // Pearson coefficient, -1.0–1.0 (1.0 = identical channels, negative = out of phase).
        // 0.0 also means "not measured" — there is no separate Has* flag for this one.
        public double StereoCorrelation { get; set; }

        // Cue sheet virtual track
        public bool IsCueVirtualTrack { get; set; }
        // Backing audio used for grouping and playback; the separate file path protects the sheet itself.
        public string CueSheetPath { get; set; } = "";
        public string CueSheetFilePath { get; set; } = "";
        public int CueTrackNumber { get; set; }

        // Track and disc numbers from the tags (0 = untagged); CUE tracks take theirs from the sheet.
        public int TrackNumber { get; set; }
        public int DiscNumber { get; set; }
        public TimeSpan CueStartTime { get; set; }
        public TimeSpan CueEndTime { get; set; } // Zero = end of file

        // True Peak (inter-sample, dBTP)
        public double TruePeakDbTP { get; set; } // e.g. -0.3 dBTP
        public bool HasTruePeak { get; set; }

        // Integrated LUFS (EBU R128)
        public double IntegratedLufs { get; set; } // e.g. -14.0 LUFS
        public bool HasLufs { get; set; }

        // Loudness Range (EBU Tech 3342), in LU. PLR is derived from true peak and LUFS.
        public double LoudnessRange { get; set; }
        public bool HasLoudnessRange { get; set; }

        // CD Rip Checker — verdict for the rip log found next to this file (cambia-scored)
        public int RipLogScore { get; set; } = -1; // 0–100 OPS score; -1 = no log
        public string RipLogVerdict { get; set; } = ""; // "Perfect", "Good", "Suspect", "Bad"
        public bool HasRipLog { get; set; }

        // Display properties
        public string DateModifiedDisplay => DateModified != default ? DateModified.ToString("yyyy-MM-dd HH:mm") : "-";
        public string DateCreatedDisplay => DateCreated != default ? DateCreated.ToString("yyyy-MM-dd HH:mm") : "-";
        // ".mka" alone does not say what is inside it, so name the codec when we managed to read it.
        public string FormatDisplay =>
            ActualFormat.Length > 0 ? $"{Extension} (actually {ActualFormat})"
            : IsAlac ? $"{Extension} (ALAC)"
            : ContainerCodec.Length > 0 ? $"{Extension} ({ContainerCodec.ToUpperInvariant()})"
            : AudioQualityChecker.Services.AudioCodecProfile.IsNotable(CodecProfile) ? $"{Extension} ({CodecProfile})"
            : Extension;
        public string SampleRateDisplay => ReportValue("Sample Rate") ?? (SampleRate > 0 ? $"{SampleRate:N0} Hz" : "-");
        public string BitsPerSampleDisplay => ReportValue("Bit Depth") ?? (BitsPerSample > 0 ? $"{BitsPerSample}-bit" : "-");
        public string ReportedBitrateDisplay => ReportValue("Reported Bitrate") ?? (ReportedBitrate > 0 ? $"{ReportedBitrate} kbps" : "-");
        public string ActualBitrateDisplay => ReportValue("Detected Bitrate", "Detected BR") ?? ReportValue("Actual Bitrate", "Actual BR") ?? (ActualBitrate > 0 ? $"{ActualBitrate} kbps" : "-");
        public string EffectiveFrequencyDisplay => ReportValue("Max Frequency", "Max Freq") ?? (EffectiveFrequency > 0 ? $"{EffectiveFrequency:N0} Hz" : "-");
        public string ChannelsDisplay => ReportValue("Channels") ?? (Channels > 0 ? (Channels == 1 ? "Mono" : Channels == 2 ? "Stereo" : $"{Channels}ch") : "-");
        public string ClippingDisplay
        {
            get
            {
                if (ReportValue("Clipping") is string saved) return saved;
                if (HasClipping) return $"YES ({ClippingPercentage:F2}%)";
                if (HasScaledClipping) return $"SCALED ({AudioQualityChecker.Services.DisplayText.Decibels(MaxSampleLevelDb)} dB, {ScaledClippingPercentage:F2}%)";
                return ClippingNotChecked ? "-" : "No";
            }
        }
        public string BpmDisplay => Bpm > 0 ? $"{Bpm}" : "-";
        public string ReplayGainDisplay => ReportValue("Replay Gain") ?? (HasReplayGain ? $"{ReplayGain:+0.00;-0.00;0.00} dB" : "-");
        public string FrequencyDisplay => Frequency > 0 ? $"{Frequency:N0} Hz" : "-";
        public string MqaDisplay => ReportValue("MQA") ?? (IsMqa ? (IsMqaStudio ? $"MQA Studio ({MqaOriginalSampleRate})" : $"MQA ({MqaOriginalSampleRate})") : MqaNotChecked ? "-" : "No");
        public string ResolutionDisplay => ReportValue("Resolution") ?? Resolution?.Summary ?? "-";
        public string HdcdDisplay => ReportValue("HDCD") ?? Hdcd?.Summary ?? "-";
        public bool IsHdcd => Hdcd?.Detected == true;
        public string ResolutionDetails => Resolution?.Details ?? "";
        public string HdcdDetails => Hdcd?.Details ?? "";
        public string SpatialMotionDisplay => ReportValue("8D") ?? SpatialMotion?.Summary ?? "-";
        public bool Is8D => SpatialMotion?.Detected == true;
        public string SpatialMotionDetails => SpatialMotion?.Details ?? "";
        public string SilenceDisplay
        {
            get
            {
                if (ReportValue("Silence") is string saved) return saved;
                if (!HasExcessiveSilence && LeadingSilenceMs < 1000 && TrailingSilenceMs < 1000 && MidTrackSilenceGaps == 0)
                    return SilenceNotChecked ? "-" : "OK";
                var parts = new List<string>();
                if (LeadingSilenceMs >= 1000) parts.Add($"Lead: {FormatMs(LeadingSilenceMs)}");
                if (TrailingSilenceMs >= 1000) parts.Add($"Trail: {FormatMs(TrailingSilenceMs)}");
                if (MidTrackSilenceGaps > 0) parts.Add($"{MidTrackSilenceGaps} gap{(MidTrackSilenceGaps > 1 ? "s" : "")} ({FormatMs(TotalMidSilenceMs)})");
                return parts.Count > 0 ? string.Join(" | ", parts) : "OK";
            }
        }
        public string FakeStereoDisplay => ReportValue("Fake Stereo") ?? (IsFakeStereo ? FakeStereoType : FakeStereoNotChecked ? "-" : "No");
        public string DynamicRangeDisplay => ReportValue("Dynamic Range") ?? (HasDynamicRange ? $"DR-{DynamicRange:F0}" : "-");
        public string TruePeakDisplay => ReportValue("True Peak") ?? (HasTruePeak ? $"{TruePeakDbTP:F1} dBTP" : "-");
        public string LufsDisplay => ReportValue("LUFS") ?? (HasLufs ? $"{IntegratedLufs:F1} LUFS" : "-");
        public string LraDisplay => ReportValue("LRA") ?? (HasLoudnessRange ? $"{LoudnessRange:F1} LU" : "-");
        /// <summary>Peak-to-Loudness Ratio: true peak minus integrated loudness.</summary>
        public bool HasPeakToLoudness => HasTruePeak && HasLufs;
        public double PeakToLoudness => Math.Round(TruePeakDbTP - IntegratedLufs, 1);
        public string PlrDisplay => ReportValue("PLR") ?? (HasPeakToLoudness ? $"{PeakToLoudness:F1} dB" : "-");
        public string RipLogDisplay => ReportValue("Rip Log") ?? (HasRipLog ? $"{RipLogVerdict} ({RipLogScore})" : "-");

        /// <summary>
        /// Tooltip clarifying that rip accuracy is judged from the ripper's LOG (via cambia), never
        /// inferred from the audio itself — so "no log" means "not verified", not "bad rip".
        /// </summary>
        public string RipLogTooltip => HasRipLog
            ? $"Rip log scored {RipLogVerdict} ({RipLogScore}/100) by cambia, read from the EAC / XLD / whipper log."
            : "No rip log found in this file's folder. Rip accuracy can only be verified from the ripper's log — it is never judged from the audio itself.";

        private static string FormatMs(double ms)
        {
            if (ms >= 60000) return $"{ms / 60000:F1}m";
            if (ms >= 1000) return $"{ms / 1000:F1}s";
            return $"{(int)ms}ms";
        }
        /// <summary>Three-state AI verdict: "Yes" (≥70% confidence), "Possible" (35–70%), or "No" (&lt;35% or no detector flagged).</summary>
        public string AiVerdict
        {
            get
            {
                if (!IsAnyAiDetected) return "No";
                double conf = AiCombinedConfidence;
                if (conf >= 70.0) return "Yes";
                if (conf >= 35.0) return "Possible";
                return "No";
            }
        }

        // How far each detector is allowed to move the verdict. These sources are not equally
        // trustworthy and must not be pooled as if they were: a watermark is verifiable evidence,
        // the COSMIC model is a trained statistical second opinion, and the spectral checks are
        // proxies for "sounds over-processed" — which heavily-limited human masters also trip.
        private const double WatermarkWeight = 1.0;
        private const double ModelWeight = 0.8;
        private const double SpectralWeight = 0.5;

        /// <summary>
        /// Combined confidence (0–100) that this file is AI generated.
        ///
        /// Detectors are combined with noisy-OR (<c>1 - Π(1 - pᵢ)</c>) rather than averaged.
        /// Averaging let weak evidence *drag down* strong evidence — a confirmed watermark next to
        /// a barely-triggered spectral flag scored lower than the watermark alone. Independent
        /// evidence should reinforce, so adding a signal can now only raise the score.
        ///
        /// Because the spectral detector is capped at <see cref="SpectralWeight"/>, heuristics on
        /// their own can reach "Possible" but never a confident "Yes". Only verifiable evidence or
        /// the trained model can accuse a file outright. <see cref="SelfCheck"/> pins that down.
        /// </summary>
        public double AiCombinedConfidence
        {
            get
            {
                // A model that listened to the whole file and found no AI signal outranks the
                // spectral proxy (see below).
                var model = CosmicVerdict;
                bool modelExonerates = model is { Outcome: AiEvidenceOutcome.NotDetected };

                double notAi = 1.0;
                if (IsAiGenerated)
                {
                    // Fall back to the reporting threshold for entries cached before AiConfidence
                    // existed, so a stale row degrades to "weakly detected" rather than to zero.
                    double conf = AiConfidence > 0 ? AiConfidence : 0.5;
                    notAi *= 1.0 - Clamp01(conf * WatermarkWeight);
                }
                if (model?.Confidence is double probability)
                    notAi *= 1.0 - Clamp01(probability * ModelWeight);

                // A model that actually listened to the file outranks a proxy heuristic, so when it
                // confidently says "human" the spectral term is dropped rather than fudged down.
                // Hard watermark evidence is deliberately left untouched by this.
                if (ExperimentalAiSuspicious && !modelExonerates)
                    notAi *= 1.0 - Clamp01(ExperimentalAiConfidence * SpectralWeight);

                return (1.0 - notAi) * 100.0;
            }
        }

        private static double Clamp01(double value) => value < 0 ? 0 : value > 1 ? 1 : value;

        /// <summary>
        /// True when the verdict rests on verifiable evidence — an embedded watermark, a named
        /// generator tag, or a C2PA manifest — rather than on heuristics alone. Worth surfacing:
        /// a spectral guess and a cryptographic watermark used to render identically.
        /// </summary>
        public bool HasVerifiableAiEvidence => IsAiGenerated
            || AiEvidenceReport.Evidence.Any(e => e.IsConfirmedEvidence);

        /// <summary>
        /// Evidence-precedence assessment. Negative detector results mean only that their own
        /// supported signal was not found; they never amount to a claim of human authorship.
        /// </summary>
        public AiAssessment AiAssessment
        {
            get
            {
                // Every detector — COSMIC and the spectral heuristics included — files an
                // AiEvidenceRecord, so the report is the single authority.
                var reported = AiEvidenceReport.Assessment;

                if (reported == Models.AiAssessment.Confirmed)
                    return Models.AiAssessment.Confirmed;

                // Cache entries created before the structured report existed retain the legacy
                // verified-marker meaning until they are refreshed. Only local records count: a
                // remote check filed later (COSMIC, OpenAI, Resemble) says nothing about the marker.
                if (IsAiGenerated && !AiEvidenceReport.Evidence.Any(e => !e.IsRemote))
                    return Models.AiAssessment.Confirmed;

                if (reported == Models.AiAssessment.Likely)
                    return Models.AiAssessment.Likely;

                // ExperimentalAiSuspicious is also reported as evidence; it stays here so a row
                // restored from an older cache still reaches its ceiling of Possible.
                if (reported == Models.AiAssessment.Possible || ExperimentalAiSuspicious)
                    return Models.AiAssessment.Possible;

                if (reported == Models.AiAssessment.NoSupportedSignal)
                    return Models.AiAssessment.NoSupportedSignal;

                return Models.AiAssessment.NotChecked;
            }
        }

        public string AiAssessmentDisplay
        {
            get
            {
                if (ReportValue("AI Assessment", "AI") is string saved) return saved;
                string pending = IsLocalAiPending ? " - local AI pending" : "";
                if (AiEvidenceReport.HasIntegrityWarning)
                    return "Invalid provenance - review" + pending;
                var evidence = AiEvidenceReport.Evidence.FirstOrDefault(e => e.IsConfirmedEvidence);
                if (evidence != null)
                {
                    string provider = evidence.Provider;
                    string signal = !string.IsNullOrWhiteSpace(evidence.Signal)
                        ? evidence.Signal : evidence.DetectorId;
                    string confidence = evidence.Confidence is double value ? $" ({value:P0})" : "";
                    return (evidence.Kind switch
                    {
                        Models.AiEvidenceKind.SignedProvenance =>
                            $"Verified provenance - {(provider.Length > 0 ? provider : signal)}",
                        Models.AiEvidenceKind.ProviderVerification =>
                            $"{(provider.Length > 0 ? provider + " " : "")}{signal} detected{confidence}",
                        Models.AiEvidenceKind.EmbeddedWatermark =>
                            $"Watermark detected - {signal}{(provider.Length > 0 ? $" ({provider})" : "")}{confidence}",
                        _ => $"Confirmed - {signal}{confidence}"
                    }) + pending;
                }
                if (IsLocalAiPending && AiAssessment is Models.AiAssessment.NoSupportedSignal or Models.AiAssessment.NotChecked)
                    return "Local AI pending";
                string display = AiAssessment switch
                {
                    Models.AiAssessment.Likely => LikelyDisplay(),
                    Models.AiAssessment.Possible => "Possible - indicator",
                    Models.AiAssessment.NoSupportedSignal => "No supported signal",
                    _ => "Not checked"
                };
                return IsLocalAiPending ? display + pending : AiEvidenceReport.Completeness is Models.AiScanCompleteness.Partial
                    or Models.AiScanCompleteness.Failed ? display + " - partial scan" : display;
            }
        }

        // The record that made the verdict "Likely" (a statistical model at or above 70%).
        private string LikelyDisplay()
        {
            var model = AiEvidenceReport.Evidence
                .Where(e => e.Outcome == AiEvidenceOutcome.Detected
                            && e.Strength == AiEvidenceStrength.Statistical && e.Confidence >= 0.70)
                .OrderByDescending(e => e.Confidence)
                .FirstOrDefault();
            string source = model is { Provider.Length: > 0 } ? model.Provider : "model";
            return model?.Confidence is double value ? $"Likely - {source} ({value:P0})" : $"Likely - {source}";
        }

        public int AiAssessmentSortRank => AiEvidenceReport.HasIntegrityWarning ? 600
            : AiAssessment == Models.AiAssessment.Confirmed ? 500
            : AiAssessment == Models.AiAssessment.Likely ? 400
            : AiAssessment == Models.AiAssessment.Possible ? 300
            : AiEvidenceReport.Completeness is Models.AiScanCompleteness.Partial
                or Models.AiScanCompleteness.Failed ? 200
            : AiAssessment == Models.AiAssessment.NoSupportedSignal ? 100
            : 0;

        public string AiEvidenceDetail
        {
            get
            {
                var parts = new List<string>();
                foreach (var evidence in AiEvidenceReport.Evidence)
                {
                    string source = !string.IsNullOrWhiteSpace(evidence.Provider)
                        ? evidence.Provider : evidence.DetectorId;
                    string signal = !string.IsNullOrWhiteSpace(evidence.Signal)
                        ? $"; {evidence.Signal}" : "";
                    string confidence = evidence.Confidence is double value
                        ? $"; confidence {value:P1}" : "";
                    string trust = evidence.SignatureValid is bool signature
                        ? $"; signature {(signature ? "valid" : "invalid")}, signer "
                          + (evidence.SignerTrusted == true ? "trusted" : "not trusted")
                        : "";
                    string regions = evidence.Regions.Count > 0
                        ? $"; regions {string.Join(", ", evidence.Regions.Take(6).Select(r => $"{r.StartSeconds:F1}-{r.EndSeconds:F1}s"))}"
                        : "";
                    // A negative result only rules out what was actually decoded, so state the
                    // coverage rather than letting "not detected" imply the whole file.
                    string scanned = evidence.ScannedRegions.Count > 0
                        ? $"; checked {evidence.ScannedRegions.Sum(r => r.EndSeconds - r.StartSeconds):F0}s"
                          + $" of {(DurationSeconds > 0 ? $"{DurationSeconds:F0}s" : "the file")}"
                          + $" across {evidence.ScannedRegions.Count} span(s)"
                        : "";
                    string detail = evidence.Details.Count > 0
                        ? $"; {string.Join("; ", evidence.Details)}" : "";
                    parts.Add($"{source}: {FormatEvidenceOutcome(evidence.Outcome)}"
                              + signal + confidence + trust + regions + scanned + detail);
                }
                if (ExperimentalAiSuspicious)
                    parts.Add($"Spectral heuristic: {ExperimentalAiConfidence:P0}");
                return parts.Count > 0
                    ? string.Join(Environment.NewLine, parts)
                    : "No AI provenance detector was run.";
            }
        }

        private static string FormatEvidenceOutcome(AiEvidenceOutcome outcome) => outcome switch
        {
            AiEvidenceOutcome.NotDetected => "not detected",
            AiEvidenceOutcome.NotRun => "not run",
            AiEvidenceOutcome.TimedOut => "timed out",
            AiEvidenceOutcome.Cancelled => "cancelled",
            _ => outcome.ToString().ToLowerInvariant()
        };

        /// <summary>Which tier of evidence the verdict rests on: "watermark", "model", or "heuristic".</summary>
        public string AiEvidenceKind =>
            HasVerifiableAiEvidence ? "watermark"
            : CosmicVerdict is { Outcome: AiEvidenceOutcome.Detected } ? "model"
            : ExperimentalAiSuspicious ? "heuristic"
            : "";

        /// <summary>
        /// Single-line display: "Yes - watermark (86%)" / "Possible - heuristic (52%)" / "No".
        /// Naming the evidence tier keeps a heuristic guess from reading like proof, and still fits
        /// one grid line.
        /// </summary>
        public string AiDisplay
        {
            get
            {
                string verdict = AiVerdict;
                if (verdict == "No") return "No";
                string kind = AiEvidenceKind;
                string tier = kind.Length > 0 ? $" - {kind}" : "";
                return $"{verdict}{tier} ({AiCombinedConfidence:F0}%)";
            }
        }

        /// <summary>True when AI verdict is Yes or Possible — used to drive row highlighting.</summary>
        public bool IsAiPossibleOrYes => AiAssessment is Models.AiAssessment.Confirmed
            or Models.AiAssessment.Likely
            or Models.AiAssessment.Possible;

        /// <summary>Compact confidence percentage for secondary display (kept for CLI/JSON use).</summary>
        public string AiConfidenceDisplay
        {
            get
            {
                if (!IsAnyAiDetected) return "";
                return $"{AiCombinedConfidence:F0}%";
            }
        }

        /// <summary>Detailed tooltip showing breakdown from each detection method.</summary>
        public string AiDetailTooltip
        {
            get
            {
                var parts = new List<string>();
                if (IsAiGenerated)
                    parts.Add($"Verified marker: {AiSource} ({AiConfidence:P0})");
                if (ExperimentalAiSuspicious)
                    parts.Add($"Heuristic — spectral ({ExperimentalAiConfidence:P0})");

                // Name the checks that fired. "Heuristic — spectral (52%)" tells a user nothing they
                // can act on or argue with; "Spectral grid peaks (Δf=118 Hz)" does. This tooltip is
                // the only place the WPF grid surfaces spectral evidence at all.
                if (ExperimentalAiFlags.Count > 0)
                    parts.Add($"Spectral checks: {string.Join(", ", ExperimentalAiFlags)}");
                if (CosmicVerdict is { } cosmic)
                {
                    string score = cosmic.Confidence is double p ? $" ({p:P0})" : "";
                    parts.Add(cosmic.Outcome == AiEvidenceOutcome.Detected
                        ? $"COSMIC: AI{(cosmic.Model.Length > 0 ? " — " + cosmic.Model : "")}{score}"
                        : $"COSMIC: not detected{score}");
                }
                return parts.Count > 0 ? string.Join(" + ", parts) : "No AI detected";
            }
        }

        /// <summary>
        /// True when ANY AI detector flagged this file (watermark, spectral, or COSMIC).
        /// </summary>
        public bool IsAnyAiDetected => IsAiPossibleOrYes;

        public void NotifyAiEvidenceChanged()
        {
            OnPropertyChanged(nameof(AiEvidenceReport));
            OnPropertyChanged(nameof(AiAssessment));
            OnPropertyChanged(nameof(AiAssessmentDisplay));
            OnPropertyChanged(nameof(AiAssessmentSortRank));
            OnPropertyChanged(nameof(AiEvidenceDetail));
            OnPropertyChanged(nameof(IsAiPossibleOrYes));
            OnPropertyChanged(nameof(IsAnyAiDetected));
            OnPropertyChanged(nameof(IsAiGenerated));
            OnPropertyChanged(nameof(AiSource));
            OnPropertyChanged(nameof(AiDisplay));
            OnPropertyChanged(nameof(AiCombinedConfidence));
            OnPropertyChanged(nameof(AiDetailTooltip));
        }

        // Favorites
        private bool _isFavorite;
        public bool IsFavorite
        {
            get => _isFavorite;
            set { _isFavorite = value; OnPropertyChanged(); }
        }

        private int _favoriteOrder;
        public int FavoriteOrder
        {
            get => _favoriteOrder;
            set { _favoriteOrder = value; OnPropertyChanged(); }
        }

        // Identity / user-state fields that a re-analysis must never overwrite — copying these
        // would change which row this is, or wipe the favorite star / cue association.
        private static readonly HashSet<string> NonAnalysisFields = new(StringComparer.Ordinal)
        {
            nameof(FilePath), nameof(FileName), nameof(FolderPath), nameof(Extension),
            nameof(ImportedReportPath), nameof(ImportedReportFields), nameof(ImportedAudioUnavailable),
            nameof(IsFavorite), nameof(FavoriteOrder),
            nameof(IsLocalAiPending),
            nameof(IsCueVirtualTrack), nameof(CueSheetPath), nameof(CueSheetFilePath), nameof(CueTrackNumber),
            nameof(CueStartTime), nameof(CueEndTime),
        };

        // Produced outside AudioAnalyzer.AnalyzeFile (cambia runs per folder), so a re-analysis
        // only ever carries the empty defaults. Copying them made Refresh erase rip-log verdicts.
        private static readonly HashSet<string> ExternallyProducedFields = new(StringComparer.Ordinal)
        {
            nameof(RipLogScore), nameof(RipLogVerdict), nameof(HasRipLog),
        };

        // Writable, non-identity scalar properties — the set a refresh may copy. Cached once.
        private static readonly PropertyInfo[] CopyableAnalysisProperties =
            typeof(AudioFileInfo)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0
                            && !NonAnalysisFields.Contains(p.Name)
                            && !ExternallyProducedFields.Contains(p.Name))
                .ToArray();

        /// <summary>
        /// Copies freshly re-analyzed values from <paramref name="other"/> into this row in place
        /// (so favorites, selection, sort, grouping and row identity are preserved). When
        /// <paramref name="onlyFields"/> is null every analysis field is copied; otherwise only the
        /// named properties are — used to fill a single newly-enabled column without touching the
        /// rest. Raises a blanket PropertyChanged so the grid's computed display columns refresh.
        /// </summary>
        public void CopyAnalysisFrom(AudioFileInfo other, IReadOnlyCollection<string>? onlyFields = null)
        {
            if (other == null) return;

            var previousReport = AiEvidenceReport;
            foreach (var prop in CopyableAnalysisProperties)
            {
                if (onlyFields != null && !onlyFields.Contains(prop.Name))
                    continue;
                prop.SetValue(this, prop.GetValue(other));
            }

            // Remote checks (COSMIC, OpenAI, Resemble) don't run during a re-analysis, so the fresh
            // report has none of them. Carry them over rather than losing them, or re-uploading.
            if (!ReferenceEquals(previousReport, AiEvidenceReport) && previousReport != null)
                AiEvidenceReport = AiEvidenceReport.WithRemoteEvidenceFrom(previousReport);

            // Empty/null name tells WPF "all bindings on this object may have changed", which
            // refreshes the display-only columns (BpmDisplay, MqaDisplay, …) that don't notify.
            OnPropertyChanged(string.Empty);
        }

        /// <summary>An independent copy for reports captured while the live row is changing.</summary>
        public AudioFileInfo CreateReportCopy()
        {
            var copy = (AudioFileInfo)MemberwiseClone();
            copy.PropertyChanged = null;
            copy.AiSources = new(AiSources);
            copy.ExperimentalAiFlags = new(ExperimentalAiFlags);
            copy.AiEvidenceReport = AiEvidenceReport.Copy();
            copy.DolbyAudio = DolbyAudio?.Copy();
            copy.TrueHd = TrueHd?.Copy();
            copy.AudioDefects = AudioDefects?.Copy();
            copy.ImportedReportFields = ImportedReportFields == null ? null : new(ImportedReportFields, StringComparer.OrdinalIgnoreCase);
            copy.QualityEvidence = QualityEvidence?.Copy();
            return copy;
        }

        /// <summary>Stamps the CD Rip Checker verdict for this row and refreshes its grid cell.</summary>
        public void SetRipLog(int score, string verdict)
        {
            RipLogScore = score;
            RipLogVerdict = verdict ?? "";
            HasRipLog = true;
            OnPropertyChanged(nameof(RipLogScore));
            OnPropertyChanged(nameof(RipLogVerdict));
            OnPropertyChanged(nameof(HasRipLog));
            OnPropertyChanged(nameof(RipLogDisplay));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
