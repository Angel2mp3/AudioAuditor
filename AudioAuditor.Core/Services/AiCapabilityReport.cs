namespace AudioQualityChecker.Services;

public enum AiCapabilityState
{
    /// <summary>Installed, verified, and usable right now.</summary>
    Ready,
    /// <summary>Supported, but its optional component is not installed.</summary>
    NotInstalled,
    /// <summary>Supported, but the user has not supplied a credential.</summary>
    NeedsKey,
    /// <summary>Supported, but suppressed because Offline Mode is on.</summary>
    DisabledOffline,
    /// <summary>The provider verifies on its own website; there is no API to call.</summary>
    WebOnly,
    /// <summary>The signal is real but no public decoder exists, or access is restricted.</summary>
    NoDecoder,
    /// <summary>Present but temporarily unusable (quota spent, verification failed).</summary>
    Unavailable
}

public sealed record AiCapabilityRow(
    string Name,
    string Group,
    string Signal,
    AiCapabilityState State,
    string Detail);

/// <summary>
/// Answers "what can this installation actually detect right now" by joining the static provider
/// registry to live component state. Lives in Core so the CLI can print the same table.
/// </summary>
public static class AiCapabilityReport
{
    public const string LocalGroup = "Local";
    public const string RemoteGroup = "Remote";
    public const string UnintegratedGroup = "Not integrated";

    /// <param name="offlineMode">
    /// Offline Mode lives in the WPF layer's ThemeManager, so front-ends pass it in rather than
    /// Core reaching upward for it.
    /// </param>
    public static IReadOnlyList<AiCapabilityRow> Build(bool offlineMode)
    {
        var rows = new List<AiCapabilityRow>();
        AddLocal(rows);
        AddRemote(rows, offlineMode);
        AddUnintegrated(rows);
        return rows;
    }

    private static void AddLocal(List<AiCapabilityRow> rows)
    {
        AiDetectorPackStatus pack = LocalNeuralDetectorPackService.GetStatus();
        string packDetail = pack.Available
            ? $"Decoded locally by the verified detector pack ({pack.Version})."
            : pack.Message;
        AiCapabilityState packState = pack.Available
            ? AiCapabilityState.Ready
            : LocalNeuralDetectorPackService.IsInstalled
                ? AiCapabilityState.Unavailable
                : AiCapabilityState.NotInstalled;

        rows.Add(new("Meta AudioSeal", LocalGroup, "AudioSeal watermark", packState, packDetail));
        // The open resemble-perth release implements v1, so saying "PerTh" unqualified here read
        // as full coverage while a v2-marked file came back negative.
        rows.Add(new("Resemble AI PerTh v1", LocalGroup, "PerTh v1 watermark", packState,
            pack.Available
                ? packDetail + " Decodes PerTh v1; v2 needs the remote Resemble check."
                : packDetail));

        // WavMark arrived in a later pack, so an installed-but-older pack must not be reported as
        // able to decode it.
        bool packHasWavMark = pack.Available
            && File.Exists(Path.Combine(
                LocalNeuralDetectorPackService.PackDirectory, "models", "wavmark-decoder.jit"));
        rows.Add(new("WavMark", LocalGroup, "WavMark watermark",
            packHasWavMark ? AiCapabilityState.Ready
            // A verified pack without the decoder is still "not installed" for WavMark; reusing
            // the pack's own state here would report Ready next to a detail saying otherwise.
            : pack.Available ? AiCapabilityState.NotInstalled
            : packState,
            packHasWavMark
                ? "Decoded locally in Thorough mode; its decoder is too slow for every scan."
                : pack.Available
                    // Not necessarily an older pack: WavMark is optional, and a current build can
                    // ship without the decoder while AudioSeal and PerTh are fully present.
                    ? "The installed detector pack does not include the WavMark decoder."
                    : packDetail));

        AiDetectorPackStatus c2pa = C2paProvenanceDetector.GetToolStatus();
        rows.Add(new("C2PA Content Credentials", LocalGroup, "Signed provenance",
            c2pa.Available ? AiCapabilityState.Ready : AiCapabilityState.NotInstalled,
            c2pa.Available
                ? $"Verified offline with the pinned {c2pa.Version} and trust-list snapshot."
                : c2pa.Message));

        rows.Add(new("Declared metadata and byte markers", LocalGroup, "Self-declared marker",
            AiCapabilityState.Ready,
            $"Always on. {AiWatermarkDetector.KnownMarkerCount} marker strings, filtered against "
            + "known DAW and encoder names."));
    }

