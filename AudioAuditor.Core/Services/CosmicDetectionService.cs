using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

/// <summary>
/// COSMIC (cosmic.audio) AI-music detection through its public API, with the user's own
/// <c>csk_</c> API key.
///
/// Flow per file, as the API contract defines it: request an upload slot, PUT the audio to the
/// slot's URL, submit the analysis naming the slot, then poll until the job ends. The slot flow is
/// used for every file because the platform caps a multipart request body at 32 MiB while COSMIC
/// accepts lossless files up to 90 MiB.
///
/// The result is a statistical model's verdict, so it is recorded as
/// <see cref="AiEvidenceKind.StatisticalModel"/> evidence: it can make a file "Possible" or
/// "Likely", never "Confirmed".
/// </summary>
public sealed class CosmicDetectionService
{
    public const string ProviderId = "cosmic";
    public const string DetectorId = "cosmic";
    public const string CredentialKey = "CosmicApiKey";
    public const string ProviderName = "COSMIC";
    public const string SignalName = "COSMIC model";

    public const string SiteUrl = "https://cosmic.audio/";
    public const string AccountUrl = "https://cosmic.audio/account.html";
    public const string PricingUrl = "https://cosmic.audio/pricing.html";
    public const string PrivacyUrl = "https://cosmic.audio/privacy.html";
    public const string ApiDocsUrl = "https://cosmic.audio/api.html";

    // The service's own limits (GET /v1/capabilities). Checked here so an over-limit file is
    // refused before it is uploaded, rather than after.
    public const long MaxLosslessBytes = 90L * 1024 * 1024;
    public const long MaxLossyBytes = 25L * 1024 * 1024;
    public const double MinDurationSeconds = 20;
    public const double MaxDurationSeconds = 600;

