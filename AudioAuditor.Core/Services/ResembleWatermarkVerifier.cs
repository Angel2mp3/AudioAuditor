using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

/// <summary>Opt-in direct Resemble Detect + Watermark upload using the user's own key.</summary>
public sealed class ResembleWatermarkVerifier : IAiProviderVerifier
{
    public const string CredentialKey = "ResembleApiKey";
    public const string CurrentConsentVersion = "direct-detect-watermark-1";
    // Keep the existing application limit rather than expanding upload consent.
    public const long MaxUploadBytes = 25L * 1024 * 1024;
    private const string DetectUrl = "https://app.resemble.ai/api/v2/detect";
    private const int MaxResponseBytes = 1024 * 1024;
    private static readonly HttpClient DirectHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private static readonly HashSet<string> DirectFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".mp3", ".m4a", ".ogg", ".aac", ".flac", ".amr", ".3gp", ".3gpp"
    };
    private readonly HttpClient _http;
    private readonly Func<string> _apiKey;
    private readonly string _detectEndpoint;

    public ResembleWatermarkVerifier(HttpClient? httpClient = null, Func<string>? apiKey = null,
        string? stageEndpoint = null, string? detectEndpoint = null)
    {
        _http = httpClient ?? DirectHttp;
        _apiKey = apiKey ?? (() => CredentialStore.Load().GetValueOrDefault(CredentialKey, ""));
        _detectEndpoint = detectEndpoint ?? DetectUrl;
        // Retain the parameter for source compatibility; staging is retired.
        _ = stageEndpoint;
    }

    public string ProviderId => "resemble";

    public async Task<AiEvidenceRecord> VerifyAsync(string filePath,
        IReadOnlyList<AiAudioSegment> segments, CancellationToken cancellationToken = default)
    {
        if (AudioAuditorSettings.OfflineMode)
            return Result(AiEvidenceOutcome.Unavailable, new[] { "Resemble verification is disabled in Offline Mode." });
        string key = _apiKey();
        if (string.IsNullOrWhiteSpace(key))
            return Result(AiEvidenceOutcome.Unavailable, new[] { "A Resemble API key has not been configured." });
        if (!string.Equals(_detectEndpoint, DetectUrl, StringComparison.Ordinal))
            return Result(AiEvidenceOutcome.Unavailable, new[] { "Resemble requires its official direct-upload endpoint." });
        string extension = Path.GetExtension(filePath);
        if (!DirectFormats.Contains(extension))
            return Result(AiEvidenceOutcome.Unsupported, new[] { "This audio format is not supported by Resemble direct upload." });

        CancellationToken onlineSession = AudioAuditorSettings.OnlineSessionToken;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, onlineSession);
        budget.CancelAfter(TimeSpan.FromSeconds(120));
        CancellationToken token = budget.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length == 0)
                return Result(AiEvidenceOutcome.Unsupported, new[] { "The audio file is empty." });
            if (stream.Length > MaxUploadBytes)
                return Result(AiEvidenceOutcome.Unsupported, new[] { "AudioAuditor limits Resemble uploads to 25 MB." });
            using var form = new MultipartFormDataContent();
            var file = new StreamContent(stream);
            file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            // The provider needs an extension, but not the original filename or local path.
            form.Add(file, "file", "audio" + extension.ToLowerInvariant());
            form.Add(new StringContent("true"), "detect_watermark");
            form.Add(new StringContent("true"), "zero_retention_mode");
            foreach (string flag in new[] { "intelligence", "audio_source_tracing", "visualize", "signal" })
                form.Add(new StringContent("false"), flag);
            using var request = Request(HttpMethod.Post, DetectUrl, key);
            request.Headers.TryAddWithoutValidation("Prefer", "wait");
            request.Content = form;
            byte[] json;
            token.ThrowIfCancellationRequested();
            using (HttpResponseMessage response = await _http.SendAsync(request,
                       HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) return HttpFailure(response.StatusCode);
                json = await ReadLimitedAsync(response.Content, token).ConfigureAwait(false);
            }

            Guid? jobId = null;
            while (true)
            {
                using JsonDocument document = JsonDocument.Parse(json);
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("item", out JsonElement item) || item.ValueKind != JsonValueKind.Object)
                    return Result(AiEvidenceOutcome.Error, new[] { "Resemble returned no detection job." });
                if (!item.TryGetProperty("zero_retention_mode", out JsonElement retention)
                    || retention.ValueKind != JsonValueKind.True)
                    return Result(AiEvidenceOutcome.Error, new[] { "Resemble did not confirm the requested zero-retention mode. No retry was submitted." });
                if (jobId is Guid expected && (!Guid.TryParse(Text(item, "uuid"), out Guid actual) || actual != expected))
                    return Result(AiEvidenceOutcome.Error, new[] { "Resemble returned a different detection job." });
                string status = Text(item, "status");
                if (status == "failed")
                    return Result(AiEvidenceOutcome.Error, new[] { "Resemble could not complete the detection job." });
                bool watermarkPending = item.TryGetProperty("watermark", out JsonElement watermark)
                    && watermark.ValueKind == JsonValueKind.Object
                    && Text(watermark, "status") is "pending" or "processing";
                if (status != "processing" && status != "pending" && !watermarkPending)
                    return Parse(json);
                if (!Guid.TryParse(Text(item, "uuid"), out Guid id))
                    return Result(AiEvidenceOutcome.Error, new[] { "Resemble returned an invalid detection identifier." });
                jobId ??= id;
                await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                using var poll = Request(HttpMethod.Get, DetectUrl + "/" + jobId.Value.ToString(), key);
                using HttpResponseMessage polled = await _http.SendAsync(poll,
                    HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (!polled.IsSuccessStatusCode) return HttpFailure(polled.StatusCode);
                json = await ReadLimitedAsync(polled.Content, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            bool offline = onlineSession.IsCancellationRequested;
            return Result(cancellationToken.IsCancellationRequested ? AiEvidenceOutcome.Cancelled
                    : offline ? AiEvidenceOutcome.Unavailable : AiEvidenceOutcome.Error,
                new[] { cancellationToken.IsCancellationRequested ? "The Resemble check was cancelled."
                    : offline ? "Resemble verification is disabled in Offline Mode."
                    : "The Resemble check timed out. No retry was submitted." });
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or UnauthorizedAccessException)
        {
            // Exception messages may include a local path or provider response data.
            return Result(AiEvidenceOutcome.Error, new[] { "The Resemble request could not be completed. No retry was submitted." });
        }
    }

    private static HttpRequestMessage Request(HttpMethod method, string url, string apiKey)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return request;
    }

    private static AiEvidenceRecord HttpFailure(HttpStatusCode status) => Result(
        status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.PaymentRequired
            or HttpStatusCode.TooManyRequests ? AiEvidenceOutcome.Unavailable : AiEvidenceOutcome.Error,
        new[] { status switch
        {
            HttpStatusCode.Unauthorized => "Resemble rejected the API key.",
            HttpStatusCode.Forbidden => "This Resemble key does not have the required Detect and Watermark access.",
            HttpStatusCode.PaymentRequired => "The Resemble account cannot cover the combined Detect and Watermark charges.",
            HttpStatusCode.TooManyRequests => "Resemble rate-limited this key.",
            _ => $"Resemble rejected the request (HTTP {(int)status}). No retry was submitted."
        }});

    internal static AiEvidenceRecord Parse(byte[] json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
            return Result(AiEvidenceOutcome.Error, new[] { "Resemble returned an invalid response." });
        JsonElement item = root.TryGetProperty("item", out JsonElement inner) ? inner : root;
        if (item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty("watermark", out JsonElement watermark)
            || watermark.ValueKind != JsonValueKind.Object || Text(watermark, "status") != "completed")
            return Result(AiEvidenceOutcome.Error, new[] { "Resemble returned no completed watermark analysis." });

        if (!watermark.TryGetProperty("metrics", out JsonElement metrics)
            || metrics.ValueKind != JsonValueKind.Object)
            return Result(AiEvidenceOutcome.Error,
                new[] { "Resemble returned no detection metrics." });

        var details = new List<string>();
        bool detected = false;
        bool anySucceeded = false;
        bool anyFailed = false;
        string matchedVersion = "";
        double? confidence = null;

        if (metrics.TryGetProperty("model_results", out JsonElement models)
            && models.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement model in models.EnumerateArray())
            {
                if (model.ValueKind != JsonValueKind.Object) { anyFailed = true; continue; }
                string version = Text(model, "model_version");
                if (version is not ("perth_v1" or "perth_v2")) { anyFailed = true; continue; }
                string status = Text(model, "status");
                bool? hit = model.TryGetProperty("detected", out JsonElement detectedNode)
                            && detectedNode.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? detectedNode.GetBoolean()
                    : null;
                double? score = model.TryGetProperty("confidence", out JsonElement scoreNode)
                                && scoreNode.ValueKind == JsonValueKind.Number
                    ? scoreNode.GetDouble()
                    : null;

                string label = version.Length > 0 ? version : "unknown model";
                if (!string.Equals(status, "succeeded", StringComparison.OrdinalIgnoreCase) || hit is null)
                {
                    anyFailed = true;
                    string error = Text(model, "error");
                    details.Add(error.Length > 0
                        ? $"{label}: did not complete — {error}"
                        : $"{label}: did not complete.");
                    continue;
                }

                anySucceeded = true;
                if (hit == true)
                {
                    detected = true;
                    if (matchedVersion.Length == 0) matchedVersion = version;
                    confidence ??= score;
                    details.Add(score is double value
                        ? $"{label}: watermark detected ({value:P0})."
                        : $"{label}: watermark detected.");
                }
                else
                {
                    details.Add($"{label}: no watermark detected.");
                }
            }
        }

        if (metrics.TryGetProperty("coverage_complete", out JsonElement coverage)
            && coverage.ValueKind == JsonValueKind.False)
        {
            anyFailed = true;
            details.Add("Resemble reported that it did not cover the whole asset.");
        }

        details.Add("Audio and your API key were sent only to Resemble. Zero-retention mode was requested; "
                    + "Resemble deletes submitted media after analysis, while detection results remain. "
                    + "The request runs Detect plus Watermark analysis and can incur both charges.");

        if (detected)
            return Result(AiEvidenceOutcome.Detected, details, matchedVersion, confidence);
        if (!anySucceeded)
            return Result(AiEvidenceOutcome.Error, details);
        // One version failing is a partial answer, not a clean one: say the check is unverified
        // rather than reporting a negative the request did not earn.
        return Result(anyFailed ? AiEvidenceOutcome.Unverified : AiEvidenceOutcome.NotDetected,
            details, matchedVersion, confidence);
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static async Task<byte[]> ReadLimitedAsync(
        HttpContent content, CancellationToken cancellationToken)
    {
        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > MaxResponseBytes)
                throw new IOException("The Resemble response exceeded the safety limit.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static AiEvidenceRecord Result(
        AiEvidenceOutcome outcome,
        IEnumerable<string> details,
        string modelVersion = "",
        double? confidence = null) => new()
    {
        DetectorId = "resemble-watermark-api",
        DetectorVersion = "v2-direct-1",
        Kind = AiEvidenceKind.ProviderVerification,
        // Ranked with the local pack's decoded watermarks rather than below them: it is the same
        // signal, decoded by the technology's author. RemoteAiVerificationService sets this too
        // when the check is routed through it. PerTh's encoder is open source, so a hit still
        // establishes the watermark family rather than a Resemble product.
        Strength = AiEvidenceStrength.Authoritative,
        Outcome = outcome,
        Provider = "Resemble AI",
        Signal = "PerTh watermark",
        Model = "PerTh",
        ModelVersion = modelVersion,
        Confidence = confidence,
        IsRemote = true,
        CheckedAtUtc = DateTime.UtcNow,
        Details = details.Take(16).ToList()
    };
}
