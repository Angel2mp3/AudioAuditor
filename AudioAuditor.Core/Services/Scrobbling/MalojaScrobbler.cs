using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AudioQualityChecker.Services.Scrobbling
{
    /// <summary>
    /// Scrobbles to a self-hosted <see href="https://github.com/krateng/maloja">Maloja</see> server
    /// via its ListenBrainz-compatible submit endpoint (<c>{server}/apis/listenbrainz/1/submit-listens</c>),
    /// authenticated with the Maloja API key. The JSON payload is identical to
    /// <see cref="ListenBrainzScrobbler"/>; only the endpoint and credentials differ.
    /// </summary>
    public sealed class MalojaScrobbler : IScrobbler
    {
        // See LastFmScrobbler. Maloja is self-hosted, so an unreachable or half-up server is the
        // common case rather than the exceptional one — the timeout matters more here than anywhere.
        private readonly HttpClient _http;

        public MalojaScrobbler() : this(new HttpClient { Timeout = TimeSpan.FromSeconds(10) }) { }
        internal MalojaScrobbler(HttpClient http) => _http = http;

        // A request must use the same server and credentials that passed its destination check.
        private sealed class Account(string server, string key, string name, bool enabled)
        {
            public string Server { get; } = server;
            public string Key { get; } = key;
            public string Name { get; } = name;
            public bool Enabled { get; } = enabled;
            public bool Authenticated => Server.Length > 0 && Key.Length > 0;

            // Keep URLs and credentials out of the queue. A named account can renew its key.
            public string Destination { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                server + "\n" + (name.Length > 0 ? "user:" + name.ToUpperInvariant() : "key:" + key))));
        }

        private volatile Account _account = new("", "", "", false);
        private bool _disposed;
        private string? _lastError;

        public string? LastError => _lastError;
        public string ServiceName => "Maloja";
        public bool IsEnabled => _account.Enabled;
        public bool IsAuthenticated => _account.Authenticated;
        public string Username => _account.Name;
        string IScrobbler.AccountSecret => _account.Key;
        string IScrobbler.QueueDestination => _account.Destination;
        public string ProfileUrl => _account.Server;

        public void Configure(string serverUrl, string apiKey, string username = "", bool enabled = true)
        {
            _account = new(NormalizeServer(serverUrl), apiKey?.Trim() ?? "", username?.Trim() ?? "", enabled);
        }

        /// <summary>
        /// True when listens can be sent to this address. The API key travels with every request, so plain
        /// http is only accepted on this computer or the home network.
        /// </summary>
        public static bool IsUsableServer(string? url) => NormalizeServer(url).Length > 0;

        private static bool IsHomeNetwork(Uri uri)
        {
            if (uri.IsLoopback || uri.IdnHost.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return true;
            if (!IPAddress.TryParse(uri.IdnHost, out var address)) return false;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal) return true;
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = address.GetAddressBytes();
            return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31
                || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254;
        }

        /// <summary>Trims whitespace and any trailing slashes so the endpoint can be appended cleanly.</summary>
        private static string NormalizeServer(string? url)
        {
            var s = url?.Trim() ?? "";
            while (s.EndsWith("/", StringComparison.Ordinal)) s = s[..^1];
            return Uri.TryCreate(s, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps ||
                    (uri.Scheme == Uri.UriSchemeHttp && IsHomeNetwork(uri)))
                ? uri.AbsoluteUri.TrimEnd('/')
                : "";
        }

        public Task<ScrobbleResult> TrackStartedAsync(ScrobbleTrack track, CancellationToken ct)
            => SendAsync(_account, "playing_now", track, null, ct);

        public Task TrackStoppedAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<ScrobbleResult> ScrobbleAsync(ScrobbleTrack track, DateTimeOffset playedAt, CancellationToken ct)
            => SendAsync(_account, "single", track, playedAt.ToUnixTimeSeconds(), ct);

        Task<ScrobbleResult> IScrobbler.SendQueuedAsync(PendingScrobble play, CancellationToken ct)
        {
            var account = _account;
            return play.Destination == account.Destination
                ? SendAsync(account, "single", play.Track, play.PlayedAt, ct)
                : Task.FromResult(ScrobbleResult.Skipped);
        }

        private async Task<ScrobbleResult> SendAsync(Account account, string listenType, ScrobbleTrack track, long? listenedAt, CancellationToken ct)
        {
            if (AudioAuditorSettings.OfflineMode || !account.Enabled || !account.Authenticated) return ScrobbleResult.Skipped;
            if (string.IsNullOrEmpty(track.Artist) || string.IsNullOrEmpty(track.Title)) return ScrobbleResult.Skipped;
            try
            {
                using var ms = new System.IO.MemoryStream();
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteString("listen_type", listenType);
                    w.WriteStartArray("payload");
                    w.WriteStartObject();
                    if (listenedAt.HasValue)
                        w.WriteNumber("listened_at", listenedAt.Value);
                    w.WriteStartObject("track_metadata");
                    w.WriteString("artist_name", track.Artist);
                    w.WriteString("track_name", track.Title);
                    if (!string.IsNullOrEmpty(track.Album))
                        w.WriteString("release_name", track.Album);
                    if (track.DurationSeconds > 0)
                    {
                        w.WriteStartObject("additional_info");
                        w.WriteNumber("duration_ms", (long)(track.DurationSeconds * 1000));
                        w.WriteEndObject();
                    }
                    w.WriteEndObject();
                    w.WriteEndObject();
                    w.WriteEndArray();
                    w.WriteEndObject();
                }

                using var req = new HttpRequestMessage(HttpMethod.Post, account.Server + "/apis/listenbrainz/1/submit-listens")
                {
                    Content = new ByteArrayContent(ms.ToArray())
                };
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                req.Headers.Authorization = new AuthenticationHeaderValue("Token", account.Key);

                using var response = await _http.SendAsync(req, ct);
                string body = await response.Content.ReadAsStringAsync(ct);
                if (!response.IsSuccessStatusCode)
                {
                    string apiMsg = ExtractApiErrorMessage(body);
                    _lastError = $"{ServiceName} {listenType}: HTTP {(int)response.StatusCode} {response.ReasonPhrase}{apiMsg}";
                    return ScrobbleResult.FromStatus(response.StatusCode, _lastError);
                }
                if (ScrobbleResult.IsWebPage(body))
                    return new(ScrobbleOutcome.Retry, _lastError = $"{ServiceName} {listenType}: this network answered instead of the service");
                _lastError = null;
                return ScrobbleResult.Sent;
            }
            catch (OperationCanceledException)
            {
                return new(ScrobbleOutcome.Retry, _lastError = $"{ServiceName} {listenType}: " + (ct.IsCancellationRequested ? "cancelled" : "the service did not answer in time"));
            }
            catch (Exception ex) { return new(ScrobbleOutcome.Retry, _lastError = $"{ServiceName} {listenType}: {ex.Message}"); }
        }

        /// <summary>Reads a Maloja/ListenBrainz "error" message from a response body, if present.</summary>
        private static string ExtractApiErrorMessage(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return "";
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("error", out var err))
                {
                    if (err.ValueKind == JsonValueKind.String) return " — " + err.GetString();
                    if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("desc", out var desc) && desc.ValueKind == JsonValueKind.String)
                        return " — " + desc.GetString();
                }
            }
            catch { }
            return "";
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _http.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
