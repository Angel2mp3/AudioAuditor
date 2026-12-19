using System;

namespace AudioQualityChecker.Services.Scrobbling
{
    /// <summary>
    /// Libre.fm reuses the Audioscrobbler 2.0 protocol; only the endpoint and profile URL change.
    /// </summary>
    public sealed class LibreFmScrobbler : LastFmScrobbler
    {
        public LibreFmScrobbler() { }
        internal LibreFmScrobbler(System.Net.Http.HttpClient http) : base(http) { }
        protected override string ApiUrl => "https://libre.fm/2.0/";
        protected override string AuthorizationUrl => "https://libre.fm/api/auth/";
        public override string ServiceName => "Libre.fm";
        public override string ProfileUrl =>
            string.IsNullOrEmpty(Username) ? "https://libre.fm" : $"https://libre.fm/user/{Uri.EscapeDataString(Username)}";
    }
}
