using System.Net;
using AudioQualityChecker;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

[Collection("Update release state")]
public sealed class CosmicOfflineRegressionTests
{
    [Fact]
    public async Task OfflineAndPreviouslyQueuedChecksNeverStartRequests()
    {
        bool previous = AudioAuditorSettings.OfflineMode;
        try
        {
            AudioAuditorSettings.OfflineMode = false;
            var handler = new Handler();
            var service = new CosmicDetectionService(() => "csk_test", new HttpClient(handler));
            AudioAuditorSettings.OfflineMode = true;
            Assert.Equal(AiEvidenceOutcome.Unavailable, (await service.AnalyzeAsync("missing.wav", 100)).Outcome);
            AudioAuditorSettings.OfflineMode = false;
            Assert.Equal(AiEvidenceOutcome.Unavailable, (await service.AnalyzeAsync("missing.wav", 100)).Outcome);
            Assert.Equal(0, handler.Requests);
        }
        finally { AudioAuditorSettings.OfflineMode = previous; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GoingOfflineStopsRequestsAndOnlineModeStillReachesTheService(bool cancelActive)
    {
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav");
        File.WriteAllBytes(file, new byte[100]);
        bool previous = AudioAuditorSettings.OfflineMode;
        try
        {
            AudioAuditorSettings.OfflineMode = false;
            var handler = new Handler { WaitForCancellation = cancelActive };
            var service = new CosmicDetectionService(() => "csk_test", new HttpClient(handler));
            var pending = service.AnalyzeAsync(file, 100);
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (cancelActive) AudioAuditorSettings.OfflineMode = true;
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, handler.Requests);
            Assert.Equal(cancelActive ? AiEvidenceOutcome.Unavailable : AiEvidenceOutcome.Unsupported, result.Outcome);
        }
        finally { AudioAuditorSettings.OfflineMode = previous; File.Delete(file); }
    }

    private sealed class Handler : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool WaitForCancellation;
        internal int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++; Started.TrySetResult();
            if (WaitForCancellation) await Task.Delay(Timeout.Infinite, cancellationToken);
            return new(HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
        }
    }
}
