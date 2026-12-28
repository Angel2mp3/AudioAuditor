using System;
using System.Collections.Generic;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Maps a column/feature name to the <see cref="AudioFileInfo"/> properties that analysis
    /// feature produces.
    ///
    /// Used when a detector is switched on after files are already loaded: re-analyse, then copy
    /// back only these fields so the newly enabled column fills in without disturbing values the
    /// user is already looking at.
    /// </summary>
    public static class AnalysisFeatureFields
    {
        /// <summary>
        /// Rip Log is not produced by <c>AudioAnalyzer.AnalyzeFile</c> — it comes from a
        /// per-folder cambia run — so callers give it its own backfill path.
        /// </summary>
        public const string RipLog = "Rip Log";

        private static readonly Dictionary<string, string[]> Map = new(StringComparer.OrdinalIgnoreCase)
        {
            ["BPM"] = new[] { nameof(AudioFileInfo.Bpm), nameof(AudioFileInfo.ReportedBpm), nameof(AudioFileInfo.TempoAnalysis) },
            ["Reported BPM"] = new[] { nameof(AudioFileInfo.Bpm), nameof(AudioFileInfo.ReportedBpm), nameof(AudioFileInfo.TempoAnalysis) },
            ["Detected BPM"] = new[] { nameof(AudioFileInfo.Bpm), nameof(AudioFileInfo.ReportedBpm), nameof(AudioFileInfo.TempoAnalysis) },
            ["Integrity"] = new[] { nameof(AudioFileInfo.Integrity) },
            ["Audio Defects"] = new[] { nameof(AudioFileInfo.AudioDefects) },
            ["TrueHD"] = new[] { nameof(AudioFileInfo.TrueHd), nameof(AudioFileInfo.TrueHdSelection), nameof(AudioFileInfo.DolbyAudio) },
            ["TrueHD / Atmos"] = new[] { nameof(AudioFileInfo.TrueHd), nameof(AudioFileInfo.TrueHdSelection), nameof(AudioFileInfo.DolbyAudio) },
            ["Surround / Immersive"] = new[] { nameof(AudioFileInfo.TrueHd), nameof(AudioFileInfo.TrueHdSelection), nameof(AudioFileInfo.DolbyAudio), nameof(AudioFileInfo.SpatialMotion) },
            ["DR"] = new[] { nameof(AudioFileInfo.DynamicRange), nameof(AudioFileInfo.HasDynamicRange) },
            ["True Peak"] = new[] { nameof(AudioFileInfo.TruePeakDbTP), nameof(AudioFileInfo.HasTruePeak) },
            ["LUFS"] = new[] { nameof(AudioFileInfo.IntegratedLufs), nameof(AudioFileInfo.HasLufs), nameof(AudioFileInfo.LoudnessRange), nameof(AudioFileInfo.HasLoudnessRange) },
            ["LRA"] = new[] { nameof(AudioFileInfo.IntegratedLufs), nameof(AudioFileInfo.HasLufs), nameof(AudioFileInfo.LoudnessRange), nameof(AudioFileInfo.HasLoudnessRange) },
            ["PLR"] = new[] { nameof(AudioFileInfo.IntegratedLufs), nameof(AudioFileInfo.HasLufs), nameof(AudioFileInfo.TruePeakDbTP), nameof(AudioFileInfo.HasTruePeak) },
            ["Silence"] = new[] { nameof(AudioFileInfo.SilenceNotChecked), nameof(AudioFileInfo.LeadingSilenceMs), nameof(AudioFileInfo.TrailingSilenceMs), nameof(AudioFileInfo.MidTrackSilenceGaps), nameof(AudioFileInfo.TotalMidSilenceMs), nameof(AudioFileInfo.HasExcessiveSilence) },
            ["Clipping"] = new[] { nameof(AudioFileInfo.ClippingNotChecked), nameof(AudioFileInfo.HasClipping), nameof(AudioFileInfo.ClippingPercentage), nameof(AudioFileInfo.ClippingSamples), nameof(AudioFileInfo.MaxSampleLevel), nameof(AudioFileInfo.MaxSampleLevelDb), nameof(AudioFileInfo.HasScaledClipping), nameof(AudioFileInfo.ScaledClippingPercentage) },
            ["Resolution"] = new[] { nameof(AudioFileInfo.Resolution) },
            ["HDCD"] = new[] { nameof(AudioFileInfo.Hdcd) },
            ["8D"] = new[] { nameof(AudioFileInfo.SpatialMotion) },
            ["MQA"] = new[] { nameof(AudioFileInfo.MqaNotChecked), nameof(AudioFileInfo.IsMqa), nameof(AudioFileInfo.IsMqaStudio), nameof(AudioFileInfo.MqaOriginalSampleRate), nameof(AudioFileInfo.MqaEncoder) },
            ["AI"] = new[] { nameof(AudioFileInfo.IsAiGenerated), nameof(AudioFileInfo.AiEvidenceReport), nameof(AudioFileInfo.AiSource), nameof(AudioFileInfo.AiSources), nameof(AudioFileInfo.AiConfidence), nameof(AudioFileInfo.ExperimentalAiSuspicious), nameof(AudioFileInfo.ExperimentalAiConfidence), nameof(AudioFileInfo.ExperimentalAiFlags) },
            ["Fake Stereo"] = new[] { nameof(AudioFileInfo.FakeStereoNotChecked), nameof(AudioFileInfo.IsFakeStereo), nameof(AudioFileInfo.FakeStereoType), nameof(AudioFileInfo.StereoCorrelation) },
        };

        /// <summary>
        /// The union of properties owned by <paramref name="featureHeaders"/>. Unknown headers
        /// contribute nothing, so an empty result means there is nothing to re-analyse for.
        /// </summary>
        public static HashSet<string> For(IEnumerable<string> featureHeaders)
        {
            var fields = new HashSet<string>(StringComparer.Ordinal);

            foreach (var header in featureHeaders)
                if (Map.TryGetValue(header, out var owned))
                    foreach (var name in owned)
                        fields.Add(name);

            return fields;
        }
    }
}
