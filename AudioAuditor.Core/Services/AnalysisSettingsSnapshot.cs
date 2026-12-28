using AudioQualityChecker.Abstractions;
using AudioQualityChecker.Models;
using System.Globalization;

namespace AudioQualityChecker.Services
{
    public sealed record AnalysisSettingsSnapshot : IAnalysisSettings
    {
        public bool EnableAudioDefects { get; init; }
        public AudioDefectSensitivity AudioDefectSensitivity { get; init; }
        public bool EnableIntegrityVerification { get; init; }
        public bool EnableBpmDetection { get; init; }
        public bool EnableExperimentalAi { get; init; }
        public bool EnableSilenceDetection { get; init; }
        public bool EnableFakeStereoDetection { get; init; }
        public bool EnableDynamicRange { get; init; }
        public bool EnableTruePeak { get; init; }
        public bool EnableLufs { get; init; }
        public bool EnableClippingDetection { get; init; }
        public bool EnableMqaDetection { get; init; }
        public bool EnableBitDepthAnalysis { get; init; } = true;
        public bool EnableHdcdDetection { get; init; }
        public bool Enable8DDetection { get; init; }
        public bool EnableDefaultAiDetection { get; init; }
        public AiDetectionMode AiDetectionMode { get; init; } = AiDetectionMode.Standard;
        public bool AlwaysFullAnalysis { get; init; }
        public bool FrequencyCutoffAllowEnabled { get; init; }
        public int FrequencyCutoffAllowHz { get; init; }
        public bool EnableMdctAlignmentCheck { get; init; }
        public bool FlagHiResUpsamplingAsFake { get; init; }
        public SilenceSettings Silence { get; init; } = new(false, 0.5, false, 5.0);
        public string CacheFingerprint => CreateCacheFingerprint();

        public static AnalysisSettingsSnapshot From(IAnalysisSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            // An immutable snapshot already carries the per-scan mode; do not replace it with
            // the process default when the analyzer or cache takes another snapshot.
            if (settings is AnalysisSettingsSnapshot snapshot) return snapshot;

            return new AnalysisSettingsSnapshot
            {
                EnableAudioDefects = settings.EnableAudioDefects,
                AudioDefectSensitivity = settings.AudioDefectSensitivity,
                EnableIntegrityVerification = settings.EnableIntegrityVerification,
                EnableBpmDetection = settings.EnableBpmDetection,
                EnableExperimentalAi = settings.EnableExperimentalAi,
                EnableSilenceDetection = settings.EnableSilenceDetection,
                EnableFakeStereoDetection = settings.EnableFakeStereoDetection,
                EnableDynamicRange = settings.EnableDynamicRange,
                EnableTruePeak = settings.EnableTruePeak,
                EnableLufs = settings.EnableLufs,
                EnableClippingDetection = settings.EnableClippingDetection,
                EnableMqaDetection = settings.EnableMqaDetection,
                EnableBitDepthAnalysis = settings.EnableBitDepthAnalysis,
                EnableHdcdDetection = settings.EnableHdcdDetection,
                Enable8DDetection = settings.Enable8DDetection,
                EnableDefaultAiDetection = settings.EnableDefaultAiDetection,
                AiDetectionMode = settings.AiDetectionMode,
                AlwaysFullAnalysis = settings.AlwaysFullAnalysis,
                FrequencyCutoffAllowEnabled = settings.FrequencyCutoffAllowEnabled,
                FrequencyCutoffAllowHz = settings.FrequencyCutoffAllowHz,
                EnableMdctAlignmentCheck = settings.EnableMdctAlignmentCheck,
                FlagHiResUpsamplingAsFake = settings.FlagHiResUpsamplingAsFake,
                Silence = settings.Silence
            };
        }

