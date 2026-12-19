using System.Net;
using AudioQualityChecker.Services.Scrobbling;

namespace AudioAuditor.Core.Tests;

[Collection("Update release state")]
// Scripted HTTP exercises provider routing without account credentials.
public sealed class ScrobblerAuthorizationTests
{
    [Theory]
    [InlineData(false, "ws.audioscrobbler.com", "www.last.fm")]
    [InlineData(true, "libre.fm", "libre.fm")]
    public async Task AuthorizationStaysWithTheSelectedProvider(bool libre, string apiHost, string browserHost)
    {
        bool previous = AudioQualityChecker.AudioAuditorSettings.OfflineMode;
        try
        {
            AudioQualityChecker.AudioAuditorSettings.OfflineMode = false;
            var handler = new TokenHandler();
            using LastFmScrobbler service = libre ? new LibreFmScrobbler(new HttpClient(handler)) : new LastFmScrobbler(new HttpClient(handler));
            service.Configure("test-key", "test-secret", "");
            var result = await service.GetAuthTokenAsync();
            Assert.NotNull(result);
            Assert.Equal(apiHost, handler.Request!.Host);
            var browser = new Uri(result.Value.authUrl);
            Assert.Equal(browserHost, browser.Host);
            Assert.Equal("/api/auth/", browser.AbsolutePath);
            Assert.Contains("token=token%26value", browser.Query);
        }
        finally { AudioQualityChecker.AudioAuditorSettings.OfflineMode = previous; }
    }

    private sealed class TokenHandler : HttpMessageHandler
    {
        public Uri? Request;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"token\":\"token&value\"}") });
        }
    }
}
