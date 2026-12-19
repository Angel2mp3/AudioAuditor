using System.Text.Json.Serialization;

namespace AudioQualityChecker.Models;

public enum AiEvidenceKind
{
    SignedProvenance,
    EmbeddedWatermark,
    ProviderVerification,
    DeclaredMetadata,
    StatisticalModel,
    AcousticHeuristic
}

public enum AiEvidenceOutcome
{
    Detected,
    NotDetected,
    Unverified,
    Invalid,
    Unsupported,
    Unavailable,
    Error,
    NotRun,
    TimedOut,
    Cancelled
}

public enum AiEvidenceStrength
{
    Authoritative,
    Cryptographic,
    Statistical,
    Heuristic,
    SelfDeclared
}

public enum AiAssessment
{
    NotChecked,
    NoSupportedSignal,
    Possible,
    Likely,
    Confirmed
}

public enum AiScanCompleteness
{
    NotRun,
    Complete,
    Partial,
    Failed
}

public enum AiDetectionMode
{
    Fast,
    Standard,
    Thorough
}

public sealed class AiEvidenceRegion
{
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }
    public double? Confidence { get; set; }

    internal AiEvidenceRegion Copy() => (AiEvidenceRegion)MemberwiseClone();
}

public enum AiCoverageKind
{
    /// <summary>The detector never saw this span, so it has said nothing about it.</summary>
    NotChecked,
    CheckedClean,
    Watermarked
}

public readonly record struct AiCoverageSegment(
    double StartSeconds,
    double EndSeconds,
    AiCoverageKind Kind);

/// <summary>
/// Splits a file into runs of not-checked / checked-clean / watermarked for one detector.
/// Detectors sample a file rather than decode all of it, so rendering "not detected" without the
/// coverage behind it overstates what the detector actually ruled out.
/// </summary>
public static class AiCoverageTimeline
{
    public static IReadOnlyList<AiCoverageSegment> Build(
        AiEvidenceRecord evidence, double durationSeconds)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var segments = new List<AiCoverageSegment>();
        if (durationSeconds <= 0) return segments;

        List<(double Start, double End)> scanned = Merge(evidence.ScannedRegions, durationSeconds);
        List<(double Start, double End)> positive = Merge(evidence.Regions, durationSeconds);

        var boundaries = new SortedSet<double> { 0, durationSeconds };
        foreach ((double start, double end) in scanned.Concat(positive))
        {
            boundaries.Add(start);
            boundaries.Add(end);
        }

        double[] points = boundaries.ToArray();
        for (int i = 0; i + 1 < points.Length; i++)
        {
            double start = points[i], end = points[i + 1];
            if (end - start <= 1e-9) continue;
            double middle = (start + end) / 2;
            AiCoverageKind kind =
                positive.Any(p => p.Start <= middle && middle < p.End) ? AiCoverageKind.Watermarked
                : scanned.Any(s => s.Start <= middle && middle < s.End) ? AiCoverageKind.CheckedClean
                : AiCoverageKind.NotChecked;

            if (segments.Count > 0 && segments[^1].Kind == kind)
                segments[^1] = segments[^1] with { EndSeconds = end };
            else
                segments.Add(new AiCoverageSegment(start, end, kind));
        }
        return segments;
    }

    private static List<(double Start, double End)> Merge(
        IEnumerable<AiEvidenceRegion> regions, double durationSeconds)
    {
        var merged = new List<(double Start, double End)>();
        foreach ((double start, double end) in regions
                     .Where(region => region is not null)
                     .Select(region => (Start: Math.Clamp(region.StartSeconds, 0, durationSeconds),
                                        End: Math.Clamp(region.EndSeconds, 0, durationSeconds)))
                     .Where(span => span.End > span.Start)
                     .OrderBy(span => span.Start))
        {
            if (merged.Count > 0 && start <= merged[^1].End)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, end));
            else
                merged.Add((start, end));
        }
        return merged;
    }
}

