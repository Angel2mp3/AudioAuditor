using System.Globalization;
using System.Text.Json.Serialization;

namespace AudioQualityChecker.Models;

/// <summary>The rule that produced a quality verdict, separate from AI provenance evidence.</summary>
public sealed record QualityEvidence
{
    public int SchemaVersion { get; init; } = 1;
    public string RuleId { get; init; } = "";
    public string Summary { get; init; } = "";
    public Dictionary<string, double> Measurements { get; init; } = new();
    public string[] Limitations { get; init; } = Array.Empty<string>();
    public string[] NextSteps { get; init; } = Array.Empty<string>();

    internal QualityEvidence Copy() => this with
    {
        Measurements = new(Measurements),
        Limitations = (string[])Limitations.Clone(),
        NextSteps = (string[])NextSteps.Clone()
    };

    [JsonIgnore]
    public string Detail => string.Join(Environment.NewLine + Environment.NewLine,
        new[] { Summary,
            string.Join(Environment.NewLine, Measurements.Select(p =>
                $"{MeasurementLabel(p.Key)}: {p.Value.ToString("0.###", CultureInfo.InvariantCulture)}")),
            string.Join(Environment.NewLine, Limitations),
            string.Join(Environment.NewLine, NextSteps) }.Where(s => !string.IsNullOrEmpty(s)));

    private static string MeasurementLabel(string key) => key switch
    {
        "cutoffHz" => "Frequency cutoff (Hz)",
        "cutoffDropDb" => "Cutoff drop (dB)",
        "analysisSampleRateHz" => "Decoded sample rate (Hz)",
        "reportedBitrateKbps" => "Reported bitrate (kbps)",
        "analysisBitrateKbps" => "Analysis bitrate (kbps)",
        "estimatedSourceBitrateKbps" => "Estimated source bitrate (kbps)",
        "mdctAlignmentRatio" => "MDCT alignment ratio",
        "mdctSuspiciousRatio" => "MDCT review threshold",
        "referenceCutoffHz" => "Codec reference cutoff (Hz)",
        "cutoffAllowanceHz" => "Configured frequency allowance (Hz)",
        _ => key
    };

    public bool Equals(QualityEvidence? other) => other is not null && SchemaVersion == other.SchemaVersion
        && RuleId == other.RuleId && Summary == other.Summary && Measurements.Count == other.Measurements.Count
        && Measurements.All(p => other.Measurements.TryGetValue(p.Key, out var value) && p.Value.Equals(value))
        && Limitations.SequenceEqual(other.Limitations) && NextSteps.SequenceEqual(other.NextSteps);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(SchemaVersion); hash.Add(RuleId); hash.Add(Summary);
        foreach (var item in Measurements.OrderBy(p => p.Key, StringComparer.Ordinal)) { hash.Add(item.Key); hash.Add(item.Value); }
        foreach (string item in Limitations) hash.Add(item);
        foreach (string item in NextSteps) hash.Add(item);
        return hash.ToHashCode();
    }
}
