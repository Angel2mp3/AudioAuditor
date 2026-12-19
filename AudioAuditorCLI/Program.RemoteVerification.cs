using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    internal readonly record struct ScanProviderContext(AudioFileStamp? Source, string Fingerprint, ScanProviderEvidenceCache? Cache)
    {
        internal string ForProvider(string detector) =>
            $"{Fingerprint}|provider={detector}|rules={ScanCacheService.DetectorRulesRevision}|evidence=1";
    }

    static bool IsProviderSourceCurrent(AudioFileInfo row, ScanProviderContext context) =>
        context.Source is { } source && PathComparer.Equals(row.FilePath, source.Path) && source.IsCurrent();

    static bool TryReuseScanProvider(AudioFileInfo row, ScanProviderContext context, string detector)
    {
        if (AudioAuditorSettings.OfflineMode || !string.IsNullOrEmpty(row.ErrorMessage)
            || !IsProviderSourceCurrent(row, context)) return false;
        var evidence = context.Cache?.Get(context.Source!.Value, context.ForProvider(detector));
        if (evidence == null || evidence.DetectorId != detector) return false;
        row.AiEvidenceReport.Replace(evidence);
        return true;
    }

    internal static async Task CheckScanProviderAsync(AudioFileInfo row, ScanProviderContext context, string detector,
        Func<CancellationToken, Task<AiEvidenceRecord>> check, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsProviderSourceCurrent(row, context))
        {
            MarkChangedProviderSource(row);
            return;
        }
        if (!string.IsNullOrEmpty(row.ErrorMessage) || TryReuseScanProvider(row, context, detector)) return;
        var evidence = await check(token);
        token.ThrowIfCancellationRequested();
        if (!IsProviderSourceCurrent(row, context))
        {
            MarkChangedProviderSource(row);
            return;
        }
        row.AiEvidenceReport.Replace(evidence);
        if (evidence.DetectorId == detector && !IsExtractedScanPath(row.FilePath))
            context.Cache?.Remember(context.Source!.Value, context.ForProvider(detector), evidence);
    }

    static void MarkChangedProviderSource(AudioFileInfo row)
    {
        row.AiEvidenceReport.Evidence.RemoveAll(evidence => evidence.IsRemote);
        if (string.IsNullOrEmpty(row.ErrorMessage))
            row.ErrorMessage = "The recording was unavailable or changed during analysis.";
    }

    static bool TryCreateRemoteVerifiers(bool openAi, bool resemble, out List<IAiProviderVerifier> verifiers, out string error)
    {
        verifiers = new(); error = "";
        if (!openAi && !resemble) return true;
        if (AudioAuditorSettings.OfflineMode)
        {
            error = "Remote verification is disabled in offline mode.";
            return false;
        }
        var credentials = CredentialStore.Load();
        if (openAi)
        {
            string key = Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? "";
            if (string.IsNullOrWhiteSpace(key)) key = credentials.GetValueOrDefault(OpenAiProvenanceVerifier.CredentialKey, "");
            if (string.IsNullOrWhiteSpace(key)) { error = "OpenAI verification requires OPENAI_API_KEY or a key saved in Settings."; return false; }
            verifiers.Add(new OpenAiProvenanceVerifier(apiKey: () => key));
        }
        if (resemble)
        {
            string key = Environment.GetEnvironmentVariable("RESEMBLE_API_KEY") ?? "";
            if (string.IsNullOrWhiteSpace(key)) key = credentials.GetValueOrDefault(ResembleWatermarkVerifier.CredentialKey, "");
            if (string.IsNullOrWhiteSpace(key)) { error = "Resemble verification requires RESEMBLE_API_KEY or a key saved in Settings."; return false; }
            verifiers.Add(new ResembleWatermarkVerifier(apiKey: () => key));
        }
        return true;
    }

    static async Task VerifyRequestedProvidersAsync(AudioFileInfo row, IReadOnlyList<IAiProviderVerifier> verifiers,
        CancellationToken cancellationToken, ScanProviderContext? scan = null)
    {
        foreach (var verifier in verifiers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string detector = verifier.ProviderId == "openai" ? "openai-provenance-api" : "resemble-watermark-api";
            async Task<AiEvidenceRecord> Verify(CancellationToken token)
            {
                var consent = new RemoteVerificationConsent(Guid.NewGuid().ToString("N"), verifier.ProviderId, DateTime.UtcNow, true);
                try { return await RemoteAiVerificationService.VerifyAsync(verifier, row.FilePath, row.DurationSeconds, consent, token); }
                catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException or TimeoutException)
                {
                    return new()
                    {
                        DetectorId = detector, Provider = verifier.ProviderId, Outcome = AiEvidenceOutcome.Error,
                        Kind = AiEvidenceKind.ProviderVerification, Strength = AiEvidenceStrength.Authoritative,
                        IsRemote = true, CheckedAtUtc = DateTime.UtcNow,
                        Details = new() { "Provider verification could not be completed." }
                    };
                }
            }
            if (scan is { } context)
                await CheckScanProviderAsync(row, context, detector, Verify, cancellationToken);
            else
            {
                var result = await Verify(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                row.AiEvidenceReport.Replace(result);
            }
        }
    }
}
