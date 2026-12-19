using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

/// <summary>Validates C2PA manifests with a digest-pinned official verifier running offline.</summary>
public static partial class C2paProvenanceDetector
{
    public const string DetectorId = "c2pa";
    internal const string PinnedVersion = "c2patool 0.27.15";
    internal const string WindowsX64Sha256 = "4FC8581B51A5539F002EDEB4A5C2300615DDB3FAB5B05EE5BFF7EE24FFC08C91";
    internal const string TrustListSha256 = "75CACC98B79ECAC33713C7ECFB58D4A0EF383F3C1F886E7409F9E37E8664AEA5";
    internal const string SettingsSha256 = "36E8DB81BF5B39E795184F1435ED7BB30FE11A05A1D68928ABF7A35DB9F8EE06";

    private static AiEvidenceRecord Record(AiEvidenceOutcome outcome, string detail, string version = "") =>
        new()
        {
            DetectorId = DetectorId,
            DetectorVersion = version,
            Kind = AiEvidenceKind.SignedProvenance,
            Outcome = outcome,
            Strength = AiEvidenceStrength.Cryptographic,
            Signal = "C2PA provenance",
            CheckedAtUtc = DateTime.UtcNow,
            Details = new List<string> { detail }
        };
}