        private string CreateCacheFingerprint()
        {
            static string Bool(bool value) => value ? "1" : "0";
            static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

            return string.Join("|",
                // v9: Matroska/WebM are now classified by the codec inside the container and no
                // longer fall out as Unknown on a zero reported bitrate, so every cached .mka and
                // .webm verdict predates the analysis that now produces it.
                // v7: AI evidence is now typed and C2PA must validate cryptographically; old raw-marker
                // cache entries cannot retain their previous verified-watermark meaning.
                // v6: the analysis pass changed in four ways that all move verdicts, so nothing
                // cached under v5 can be trusted. Lossless verdicts now rest on the measured
                // steepness of the spectral edge rather than cutoff frequency alone (a 320 kbps
                // transcode in a lossless container used to read as Valid); the cutoff scan gained
                // a wall-detection fallback; the spectrum is taken per channel instead of from an
                // L+R sum; and the cutoff curves are chosen by codec family rather than by file
                // extension. Dynamic Range block selection changed in the same pass.
                // v5: BS.1770 channel weighting corrected for >2ch (LFE was weighted 1.41 and
                // excluded the right surround), so every cached 5.1 Integrated LUFS is wrong.
                // v4: AI scoring reworked (real marker confidence is now stored and combined with
                // noisy-OR instead of being re-derived from the marker count). Entries cached under
                // v3 have no AiConfidence, so they must be recomputed rather than trusted.
                // v10: old cache entries discarded album, decoded sample rate and MDCT details.
                // v11: full-file measurements now include audio beyond three minutes.
                // v13: continuous Windows analysis selects exact PCM windows instead of buffered seeks.
                "analysis-settings-v13",
                "tempo-revision=1",
                $"integrity={Bool(EnableIntegrityVerification)}",
                "truehd-managed=1",
                $"clip={Bool(EnableClippingDetection)}",
                $"mqa={Bool(EnableMqaDetection)}",
                $"defaultAi={Bool(EnableDefaultAiDetection)}",
                $"aiMode={AiDetectionMode}",
                $"localAiPack={LocalNeuralDetectorPackService.CacheIdentity}",
                "localAiCachePolicy=2",
                $"experimentalAi={Bool(EnableExperimentalAi)}",
                $"fakeStereo={Bool(EnableFakeStereoDetection)}",
                $"bpm={Bool(EnableBpmDetection)}",
                $"silence={Bool(EnableSilenceDetection)}",
                $"silenceMinGap={Bool(Silence.MinGapEnabled)}",
                $"silenceMinGapSeconds={Number(Silence.MinGapSeconds)}",
                $"silenceSkipEdges={Bool(Silence.SkipEdgesEnabled)}",
                $"silenceSkipEdgeSeconds={Number(Silence.SkipEdgeSeconds)}",
                $"dynamicRange={Bool(EnableDynamicRange)}",
                $"truePeak={Bool(EnableTruePeak)}",
                $"lufs={Bool(EnableLufs)}",
                $"alwaysFull={Bool(AlwaysFullAnalysis)}",
                $"cutoffAllow={Bool(FrequencyCutoffAllowEnabled)}",
                $"cutoffAllowHz={FrequencyCutoffAllowHz}",
                // Part of the key rather than a version bump: this one can move a verdict from Valid
                // to Unknown, but only while it is on. Keying it means turning it on recomputes, and
                // everyone who leaves it off keeps every cached verdict they already had.
                $"mdctAlign={Bool(EnableMdctAlignmentCheck)}",
                // Not a setting, but it changes what can be analyzed at all: ffmpeg is the decoder
                // for AAC/M4A, ALAC, WMA, APE, WavPack and friends. Without this, someone who
                // scanned before installing ffmpeg would keep being served the cached
                // "no decoder available" verdicts afterwards and conclude the install did nothing.
                $"ffmpeg={Bool(FfmpegDecoder.IsAvailable)}")
                + (Analysis.SequentialFileAnalysis.IsEnabled ? "|sequential-pcm=1" : "")
                + (EnableAudioDefects ? $"|defects={AudioDefectScanner.DetectorRevision}:{AudioDefectSensitivity}" : "")
                // Keyed only while on, like mdctAlign: switching either on recomputes, and anyone
                // who leaves them off keeps every cached verdict.
                + (EnableMqaDetection ? "|mqa-revision=1" : "")
                + (EnableTruePeak ? "|true-peak-revision=2" : "")
                + (EnableLufs ? "|lufs-revision=2" : "")
                + (EnableDynamicRange ? "|dr-revision=2" : "")
                + (EnableSilenceDetection && Silence.SkipEdgesEnabled ? "|silence-edges=2" : "")
                + (EnableBitDepthAnalysis ? "|resolution=1" : "")
                + (FlagHiResUpsamplingAsFake ? "|flagHiResUpsample=1" : "")
                + (EnableHdcdDetection ? "|hdcd=1" : "")
                + (Enable8DDetection ? $"|8d={Analysis.SpatialMotionContributor.Revision}" : "");
        }
    }
}
