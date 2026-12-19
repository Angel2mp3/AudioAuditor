using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

public enum ProviderDetectorAvailability
{
    Available,
    Restricted,
    WebOnly,
    Announced,
    Unknown
}

public sealed record ProviderCapability(
    string ProviderId,
    string DisplayName,
    ProviderDetectorAvailability Availability,
    string Signal,
    string Note);

public static class AiProviderCapabilityRegistry
{
    public static IReadOnlyList<ProviderCapability> All { get; } = new[]
    {
        new ProviderCapability("openai", "OpenAI", ProviderDetectorAvailability.Available,
            "SynthID", "Official API verification is available with explicit upload consent."),
        new ProviderCapability("resemble", "Resemble AI", ProviderDetectorAvailability.Available,
            "PerTh watermark",
            "The managed API decodes PerTh v1 and v2 with the user's own key; the local pack decodes v1 only."),
        new ProviderCapability("elevenlabs", "ElevenLabs", ProviderDetectorAvailability.WebOnly,
            "Provider verifier", "The provider offers a web verifier but no supported app API."),
        new ProviderCapability("google", "Google", ProviderDetectorAvailability.WebOnly,
            "SynthID", "Audio verification is web-oriented; the documented detection API is not an audio decoder."),
        new ProviderCapability("microsoft", "Microsoft Azure Speech", ProviderDetectorAvailability.Restricted,
            "Azure Speech watermark", "Detection access is limited to eligible customers."),
        new ProviderCapability("suno-legacy", "Suno legacy", ProviderDetectorAvailability.Unknown,
            "Proprietary watermark", "A mark was disclosed, but no public decoder is available."),
        new ProviderCapability("suno-2026", "Suno 2026", ProviderDetectorAvailability.Announced,
            "Watermark/fingerprint", "Keep separate from the legacy signal until a detector is documented."),
        new ProviderCapability("udio", "Udio", ProviderDetectorAvailability.Unknown,
            "Unknown", "No reproducible public detector is known."),
        new ProviderCapability("mureka", "Mureka", ProviderDetectorAvailability.Unknown,
            "Unknown", "No reproducible public detector is known."),
        new ProviderCapability("soundverse", "Soundverse Trace", ProviderDetectorAvailability.Unknown,
            "Claimed watermark/fingerprint", "Do not treat marketing claims as a decoded signal.")
    };
}

public sealed record AiAudioSegment(double StartSeconds, double DurationSeconds);

public static class ProviderAudioSegmentPlanner
{
    public static IReadOnlyList<AiAudioSegment> Create(double durationSeconds)
    {
        if (durationSeconds <= 0) return Array.Empty<AiAudioSegment>();
        if (durationSeconds <= 60) return new[] { new AiAudioSegment(0, durationSeconds) };

        const double clip = 20;
        var starts = new[] { 0.10, 0.50, 0.90 }
            .Select(position => Math.Clamp(durationSeconds * position - clip / 2, 0, durationSeconds - clip))
            .Select(start => Math.Round(start, 3))
            .Distinct()
            .Select(start => new AiAudioSegment(start, clip))
            .ToArray();
        return starts;
    }
}

/// <summary>
/// A short-lived provider-specific grant. Front-ends may create it after a per-file confirmation
/// or from an explicitly enabled persistent batch preference; the grant itself is never reused.
/// </summary>
public sealed record RemoteVerificationConsent(
    string BatchId,
    string ProviderId,
    DateTime GrantedAtUtc,
    bool UploadApproved);

public interface IAiProviderVerifier
{
    string ProviderId { get; }
    Task<AiEvidenceRecord> VerifyAsync(
        string filePath,
        IReadOnlyList<AiAudioSegment> segments,
        CancellationToken cancellationToken = default);
}

public static class RemoteAiVerificationService
{
    public static async Task<AiEvidenceRecord> VerifyAsync(
        IAiProviderVerifier verifier,
        string filePath,
        double durationSeconds,
        RemoteVerificationConsent consent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        ArgumentNullException.ThrowIfNull(consent);

        if (!consent.UploadApproved
            || !consent.ProviderId.Equals(verifier.ProviderId, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(consent.BatchId)
            || DateTime.UtcNow - consent.GrantedAtUtc > TimeSpan.FromHours(1))
            throw new InvalidOperationException("Remote audio verification requires current, provider-specific batch consent.");

        var segments = ProviderAudioSegmentPlanner.Create(durationSeconds);
        if (segments.Count == 0)
            return new AiEvidenceRecord
            {
                DetectorId = verifier.ProviderId,
                Kind = AiEvidenceKind.ProviderVerification,
                Strength = AiEvidenceStrength.Authoritative,
                Outcome = AiEvidenceOutcome.Unsupported,
                IsRemote = true,
                CheckedAtUtc = DateTime.UtcNow,
                Details = new List<string> { "The audio duration is unavailable." }
            };

        var result = await verifier.VerifyAsync(filePath, segments, cancellationToken).ConfigureAwait(false);
        result.Kind = AiEvidenceKind.ProviderVerification;
        result.Strength = AiEvidenceStrength.Authoritative;
        result.IsRemote = true;
        result.CheckedAtUtc = DateTime.UtcNow;
        return result;
    }
}