    // Extensions the upload-slot endpoint accepts, and which of them get the lossless limit.
    private static readonly HashSet<string> LosslessExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".flac", ".wav", ".aiff", ".aif", ".ape", ".wv", ".tta", ".tak", ".m4a", ".mka" };
    private static readonly HashSet<string> LossyExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".aac", ".ogg", ".opus", ".wma", ".mpc", ".ac3", ".webm" };

    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromMinutes(10) };

    private readonly Func<string> _apiKey;
    private readonly CancellationToken _onlineSession = AudioAuditorSettings.OnlineSessionToken;
    private readonly HttpClient _http;
    private readonly Uri _base;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _jobTimeout;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <param name="apiKey">Read at call time, so a key changed in Settings applies to the next file.</param>
    /// <param name="baseUri">The API origin. Only tests point this anywhere but cosmic.audio.</param>
    public CosmicDetectionService(
        Func<string> apiKey,
        HttpClient? http = null,
        Uri? baseUri = null,
        TimeSpan? pollInterval = null,
        TimeSpan? jobTimeout = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _apiKey = apiKey ?? throw new ArgumentNullException(nameof(apiKey));
        _http = http ?? SharedHttp;
        _base = baseUri ?? new Uri(SiteUrl);
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(1.5);
        _jobTimeout = jobTimeout ?? TimeSpan.FromMinutes(10);
        _delay = delay ?? Task.Delay;
    }

    /// <summary>Whether COSMIC accepts this file type at all.</summary>
    public static bool AcceptsExtension(string path)
    {
        string ext = Path.GetExtension(path);
        return LosslessExtensions.Contains(ext) || LossyExtensions.Contains(ext);
    }

    /// <summary>
    /// Analyses one file and returns exactly one evidence record: COSMIC's verdict, or the reason
    /// there isn't one. Only cancellation of <paramref name="cancellationToken"/> throws.
    /// </summary>
    public async Task<AiEvidenceRecord> AnalyzeAsync(
        string filePath, double durationSeconds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (AudioAuditorSettings.OfflineMode || _onlineSession.IsCancellationRequested)
            return Failure(AiEvidenceOutcome.Unavailable, "COSMIC verification is disabled in Offline Mode. Start a new check after returning online.");
        var callerCancellation = cancellationToken;
        using var onlineCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _onlineSession);
        cancellationToken = onlineCancellation.Token;
        string key = (_apiKey() ?? "").Trim();
        if (key.Length == 0)
            return Failure(AiEvidenceOutcome.Unavailable,
                "Add your COSMIC API key in Settings > Analysis to check files with COSMIC.");

        string ext = Path.GetExtension(filePath);
        if (!AcceptsExtension(filePath))
            return Failure(AiEvidenceOutcome.Unsupported,
                $"COSMIC does not accept {(ext.Length > 0 ? ext.ToLowerInvariant() : "this type of")} files.");

        long size;
        try { size = new FileInfo(filePath).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(AiEvidenceOutcome.Error, "The file could not be read.");
        }

        long limit = LosslessExtensions.Contains(ext) ? MaxLosslessBytes : MaxLossyBytes;
        if (size <= 0)
            return Failure(AiEvidenceOutcome.Unsupported, "The file is empty.");
        if (size > limit)
            return Failure(AiEvidenceOutcome.Unsupported,
                $"The file is larger than COSMIC's {limit / (1024 * 1024)} MiB limit for this format.");
        if (durationSeconds > 0 && durationSeconds < MinDurationSeconds)
            return Failure(AiEvidenceOutcome.Unsupported,
                $"COSMIC needs at least {MinDurationSeconds:0} seconds of audio to give a verdict.");
        if (durationSeconds > MaxDurationSeconds)
            return Failure(AiEvidenceOutcome.Unsupported, "COSMIC accepts recordings up to ten minutes long.");

        // One key per attempt: a retry inside this call is recognised as the same operation, but a
        // later re-check of the same file is a new one (a used upload slot cannot be reused).
        string idempotencyKey = "aa-" + Guid.NewGuid().ToString("N");
        string? jobId = null;
        try
        {
            using JsonDocument slot = await SendJsonAsync(HttpMethod.Post, "v1/uploads", key, idempotencyKey,
                new { name = Path.GetFileName(filePath), bytes = size, content_type = ContentTypeFor(ext) },
                cancellationToken).ConfigureAwait(false);
            string uploadId = slot.RootElement.GetProperty("upload_id").GetString() ?? "";
            string uploadUrl = slot.RootElement.GetProperty("upload_url").GetString() ?? "";
            if (uploadId.Length == 0 || !IsAllowedUploadUrl(uploadUrl))
                return Failure(AiEvidenceOutcome.Error, "COSMIC returned an upload slot this app cannot use.");

            slot.RootElement.TryGetProperty("upload_headers", out JsonElement uploadHeaders);
            await PutAudioAsync(uploadUrl, filePath, ContentTypeFor(ext), uploadHeaders, cancellationToken).ConfigureAwait(false);

            using JsonDocument job = await SendJsonAsync(HttpMethod.Post, "v1/analyses", key, idempotencyKey + "-a",
                new { upload_id = uploadId, profile = "auto", localized_scan = false },
                cancellationToken).ConfigureAwait(false);
            jobId = job.RootElement.GetProperty("id").GetString();
            if (string.IsNullOrEmpty(jobId))
                return Failure(AiEvidenceOutcome.Error, "COSMIC did not return an analysis id.");

            return await PollAsync(jobId, key, durationSeconds, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerCancellation.IsCancellationRequested)
        {
            // Cancelling also removes the job's audio on the service.
            if (jobId != null) await TryDeleteAsync(jobId, key).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (_onlineSession.IsCancellationRequested)
        {
            return Failure(AiEvidenceOutcome.Unavailable, "COSMIC verification stopped because Offline Mode was enabled.");
        }
        catch (CosmicRefusal refusal)
        {
            return Failure(refusal.Outcome, refusal.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            // Deliberately generic: exception text can carry the upload URL, which is a credential.
            return Failure(AiEvidenceOutcome.Error,
                "COSMIC could not be reached. Check your connection and try again.");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException
            or FormatException or ArgumentException)
        {
            return Failure(AiEvidenceOutcome.Error, "COSMIC sent a reply this version of AudioAuditor does not understand.");
        }
    }

    private async Task<AiEvidenceRecord> PollAsync(
        string jobId, string key, double durationSeconds, CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow + _jobTimeout;
        while (true)
        {
            using JsonDocument job = await SendJsonAsync(HttpMethod.Get,
                "v1/analyses/" + Uri.EscapeDataString(jobId), key, null, null, cancellationToken).ConfigureAwait(false);
            JsonElement root = job.RootElement;
            string state = root.TryGetProperty("state", out var s) ? s.GetString() ?? "" : "";
            switch (state)
            {
                case "complete":
                    if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                        return Failure(AiEvidenceOutcome.Error, "COSMIC finished without a result.");
                    return FromResult(result, durationSeconds);
                case "failed":
                    return Failure(AiEvidenceOutcome.Error, "COSMIC could not analyse this file"
                        + (root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String
                            ? ": " + e.GetString() : "."));
                case "cancelled":
                    return Failure(AiEvidenceOutcome.Cancelled, "The COSMIC analysis was cancelled.");
            }

            if (DateTime.UtcNow >= deadline)
            {
                await TryDeleteAsync(jobId, key).ConfigureAwait(false);
                return Failure(AiEvidenceOutcome.TimedOut, "COSMIC took too long to answer.");
            }
            await _delay(_pollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Maps an <c>AnalysisResult</c> (COSMIC schema 1.1) to one evidence record.</summary>
    internal static AiEvidenceRecord FromResult(JsonElement result, double durationSeconds)
    {
        JsonElement cosmic = result.GetProperty("cosmic");
        string verdict = Str(cosmic, "verdict");
        string headline = result.TryGetProperty("summary", out var summary) ? Str(summary, "headline") : "";
        double? probability = Num(cosmic, "ai_probability");

        AiEvidenceOutcome outcome = verdict switch
        {
            "ai" => AiEvidenceOutcome.Detected,
            "not_detected" => AiEvidenceOutcome.NotDetected,
            // Under 20 s COSMIC refuses to judge; that is never a negative finding.
            "insufficient_duration" => AiEvidenceOutcome.Unsupported,
            _ => AiEvidenceOutcome.Unavailable
        };

        var details = new List<string>();
        if (headline.Length > 0) details.Add(headline);
        if (outcome is AiEvidenceOutcome.Detected or AiEvidenceOutcome.NotDetected && probability is double p)
            details.Add($"AI probability {Percent(p)}");
        string reason = Str(cosmic, "reason");
        if (reason.Length > 0 && outcome is not (AiEvidenceOutcome.Detected or AiEvidenceOutcome.NotDetected))
            details.Add(reason);

        string guess = Str(cosmic, "provider_guess");
        bool weakGuess = cosmic.TryGetProperty("provider_weak_or_ood", out var weak) && weak.ValueKind == JsonValueKind.True;
        if (outcome == AiEvidenceOutcome.Detected && guess.Length > 0 && !weakGuess)
        {
            double? guessConfidence = Num(cosmic, "provider_confidence");
            details.Add("Most similar generator: " + guess
                + (guessConfidence is double g ? $" ({Percent(g)})" : ""));
        }
        if (result.TryGetProperty("reused", out var reused) && reused.ValueKind == JsonValueKind.Object)
            details.Add("This recording was checked before. New submissions use the account's normal allowance or credits.");
        if (outcome == AiEvidenceOutcome.NotDetected)
            details.Add("Not detected means COSMIC found no AI signal. It is not proof a person made the track.");

        string release = Str(cosmic, "model_release");
        string sha = result.TryGetProperty("file", out var file) ? Str(file, "sha256") : "";
        double? decoded = result.TryGetProperty("file", out var f2) ? Num(f2, "decoded_duration_seconds") : null;
        double span = decoded is > 0 ? decoded.Value : durationSeconds;

        var record = new AiEvidenceRecord
        {
            DetectorId = DetectorId,
            DetectorVersion = release.Length > 0 ? release : "cosmic/v1",
            Kind = AiEvidenceKind.StatisticalModel,
            Strength = AiEvidenceStrength.Statistical,
            Outcome = outcome,
            Provider = ProviderName,
            Signal = SignalName,
            Confidence = outcome is AiEvidenceOutcome.Detected or AiEvidenceOutcome.NotDetected ? probability : null,
            Model = outcome == AiEvidenceOutcome.Detected && !weakGuess ? guess : "",
            ModelVersion = release,
            ContentSha256 = sha,
            IsRemote = true,
            CheckedAtUtc = DateTime.UtcNow,
            Details = details
        };
        // COSMIC hears the whole recording; a positive verdict is about the track, not a passage.
        if (span > 0 && outcome is AiEvidenceOutcome.Detected or AiEvidenceOutcome.NotDetected)
            record.ScannedRegions.Add(new AiEvidenceRegion { StartSeconds = 0, EndSeconds = span });
        return record;
    }

    public static AiEvidenceRecord Failure(AiEvidenceOutcome outcome, string reason) => new()
    {
        DetectorId = DetectorId,
        DetectorVersion = "cosmic/v1",
        Kind = AiEvidenceKind.StatisticalModel,
        Strength = AiEvidenceStrength.Statistical,
        Outcome = outcome,
        Provider = ProviderName,
        Signal = SignalName,
        IsRemote = true,
        CheckedAtUtc = DateTime.UtcNow,
        Details = string.IsNullOrWhiteSpace(reason) ? new List<string>() : new List<string> { reason }
    };

    // ── HTTP ──

    /// <summary>
    /// One API call with the key. 429/503 with a short Retry-After are retried a few times (a
    /// pending-job limit clears in seconds); every other refusal becomes a <see cref="CosmicRefusal"/>.
    /// </summary>
    private async Task<JsonDocument> SendJsonAsync(HttpMethod method, string path, string key,
        string? idempotencyKey, object? body, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            EnsureOnline(cancellationToken);
            using var request = new HttpRequestMessage(method, new Uri(_base, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (idempotencyKey != null) request.Headers.Add("Idempotency-Key", idempotencyKey);
            if (body != null)
                request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

            EnsureOnline(cancellationToken);
            using HttpResponseMessage response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
                return JsonDocument.Parse(text.Length == 0 ? "{}" : text);

            TimeSpan? retryAfter = RetryAfter(response);
            if ((response.StatusCode == HttpStatusCode.TooManyRequests || response.StatusCode == HttpStatusCode.ServiceUnavailable
                 || response.StatusCode == HttpStatusCode.Conflict)
                && retryAfter is { } wait && wait <= TimeSpan.FromSeconds(60) && attempt < 3)
            {
                await _delay(wait, cancellationToken).ConfigureAwait(false);
                continue;
            }
            throw Refusal(response.StatusCode, text, retryAfter);
        }
    }

    private async Task PutAudioAsync(string uploadUrl, string filePath, string contentType,
        JsonElement uploadHeaders, CancellationToken cancellationToken)
    {
        EnsureOnline(cancellationToken);
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, useAsync: true);
        // No Authorization header: the slot URL is its own credential (a signed storage URL rejects
        // a second one), and the API key must not travel to the storage host.
        using var request = new HttpRequestMessage(HttpMethod.Put, uploadUrl) { Content = new StreamContent(stream) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        request.Content.Headers.ContentLength = stream.Length;
        if (uploadHeaders.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            if (uploadHeaders.ValueKind != JsonValueKind.Object)
                throw new CosmicRefusal(AiEvidenceOutcome.Error, "COSMIC returned invalid upload headers.");
            foreach (JsonProperty header in uploadHeaders.EnumerateObject())
            {
                // Only signed upload headers belong here; never send API identity to storage.
                string name = header.Name;
                if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Host", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    || header.Value.ValueKind != JsonValueKind.String)
                    throw new CosmicRefusal(AiEvidenceOutcome.Error, "COSMIC returned invalid upload headers.");
                string value = header.Value.GetString()!;
                if (value.Contains('\r') || value.Contains('\n'))
                    throw new CosmicRefusal(AiEvidenceOutcome.Error, "COSMIC returned invalid upload headers.");
                bool added;
                if (name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                {
                    request.Content.Headers.Remove(name);
                    added = request.Content.Headers.TryAddWithoutValidation(name, value);
                }
                else
                {
                    added = request.Headers.TryAddWithoutValidation(name, value);
                }
                if (!added)
                    throw new CosmicRefusal(AiEvidenceOutcome.Error, "COSMIC returned invalid upload headers.");
            }
        }
        EnsureOnline(cancellationToken);
        using HttpResponseMessage response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw response.StatusCode == HttpStatusCode.RequestEntityTooLarge
                ? new CosmicRefusal(AiEvidenceOutcome.Unsupported, "The file is larger than COSMIC accepts.")
                : new CosmicRefusal(AiEvidenceOutcome.Error, "The upload to COSMIC did not complete.");
    }

    private async Task TryDeleteAsync(string jobId, string key)
    {
        if (AudioAuditorSettings.OfflineMode || _onlineSession.IsCancellationRequested) return;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_onlineSession);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var request = new HttpRequestMessage(HttpMethod.Delete,
                new Uri(_base, "v1/analyses/" + Uri.EscapeDataString(jobId)));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            if (AudioAuditorSettings.OfflineMode || _onlineSession.IsCancellationRequested) return;
            using HttpResponseMessage _ = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            // Best effort: the service deletes a job's audio when it ends regardless.
        }
    }

    private void EnsureOnline(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (AudioAuditorSettings.OfflineMode || _onlineSession.IsCancellationRequested)
            throw new CosmicRefusal(AiEvidenceOutcome.Unavailable, "COSMIC verification is disabled in Offline Mode.");
    }

    /// <summary>
    /// The upload slot must be HTTPS, or the API's own origin (a local test service). Anything else
    /// would mean sending the user's audio somewhere the API did not vouch for.
    /// </summary>
    private bool IsAllowedUploadUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps
            || (uri.Scheme == _base.Scheme && uri.Host == _base.Host && uri.Port == _base.Port));

    private static CosmicRefusal Refusal(HttpStatusCode status, string body, TimeSpan? retryAfter)
    {
        (string code, string message) = Detail(body);
        string wait = retryAfter is { } r ? $" Try again in {FormatWait(r)}." : " Try again later.";
        return status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new(AiEvidenceOutcome.Error,
                "COSMIC did not accept the API key. Check it in Settings, or create a new one at cosmic.audio."),
            HttpStatusCode.PaymentRequired => new(AiEvidenceOutcome.Unavailable,
                "Your COSMIC account has no checks left. Add credits or choose a plan at cosmic.audio."),
            HttpStatusCode.RequestEntityTooLarge => new(AiEvidenceOutcome.Unsupported,
                "The file is larger than COSMIC accepts, or its decoded audio exceeds ten minutes."),
            HttpStatusCode.UnsupportedMediaType => new(AiEvidenceOutcome.Unsupported,
                "COSMIC could not read this file as audio."),
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => new(AiEvidenceOutcome.Unsupported,
                message.Length > 0 ? "COSMIC refused the file: " + message : "COSMIC refused the file."),
            HttpStatusCode.TooManyRequests => new(AiEvidenceOutcome.Unavailable, code switch
            {
                "daily_limit" => "Your COSMIC daily limit is used up." + wait,
                "free_capacity" => "COSMIC is at capacity for today." + wait,
                _ => "COSMIC is limiting requests right now." + wait
            }),
            _ when (int)status >= 500 => new(AiEvidenceOutcome.Unavailable, "COSMIC is unavailable right now." + wait),
            _ => new(AiEvidenceOutcome.Error, $"COSMIC refused the request ({(int)status}).")
        };
    }

    private static (string Code, string Message) Detail(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("detail", out var detail)) return ("", "");
            if (detail.ValueKind == JsonValueKind.String) return ("", detail.GetString() ?? "");
            if (detail.ValueKind == JsonValueKind.Object) return (Str(detail, "code"), Str(detail, "message"));
        }
        catch (JsonException) { }
        return ("", "");
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        RetryConditionHeaderValue? header = response.Headers.RetryAfter;
        if (header?.Delta is TimeSpan delta) return delta;
        if (header?.Date is DateTimeOffset at) return at - DateTimeOffset.UtcNow is var d && d > TimeSpan.Zero ? d : TimeSpan.Zero;
        return null;
    }

    private static string FormatWait(TimeSpan wait) =>
        wait.TotalMinutes >= 90 ? $"about {Math.Round(wait.TotalHours):0} hours"
        : wait.TotalSeconds >= 90 ? $"about {Math.Ceiling(wait.TotalMinutes):0} minutes"
        : $"{Math.Max(1, Math.Ceiling(wait.TotalSeconds)):0} seconds";

    // Invariant "P0" renders "87 %" (with a space); this matches how the rest of the app writes it.
    private static string Percent(double fraction) =>
        (fraction * 100).ToString("0", CultureInfo.InvariantCulture) + "%";

    private static string ContentTypeFor(string ext) => ext.ToLowerInvariant() switch
    {
        ".flac" => "audio/flac",
        ".wav" => "audio/wav",
        ".aif" or ".aiff" => "audio/aiff",
        ".mp3" => "audio/mpeg",
        ".ogg" or ".opus" => "audio/ogg",
        ".m4a" => "audio/mp4",
        ".aac" => "audio/aac",
        ".webm" or ".mka" => "audio/webm",
        _ => "application/octet-stream"
    };

    private static string Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";

    private static double? Num(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble() : null;

    private sealed class CosmicRefusal : Exception
    {
        public CosmicRefusal(AiEvidenceOutcome outcome, string message) : base(message) => Outcome = outcome;
        public AiEvidenceOutcome Outcome { get; }
    }
}
