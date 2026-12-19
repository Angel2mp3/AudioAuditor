using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AudioQualityChecker.Models;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AudioQualityChecker.Services;

/// <summary>Explicit opt-in client for OpenAI's supported content-provenance endpoint.</summary>
public sealed class OpenAiProvenanceVerifier : IAiProviderVerifier
{
    public const string CredentialKey = "OpenAiApiKey";
    public const long MaxUploadBytes = 50L * 1024 * 1024;
    private const int MaxResponseBytes = 1024 * 1024;
    private static readonly HashSet<string> DirectFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".opus", ".aac", ".flac", ".wav", ".pcm", ".ogg"
    };

    private readonly HttpClient _http;
    private readonly Func<string> _apiKey;

    public OpenAiProvenanceVerifier(HttpClient? httpClient = null, Func<string>? apiKey = null)
    {
        _http = httpClient ?? new HttpClient
        {
            BaseAddress = new Uri("https://api.openai.com/v1/"),
            Timeout = TimeSpan.FromSeconds(75)
        };
        _apiKey = apiKey ?? (() => CredentialStore.Load().GetValueOrDefault(CredentialKey, ""));
    }

    public string ProviderId => "openai";

    public async Task<AiEvidenceRecord> VerifyAsync(
        string filePath,
        IReadOnlyList<AiAudioSegment> segments,
        CancellationToken cancellationToken = default)
    {
        if (AudioAuditorSettings.OfflineMode)
            return Result(AiEvidenceOutcome.Unavailable, "OpenAI verification is disabled in Offline Mode.");

        CancellationToken onlineSession = AudioAuditorSettings.OnlineSessionToken;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, onlineSession);
        CancellationToken token = session.Token;
        string key = _apiKey();
        if (string.IsNullOrWhiteSpace(key))
            return Result(AiEvidenceOutcome.Unavailable, "An OpenAI API key has not been configured.");

        var details = new List<string>();
        string model = "";
        bool detected = false;
        bool failed = false;
        var tempFiles = new List<string>();
        try
        {
            IReadOnlyList<(string Path, double Start)> uploads;
            var source = new FileInfo(filePath);
            bool direct = segments.Count == 1 && segments[0].StartSeconds == 0
                          && segments[0].DurationSeconds <= 60
                          && source.Exists && source.Length <= MaxUploadBytes
                          && DirectFormats.Contains(source.Extension);
            if (direct)
            {
                uploads = new[] { (filePath, 0d) };
            }
            else
            {
                var built = new List<(string Path, double Start)>();
                foreach (AiAudioSegment segment in segments.Take(3))
                {
                    token.ThrowIfCancellationRequested();
                    string temp = Path.Combine(Path.GetTempPath(),
                        "audioauditor-openai-" + Guid.NewGuid().ToString("N") + ".wav");
                    CreateExcerpt(filePath, temp, segment, token);
                    tempFiles.Add(temp);
                    built.Add((temp, segment.StartSeconds));
                }
                uploads = built;
            }

            foreach (var upload in uploads)
            {
                token.ThrowIfCancellationRequested();
                SegmentResult segmentResult;
                try
                {
                    segmentResult = await SendAsync(upload.Path, key, token)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException
                                           or JsonException or TaskCanceledException)
                {
                    failed = true;
                    details.Add($"{upload.Start:F1}s: verification failed safely.");
                    continue;
                }

                detected |= segmentResult.Detected;
                model = model.Length > 0 ? model : segmentResult.Model;
                details.Add($"{upload.Start:F1}s: "
                            + (segmentResult.Detected ? "SynthID detected." : "no supported OpenAI signal detected."));
            }

            if (detected)
                return Result(AiEvidenceOutcome.Detected, details, model);
            if (failed)
                return Result(AiEvidenceOutcome.Error, details, model);
            return Result(AiEvidenceOutcome.NotDetected, details, model);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return Result(cancellationToken.IsCancellationRequested ? AiEvidenceOutcome.Cancelled : AiEvidenceOutcome.Unavailable,
                onlineSession.IsCancellationRequested ? "OpenAI verification is disabled in Offline Mode." : "The OpenAI check was cancelled.");
        }
        finally
        {
            foreach (string temp in tempFiles)
                try { File.Delete(temp); } catch { }
        }
    }

    private async Task<SegmentResult> SendAsync(
        string path, string apiKey, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(
                HttpMethod.Post, "content_provenance_checks");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length > MaxUploadBytes)
                throw new IOException("The provenance excerpt exceeds the upload limit.");
            using var file = new StreamContent(stream);
            file.Headers.ContentType = new MediaTypeHeaderValue(MediaType(path));
            using var form = new MultipartFormDataContent();
            form.Add(file, "file", Path.GetFileName(path));
            request.Content = form;

            using HttpResponseMessage response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt == 0)
            {
                TimeSpan delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1);
                await Task.Delay(delay > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : delay,
                    cancellationToken).ConfigureAwait(false);
                continue;
            }
            response.EnsureSuccessStatusCode();
            byte[] json = await ReadLimitedAsync(response.Content, cancellationToken).ConfigureAwait(false);
            return Parse(json);
        }
    }

    internal static SegmentResult Parse(byte[] json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        bool detected = false;
        string model = "";
        if (document.RootElement.TryGetProperty("results", out JsonElement results)
            && results.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in results.EnumerateArray())
            {
                if (!item.TryGetProperty("type", out JsonElement type)
                    || !string.Equals(type.GetString(), "synthid", StringComparison.OrdinalIgnoreCase))
                    continue;
                detected |= item.TryGetProperty("outcome", out JsonElement outcome)
                            && string.Equals(outcome.GetString(), "detected", StringComparison.OrdinalIgnoreCase);
                if (model.Length == 0 && item.TryGetProperty("model", out JsonElement modelNode)
                    && modelNode.ValueKind == JsonValueKind.String)
                    model = modelNode.GetString() ?? "";
            }
        }
        return new SegmentResult(detected, model);
    }

    private static async Task<byte[]> ReadLimitedAsync(
        HttpContent content, CancellationToken cancellationToken)
    {
        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > MaxResponseBytes)
                throw new IOException("The provenance response exceeded the safety limit.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static void CreateExcerpt(
        string sourcePath, string targetPath, AiAudioSegment segment, CancellationToken ct)
    {
        var (reader, samples, _) = AudioAnalyzer.OpenAudioFile(sourcePath, ct: ct);
        using (reader)
        {
            var excerpt = new OffsetSampleProvider(samples)
            {
                SkipOver = TimeSpan.FromSeconds(segment.StartSeconds),
                Take = TimeSpan.FromSeconds(Math.Min(60, segment.DurationSeconds))
            };
            ISampleProvider mono = excerpt.WaveFormat.Channels == 1
                ? excerpt : new AveragingMonoSampleProvider(excerpt);
            ISampleProvider pcm = mono.WaveFormat.SampleRate == 16000
                ? mono : new WdlResamplingSampleProvider(mono, 16000);
            WaveFileWriter.CreateWaveFile16(targetPath, pcm);
        }
    }

    private static string MediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mp3" => "audio/mpeg", ".flac" => "audio/flac", ".aac" => "audio/aac",
        ".ogg" or ".opus" => "audio/ogg", ".pcm" => "audio/pcm", _ => "audio/wav"
    };

    private static AiEvidenceRecord Result(
        AiEvidenceOutcome outcome, string detail) => Result(outcome, new[] { detail }, "");

    private static AiEvidenceRecord Result(
        AiEvidenceOutcome outcome, IEnumerable<string> details, string model) => new()
    {
        DetectorId = "openai-provenance-api",
        DetectorVersion = "v1",
        Kind = AiEvidenceKind.ProviderVerification,
        Strength = AiEvidenceStrength.Authoritative,
        Outcome = outcome,
        Provider = "OpenAI",
        Signal = "SynthID",
        Model = model,
        IsRemote = true,
        CheckedAtUtc = DateTime.UtcNow,
        Details = details.Take(16).ToList()
    };

    internal sealed record SegmentResult(bool Detected, string Model);

    private sealed class AveragingMonoSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _channels;
        private float[] _sourceBuffer = Array.Empty<float>();

        public AveragingMonoSampleProvider(ISampleProvider source)
        {
            _source = source;
            _channels = source.WaveFormat.Channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int required = count * _channels;
            if (_sourceBuffer.Length < required) _sourceBuffer = new float[required];
            int read = _source.Read(_sourceBuffer, 0, required);
            int frames = read / _channels;
            for (int frame = 0; frame < frames; frame++)
            {
                float sum = 0;
                for (int channel = 0; channel < _channels; channel++)
                    sum += _sourceBuffer[frame * _channels + channel];
                buffer[offset + frame] = sum / _channels;
            }
            return frames;
        }
    }
}