/// <summary>
/// One detector's observation. A negative result applies only to <see cref="DetectorId"/> and
/// must never be interpreted as evidence that the file was made by a person.
/// </summary>
public sealed class AiEvidenceRecord
{
    public string DetectorId { get; set; } = "";
    public string DetectorVersion { get; set; } = "";
    public AiEvidenceKind Kind { get; set; }
    public AiEvidenceOutcome Outcome { get; set; }
    public AiEvidenceStrength Strength { get; set; }
    public string Provider { get; set; } = "";
    public string Signal { get; set; } = "";
    public double? Confidence { get; set; }
    public bool? SignatureValid { get; set; }
    public bool? SignerTrusted { get; set; }
    public string Signer { get; set; } = "";
    public string Model { get; set; } = "";
    public string ModelVersion { get; set; } = "";
    public string Payload { get; set; } = "";
    public string ContentSha256 { get; set; } = "";
    public DateTime CheckedAtUtc { get; set; }
    public bool IsRemote { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPending { get; set; }
    public string Attestation { get; set; } = "";
    public List<string> Details { get; set; } = new();

    /// <summary>Spans where this detector found its signal.</summary>
    public List<AiEvidenceRegion> Regions { get; set; } = new();

    /// <summary>
    /// Spans actually submitted to this detector. Empty means the coverage is unknown — it must
    /// never be read as "the whole file was checked". Detectors sample a file rather than decode
    /// all of it, so an empty <see cref="Regions"/> list only rules out the spans listed here.
    /// </summary>
    public List<AiEvidenceRegion> ScannedRegions { get; set; } = new();

    internal AiEvidenceRecord Copy()
    {
        var copy = (AiEvidenceRecord)MemberwiseClone();
        copy.Details = new(Details);
        copy.Regions = Regions.Select(region => region.Copy()).ToList();
        copy.ScannedRegions = ScannedRegions.Select(region => region.Copy()).ToList();
        return copy;
    }

    [JsonIgnore]
    public bool IsConfirmedEvidence =>
        Outcome == AiEvidenceOutcome.Detected
        && (Strength == AiEvidenceStrength.Authoritative
            || (Strength == AiEvidenceStrength.Cryptographic
                && SignatureValid == true
                && SignerTrusted == true));
}

public sealed class AiDetectionReport
{
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public List<AiEvidenceRecord> Evidence { get; set; } = new();

    internal AiDetectionReport Copy() => new()
    {
        SchemaVersion = SchemaVersion,
        Evidence = Evidence.Select(record => record.Copy()).ToList()
    };

    [JsonIgnore]
    public AiScanCompleteness Completeness
    {
        get
        {
            if (Evidence.Any(e => e.IsPending)) return AiScanCompleteness.Partial;
            if (Evidence.Count == 0
                || Evidence.All(e => e.Outcome is AiEvidenceOutcome.NotRun
                                                   or AiEvidenceOutcome.Unavailable
                                                   or AiEvidenceOutcome.Unsupported))
                return AiScanCompleteness.NotRun;

            bool hasFailure = Evidence.Any(e => e.Outcome is AiEvidenceOutcome.Error
                                                          or AiEvidenceOutcome.TimedOut
                                                          or AiEvidenceOutcome.Cancelled);
            bool hasResult = Evidence.Any(e => e.Outcome is AiEvidenceOutcome.Detected
                                                         or AiEvidenceOutcome.NotDetected
                                                         or AiEvidenceOutcome.Unverified
                                                         or AiEvidenceOutcome.Invalid);
            if (hasFailure && hasResult) return AiScanCompleteness.Partial;
            if (hasResult && Evidence.Any(e => e.IsRemote && e.Outcome == AiEvidenceOutcome.NotRun))
                return AiScanCompleteness.Partial;
            if (hasFailure) return AiScanCompleteness.Failed;
            return AiScanCompleteness.Complete;
        }
    }

    [JsonIgnore]
    public bool HasIntegrityWarning =>
        Evidence.Any(e => e.Outcome == AiEvidenceOutcome.Invalid);

    /// <summary>Stable severity used by front-ends instead of sorting enum ordinals.</summary>
    [JsonIgnore]
    public int SortRank => HasIntegrityWarning ? 600
        : Assessment == AiAssessment.Confirmed ? 500
        : Assessment == AiAssessment.Likely ? 400
        : Assessment == AiAssessment.Possible ? 300
        : Completeness is AiScanCompleteness.Partial or AiScanCompleteness.Failed ? 200
        : Assessment == AiAssessment.NoSupportedSignal ? 100
        : 0;

