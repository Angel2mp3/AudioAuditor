using AudioQualityChecker.Abstractions;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

public static partial class AudioAnalyzer
{
    /// <summary>Lossy audio saved under a lossless extension is not what it claims, whatever its spectrum looks like.</summary>
    private static void JudgeActualFormat(AudioFileInfo info, IAnalysisSettings settings)
    {
        if (info.ActualFormat.Length == 0 || !IsLosslessExtension(info.Extension)
            || AudioContentType.IsLossless(info.ActualFormat) != false) return;
        info.Status = AudioStatus.Fake;
        ExplainQuality(info, settings, "container.mismatch", FormatMismatch(info) + " That format is lossy.");
        info.QualityEvidence = info.QualityEvidence! with
        {
            Limitations = new[] { "This verdict comes from the file's contents, not from its sound." },
            NextSteps = new[] { "Rename the file to its real format, or replace it with a lossless copy." }
        };
    }

    private static void DescribeActualFormat(AudioFileInfo info)
    {
        if (info.ActualFormat.Length == 0) return;
        string note = FormatMismatch(info);
        if (info.QualityEvidence is { } quality && !quality.Summary.Contains(note, StringComparison.Ordinal))
            info.QualityEvidence = quality with { Summary = $"{quality.Summary} {note}" };
        if (info.Integrity is { } integrity && !integrity.Details.Contains(note, StringComparison.Ordinal))
            info.Integrity = integrity with { Details = $"{integrity.Details} {note}".Trim() };
    }

    private static string FormatMismatch(AudioFileInfo info) =>
        $"The file is named {info.Extension} but contains {info.ActualFormat} audio.";

    private static void ExplainQuality(AudioFileInfo info, IAnalysisSettings settings, string rule, string summary)
    {
        var measurements = new Dictionary<string, double>();
        void Add(string name, double value) { if (value > 0 && double.IsFinite(value)) measurements[name] = value; }
        Add("cutoffHz", info.EffectiveFrequency);
        Add("cutoffDropDb", info.CutoffDropDb);
        if (rule == "lossless.quiet-edge" && info.QuietEdge is { } edge)
        {
            Add("spectralWallHz", edge.WallHz);
            Add("spectralWallDropDb", edge.DropDb);
            Add("edgeWindows", edge.Windows);
            Add("sampledWindows", AnalysisSegments);
        }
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