    private static void AddRemote(List<AiCapabilityRow> rows, bool offlineMode)
    {
        bool hasOpenAiKey = false;
        try
        {
            hasOpenAiKey = !string.IsNullOrWhiteSpace(
                CredentialStore.Load().GetValueOrDefault(OpenAiProvenanceVerifier.CredentialKey, ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A unreadable credential file means "no key available", not a crash in a report screen.
        }

        rows.Add(new("OpenAI SynthID verification", RemoteGroup, "SynthID",
            offlineMode ? AiCapabilityState.DisabledOffline
            : hasOpenAiKey ? AiCapabilityState.Ready
            : AiCapabilityState.NeedsKey,
            offlineMode ? "Offline Mode is on, so no audio can leave this computer."
            : hasOpenAiKey ? "Ready. Each check uploads audio and asks for confirmation first."
            : "Add an OpenAI API key in Settings > Analysis > AI Detection."));

        bool hasResembleKey = false;
        try
        {
            hasResembleKey = !string.IsNullOrWhiteSpace(
                CredentialStore.Load().GetValueOrDefault(ResembleWatermarkVerifier.CredentialKey, ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable credential file means "no key available", not a crash in a report screen.
        }

        rows.Add(new("Resemble PerTh v1 + v2", RemoteGroup, "PerTh watermark",
            offlineMode ? AiCapabilityState.DisabledOffline
            : hasResembleKey ? AiCapabilityState.Ready
            : AiCapabilityState.NeedsKey,
            offlineMode ? "Offline Mode is on, so no audio can leave this computer."
            : hasResembleKey
                ? "Key configured. Direct Resemble upload requires consent to combined Detect and Watermark charges. "
                  + "Zero-retention mode is requested; detection results remain."
                : "Add your own Resemble API key in Settings > Analysis > AI Detection. "
                  + "Detect and Watermark access are required."));

        bool hasCosmicKey = false;
        try
        {
            hasCosmicKey = !string.IsNullOrWhiteSpace(
                CredentialStore.Load().GetValueOrDefault(CosmicDetectionService.CredentialKey, ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable credential file means "no key available", not a crash in a report screen.
        }

        rows.Add(new("COSMIC AI music detection", RemoteGroup, CosmicDetectionService.SignalName,
            offlineMode ? AiCapabilityState.DisabledOffline
            : hasCosmicKey ? AiCapabilityState.Ready
            : AiCapabilityState.NeedsKey,
            offlineMode ? "Offline Mode is on, so no audio can leave this computer."
            : hasCosmicKey
                ? "Ready. Each new recording uses one check from your COSMIC plan or credits; "
                  + "files you have checked before are free."
                : "Add your COSMIC API key in Settings > Analysis > AI Detection. "
                  + "Keys are created at cosmic.audio."));
    }

    /// <summary>
    /// Providers whose signals are real but that AudioAuditor cannot decode. Listing them is the
    /// point: it stops "No supported signal" from reading as "not AI".
    /// </summary>
    private static void AddUnintegrated(List<AiCapabilityRow> rows)
    {
        foreach (ProviderCapability provider in AiProviderCapabilityRegistry.All)
        {
            // OpenAI and Resemble already have live rows above; do not list them twice with
            // static text that cannot reflect Offline Mode or a missing key.
            if (provider.ProviderId is "openai" or "resemble") continue;

            rows.Add(new(provider.DisplayName, UnintegratedGroup, provider.Signal,
                provider.Availability switch
                {
                    ProviderDetectorAvailability.WebOnly => AiCapabilityState.WebOnly,
                    ProviderDetectorAvailability.Available => AiCapabilityState.Ready,
                    _ => AiCapabilityState.NoDecoder
                },
                provider.Note));
        }
    }

    public static string Describe(AiCapabilityState state) => state switch
    {
        AiCapabilityState.Ready => "Ready",
        AiCapabilityState.NotInstalled => "Not installed",
        AiCapabilityState.NeedsKey => "Needs a key",
        AiCapabilityState.DisabledOffline => "Offline Mode",
        AiCapabilityState.WebOnly => "Web only",
        AiCapabilityState.NoDecoder => "No decoder",
        _ => "Unavailable"
    };
}