    [JsonIgnore]
    public AiAssessment Assessment
    {
        get
        {
            if (Evidence.Any(e => e.IsConfirmedEvidence))
                return AiAssessment.Confirmed;

            if (Evidence.Any(e => e.Outcome == AiEvidenceOutcome.Detected
                                  && e.Strength == AiEvidenceStrength.Statistical
                                  && e.Confidence >= 0.70))
                return AiAssessment.Likely;

            if (Evidence.Any(e => e.Outcome is AiEvidenceOutcome.Detected
                                               or AiEvidenceOutcome.Unverified))
                return AiAssessment.Possible;

            if (Evidence.Any(e => e.Outcome is AiEvidenceOutcome.NotDetected
                                           or AiEvidenceOutcome.Invalid))
                return AiAssessment.NoSupportedSignal;

            return AiAssessment.NotChecked;
        }
    }

    public void Add(AiEvidenceRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        Evidence.Add(record);
    }

    /// <summary>
    /// Files <paramref name="record"/> as its detector's only record. A file can be re-checked in
    /// one session, and two rows from one detector would double-count in the evidence window.
    /// </summary>
    public void Replace(AiEvidenceRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        Evidence.RemoveAll(e => e.DetectorId == record.DetectorId);
        Evidence.Add(record);
    }

    /// <summary>
    /// True when a remote check ran but did not produce an answer. Such a row must not be cached:
    /// a bad API key or an outage would otherwise keep returning the old error after it is fixed.
    /// </summary>
    [JsonIgnore]
    public bool HasRemoteFailure =>
        Evidence.Any(e => e.IsRemote && e.Outcome is AiEvidenceOutcome.Error
                                                  or AiEvidenceOutcome.TimedOut
                                                  or AiEvidenceOutcome.Cancelled
                                                  or AiEvidenceOutcome.Unavailable);

    /// <summary>
    /// A copy of this report plus <paramref name="previous"/>'s remote records for detectors this
    /// report has no record of. A local re-analysis produces no remote evidence, so this is how a
    /// refresh keeps it.
    /// </summary>
    public AiDetectionReport WithRemoteEvidenceFrom(AiDetectionReport previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        var merged = new AiDetectionReport { SchemaVersion = SchemaVersion, Evidence = new(Evidence) };
        foreach (var record in previous.Evidence)
            if (record.IsRemote && !Evidence.Any(e => e.DetectorId == record.DetectorId))
                merged.Evidence.Add(record);
        return merged;
    }

    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(this, obj)) return true;
        if (obj is not AiDetectionReport other
            || SchemaVersion != other.SchemaVersion
            || Evidence.Count != other.Evidence.Count)
            return false;

        for (int i = 0; i < Evidence.Count; i++)
            if (!EvidenceEquals(Evidence[i], other.Evidence[i]))
                return false;
        return true;
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(SchemaVersion);
        foreach (var evidence in Evidence)
        {
            hash.Add(evidence.DetectorId, StringComparer.Ordinal);
            hash.Add(evidence.DetectorVersion, StringComparer.Ordinal);
            hash.Add(evidence.Kind);
            hash.Add(evidence.Outcome);
            hash.Add(evidence.IsPending);
            hash.Add(evidence.Strength);
            hash.Add(evidence.Provider, StringComparer.Ordinal);
            hash.Add(evidence.Signal, StringComparer.Ordinal);
        }
        return hash.ToHashCode();
    }

    private static bool EvidenceEquals(AiEvidenceRecord left, AiEvidenceRecord right) =>
        left.DetectorId == right.DetectorId
        && left.DetectorVersion == right.DetectorVersion
        && left.Kind == right.Kind
        && left.Outcome == right.Outcome
        && left.Strength == right.Strength
        && left.Provider == right.Provider
        && left.Signal == right.Signal
        && left.Confidence == right.Confidence
        && left.SignatureValid == right.SignatureValid
        && left.SignerTrusted == right.SignerTrusted
        && left.Signer == right.Signer
        && left.Model == right.Model
        && left.ModelVersion == right.ModelVersion
        && left.Payload == right.Payload
        && left.ContentSha256 == right.ContentSha256
        && left.IsRemote == right.IsRemote
        && left.IsPending == right.IsPending
        && left.Attestation == right.Attestation
        && left.Details.SequenceEqual(right.Details, StringComparer.Ordinal)
        && RegionsEqual(left.Regions, right.Regions)
        && RegionsEqual(left.ScannedRegions, right.ScannedRegions);

    private static bool RegionsEqual(
        IReadOnlyList<AiEvidenceRegion> left,
        IReadOnlyList<AiEvidenceRegion> right)
    {
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
            if (left[i].StartSeconds != right[i].StartSeconds
                || left[i].EndSeconds != right[i].EndSeconds
                || left[i].Confidence != right[i].Confidence)
                return false;
        return true;
    }
}
