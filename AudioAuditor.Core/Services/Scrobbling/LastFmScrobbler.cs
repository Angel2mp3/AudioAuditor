using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AudioQualityChecker.Services.Scrobbling
{
    /// <summary>
    /// Audioscrobbler 2.0 client. Handles Last.fm by default; subclasses can target
    /// Libre.fm by overriding ApiUrl + ServiceName + ProfileUrl.
    /// </summary>
    public class LastFmScrobbler : IScrobbler
    {
        protected virtual string ApiUrl => "https://ws.audioscrobbler.com/2.0/";
        protected virtual string AuthorizationUrl => "https://www.last.fm/api/auth/";
        public virtual string ServiceName => "Last.fm";
        public virtual string ProfileUrl =>
            string.IsNullOrEmpty(_username) ? "https://www.last.fm" : $"https://www.last.fm/user/{Uri.EscapeDataString(_username)}";

        // A bare HttpClient defaults to a 100s timeout, which lets one unreachable endpoint stall a
        // submission (and the queue behind it) for over a minute. Every other network service here
        // sets an explicit budget; scrobbles are small POSTs, so 10s is generous.
        private readonly HttpClient _http;

        public LastFmScrobbler() : this(new HttpClient { Timeout = TimeSpan.FromSeconds(10) }) { }
        internal LastFmScrobbler(HttpClient http) => _http = http;
        private string _apiKey = "";
        private string _apiSecret = "";
        private string _sessionKey = "";
        private string _username = "";
        private bool _enabled;
        private bool _disposed;
        private string? _lastError;

        public string? LastError => _lastError;
        public bool IsEnabled => _enabled;
        public bool IsAuthenticated =>
            !string.IsNullOrEmpty(_apiKey) && !string.IsNullOrEmpty(_apiSecret) && !string.IsNullOrEmpty(_sessionKey);
        public string Username => _username;
        string IScrobbler.AccountSecret => _sessionKey;
        public string ApiKey => _apiKey;
        public string ApiSecret => _apiSecret;
        public string SessionKey => _sessionKey;

        public void Configure(string apiKey, string apiSecret, string sessionKey, string username = "", bool enabled = true)
        {
            _apiKey = apiKey?.Trim() ?? "";
            _apiSecret = apiSecret?.Trim() ?? "";
            _sessionKey = sessionKey?.Trim() ?? "";
            _username = username?.Trim() ?? "";
            _enabled = enabled;
        }

        public async Task<(string token, string authUrl)?> GetAuthTokenAsync()
        {
            if (AudioAuditorSettings.OfflineMode || string.IsNullOrEmpty(_apiKey) || string.IsNullOrEmpty(_apiSecret))
                return null;

            try
            {
                string sig = GenerateSignature(new SortedDictionary<string, string>
                {
                    ["api_key"] = _apiKey,
                    ["method"] = "auth.getToken"
                });

                string url = $"{ApiUrl}?method=auth.getToken&api_key={_apiKey}&api_sig={sig}&format=json";
                var response = await _http.GetStringAsync(url);

                using var doc = JsonDocument.Parse(response);
                var root = doc.RootElement;
                if (root.TryGetProperty("error", out _))
                {
                    _lastError = $"{ServiceName}: {ExtractApiErrorMessage(root)}";
                    return null;
                }
                if (!root.TryGetProperty("token", out var tokenEl) || tokenEl.ValueKind != JsonValueKind.String)
                {
                    _lastError = $"{ServiceName}: auth.getToken returned no token";
                    return null;
                }

                string token = tokenEl.GetString()!;
                _lastError = null;
                string authUrl = $"{AuthorizationUrl}?api_key={Uri.EscapeDataString(_apiKey)}&token={Uri.EscapeDataString(token)}";
                return (token, authUrl);
            }
            catch (Exception ex) { _lastError = $"{ServiceName}: {ex.Message}"; return null; }
        }

        public async Task<string?> GetSessionKeyAsync(string token)
        {
            if (AudioAuditorSettings.OfflineMode || string.IsNullOrEmpty(_apiKey) || string.IsNullOrEmpty(_apiSecret))
                return null;

            try
            {
                var parms = new SortedDictionary<string, string>
                {
                    ["api_key"] = _apiKey,
                    ["method"] = "auth.getSession",
                    ["token"] = token
                };
                string sig = GenerateSignature(parms);

                string url = $"{ApiUrl}?method=auth.getSession&api_key={_apiKey}&token={token}&api_sig={sig}&format=json";
                var response = await _http.GetStringAsync(url);

                using var doc = JsonDocument.Parse(response);
                var root = doc.RootElement;
                if (root.TryGetProperty("error", out _))
                {
                    _lastError = $"{ServiceName}: {ExtractApiErrorMessage(root)}";
                    return null;
                }
                if (!root.TryGetProperty("session", out var session) ||
                    !session.TryGetProperty("key", out var keyEl) || keyEl.ValueKind != JsonValueKind.String)
                {
                    _lastError = $"{ServiceName}: auth.getSession returned no session key";
                    return null;
                }

                if (session.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                    _username = nameEl.GetString() ?? _username;

                _sessionKey = keyEl.GetString()!;
                _enabled = true;
                _lastError = null;
                return _sessionKey;
            }
            catch (Exception ex) { _lastError = $"{ServiceName}: {ex.Message}"; return null; }
        }

        /// <summary>Reads the "message" (or numeric "error" code) from a Last.fm error JSON object.</summary>
        private static string ExtractApiErrorMessage(JsonElement root)
        {
            if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
                return msg.GetString() ?? "API error";
            if (root.TryGetProperty("error", out var code))
                return $"API error {code}";
            return "API error";
        }

        /// <summary>
        /// POSTs an Audioscrobbler request, records LastError and says whether sending it again can help.
        /// </summary>
        private async Task<ScrobbleResult> PostSignedAsync(SortedDictionary<string, string> parms, string op, CancellationToken ct)
        {
            ScrobbleResult result;
            try
            {
                using var response = await _http.PostAsync(ApiUrl, new FormUrlEncodedContent(parms!), ct);
                string body = await response.Content.ReadAsStringAsync(ct);
                result = ReadReply(response, body, op);
            }
            catch (OperationCanceledException)
            {
                result = new(ScrobbleOutcome.Retry, $"{ServiceName} {op}: " + (ct.IsCancellationRequested ? "cancelled" : "the service did not answer in time"));
            }
            catch (Exception ex) { result = new(ScrobbleOutcome.Retry, $"{ServiceName} {op}: {ex.Message}"); }
            _lastError = result.Message;
            return result;
        }

        private ScrobbleResult ReadReply(HttpResponseMessage response, string body, string op)
        {
            string status = $"{ServiceName} {op}: HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                // A 200 can still carry an Audioscrobbler error object.
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error))
                {
                    string message = (response.IsSuccessStatusCode ? $"{ServiceName} {op}: " : status + " — ") + ExtractApiErrorMessage(root);
                    return (int.TryParse(error.ToString(), out int code) ? code : 0) switch
                    {
                        // Wrong or expired session, key, secret or token.
                        4 or 9 or 10 or 13 or 14 or 15 or 26 => new(ScrobbleOutcome.SignIn, message),
                        // Backend failed, service offline, temporarily unavailable, too many requests.
                        0 or 8 or 11 or 16 or 29 => new(ScrobbleOutcome.Retry, message),
                        _ => new(ScrobbleOutcome.Rejected, message)
                    };
                }
                if (response.IsSuccessStatusCode && IgnoredReason(root) is { } ignored)
                    return new(ignored.Code == 5 ? ScrobbleOutcome.Retry : ScrobbleOutcome.Rejected, $"{ServiceName} {op}: {ignored.Reason}");
            }
            catch (JsonException) { }
            if (!response.IsSuccessStatusCode) return ScrobbleResult.FromStatus(response.StatusCode, status);
            return ScrobbleResult.IsWebPage(body)
                ? new(ScrobbleOutcome.Retry, $"{ServiceName} {op}: this network answered instead of the service")
                : ScrobbleResult.Sent;
        }

        /// <summary>A play can be received but ignored. Code 5 is the daily limit; the others will not change by waiting.</summary>
        private static (int Code, string Reason)? IgnoredReason(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("scrobbles", out var scrobbles) || scrobbles.ValueKind != JsonValueKind.Object
                || !scrobbles.TryGetProperty("scrobble", out var play) || play.ValueKind != JsonValueKind.Object
                || !play.TryGetProperty("ignoredMessage", out var ignored) || ignored.ValueKind != JsonValueKind.Object
                || !ignored.TryGetProperty("code", out var value) || !int.TryParse(value.ToString(), out int code) || code == 0) return null;
            string text = ignored.TryGetProperty("#text", out var reason) ? reason.ToString() : "";
            return (code, text.Length > 0 ? text : "the play was ignored");
        }

        public async Task<ScrobbleResult> TrackStartedAsync(ScrobbleTrack track, CancellationToken ct)
        {
            if (AudioAuditorSettings.OfflineMode || !IsEnabled || !IsAuthenticated) return ScrobbleResult.Skipped;
            if (string.IsNullOrEmpty(track.Artist) || string.IsNullOrEmpty(track.Title)) return ScrobbleResult.Skipped;

            try
            {
                var parms = new SortedDictionary<string, string>
                {
                    ["api_key"] = _apiKey,
                    ["artist"] = track.Artist,
                    ["duration"] = ((int)track.DurationSeconds).ToString(),
                    ["method"] = "track.updateNowPlaying",
                    ["sk"] = _sessionKey,
                    ["track"] = track.Title
                };
                if (!string.IsNullOrEmpty(track.Album))
                    parms["album"] = track.Album;

                string sig = GenerateSignature(parms);
                parms["api_sig"] = sig;
                parms["format"] = "json";

                return await PostSignedAsync(parms, "now playing", ct);
            }
            catch (Exception ex) { return new(ScrobbleOutcome.Retry, _lastError = $"{ServiceName} now playing: {ex.Message}"); }
        }

        public Task TrackStoppedAsync(CancellationToken ct) => Task.CompletedTask;

        public async Task<ScrobbleResult> ScrobbleAsync(ScrobbleTrack track, DateTimeOffset playedAt, CancellationToken ct)
        {
            if (AudioAuditorSettings.OfflineMode || !IsEnabled || !IsAuthenticated) return ScrobbleResult.Skipped;
            if (string.IsNullOrEmpty(track.Artist) || string.IsNullOrEmpty(track.Title)) return ScrobbleResult.Skipped;

            try
            {
                var parms = new SortedDictionary<string, string>
                {
                    ["api_key"] = _apiKey,
                    ["artist"] = track.Artist,
                    ["method"] = "track.scrobble",
                    ["sk"] = _sessionKey,
                    ["timestamp"] = playedAt.ToUnixTimeSeconds().ToString(),
                    ["track"] = track.Title
                };
                if (!string.IsNullOrEmpty(track.Album))
                    parms["album"] = track.Album;
                if (track.DurationSeconds > 0)
                    parms["duration"] = ((int)track.DurationSeconds).ToString();

                string sig = GenerateSignature(parms);
                parms["api_sig"] = sig;
                parms["format"] = "json";

                return await PostSignedAsync(parms, "scrobble", ct);
            }
            catch (Exception ex) { return new(ScrobbleOutcome.Retry, _lastError = $"{ServiceName} scrobble: {ex.Message}"); }
        }

        private string GenerateSignature(SortedDictionary<string, string> parms)
        {
            var sb = new StringBuilder();
            foreach (var kvp in parms)
            {
                sb.Append(kvp.Key);
                sb.Append(kvp.Value);
            }
            sb.Append(_apiSecret);

            byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(hash).ToLowerInvariant();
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
