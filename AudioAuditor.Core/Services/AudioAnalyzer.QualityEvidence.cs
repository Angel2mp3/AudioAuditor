using AudioQualityChecker.Abstractions;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

public static partial class AudioAnalyzer
{
    private static void ExplainQuality(AudioFileInfo info, IAnalysisSettings settings, string rule, string summary)
    {
        var measurements = new Dictionary<string, double>();
        void Add(string name, double value) { if (value > 0 && double.IsFinite(value)) measurements[name] = value; }
        Add("cutoffHz", info.EffectiveFrequency);
        Add("cutoffDropDb", info.CutoffDropDb);
        Add("analysisSampleRateHz", info.AnalysisSampleRate);
        Add("reportedBitrateKbps", info.ReportedBitrate);
        Add("analysisBitrateKbps", info.ActualBitrate);
        Add("estimatedSourceBitrateKbps", info.EstimatedSourceBitrate);
        Add("mdctAlignmentRatio", info.MdctPeakRatio);
        if (info.MdctPeakRatio > 0) Add("mdctSuspiciousRatio", MdctSuspiciousRatio);
        if (!IsLosslessFile(info) && info.ReportedBitrate > 0)
            Add("referenceCutoffHz", ExpectedCutoffForBitrate(info.ReportedBitrate, CodecFamily(info)));
        if (settings.FrequencyCutoffAllowEnabled) Add("cutoffAllowanceHz", settings.FrequencyCutoffAllowHz);
        info.QualityEvidence = new QualityEvidence
        {
            RuleId = rule, Summary = summary, Measurements = measurements,
            Limitations = new[] {
                "Spectral findings are estimates. A cutoff can also come from mastering, recording equipment, or the source material.",
                "Passing the supported checks does not prove a lossless origin. Estimated source bitrate is not a measured encoding history.",
                info.MdctPeakRatio > 0 ? "MDCT alignment checks only supported transform patterns. Different encoders or resampling can hide those patterns." : "" }
                .Where(s => s.Length > 0).ToArray(),
            NextSteps = new[] { info.Status == AudioStatus.Valid
                ? "Use the spectrogram or compare a known source if provenance matters."
                : "Inspect the spectrogram and compare a known source before replacing or deleting this recording." }
        };
    }
}
