using System.Text.Json;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

public static partial class C2paProvenanceDetector
{
    internal static AiEvidenceRecord ParseToolJson(string json, string detectorVersion = "")
    {
        using var document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (!TryGetPropertyIgnoreCase(root, "active_manifest", out JsonElement active)
            || active.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            || (active.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(active.GetString())))
            return Record(AiEvidenceOutcome.NotDetected, "No C2PA manifest was found.", detectorVersion);

        JsonElement manifest = ResolveActiveManifest(root, active);
        var validationCodes = new List<string>();
        CollectValidationCodes(root, validationCodes);
        bool failed = validationCodes.Any(IsValidationFailure);
        bool signatureValid = validationCodes.Any(code =>
            code.Contains("claimSignature.validated", StringComparison.OrdinalIgnoreCase));
        bool signerTrusted = validationCodes.Any(code =>
            code.Contains("signingCredential.trusted", StringComparison.OrdinalIgnoreCase));
        bool isGenerative = TryGetGenerativeSourceType(manifest, out string sourceType);
        string signer = FirstNamedString(manifest, "issuer", "common_name", "commonName", "organization");

        var record = new AiEvidenceRecord
        {
            DetectorId = DetectorId,
            DetectorVersion = detectorVersion,
            Kind = AiEvidenceKind.SignedProvenance,
            Strength = AiEvidenceStrength.Cryptographic,
            Outcome = failed
                ? AiEvidenceOutcome.Invalid
                : isGenerative && signatureValid && signerTrusted
                    ? AiEvidenceOutcome.Detected
                    : isGenerative ? AiEvidenceOutcome.Unverified : AiEvidenceOutcome.NotDetected,
            Provider = signerTrusted ? MapProvider(signer) : "",
            Signal = isGenerative ? "C2PA generative provenance" : "C2PA provenance",
            SignatureValid = signatureValid,
            SignerTrusted = signerTrusted,
            Signer = signer,
            Model = FirstNamedString(manifest, "model", "model_name", "modelName"),
            ModelVersion = FirstNamedString(manifest, "model_version", "modelVersion", "version"),
            CheckedAtUtc = DateTime.UtcNow
        };

        foreach (string code in validationCodes.Distinct(StringComparer.OrdinalIgnoreCase))
            record.Details.Add(code);
        if (failed)
            record.Details.Insert(0, "The manifest or its asset binding did not validate.");
        else if (isGenerative && !signatureValid)
            record.Details.Insert(0, "Generative provenance is present, but the claim signature was not validated.");
        else if (isGenerative && !signerTrusted)
            record.Details.Insert(0, "Generative provenance is present, but the signer was not trusted.");
        else if (isGenerative)
            record.Details.Insert(0, $"Digital source type: {sourceType}");
        else
            record.Details.Insert(0, "The manifest does not identify generative processing.");
        return record;
    }
}
