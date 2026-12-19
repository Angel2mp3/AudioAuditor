using System.Net;
using AudioQualityChecker;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AudioAuditor.Core.Tests;

public sealed class ReleaseCandidateServiceTests
{
    [Fact]
    public async Task AcoustIdSkipsHttpOfflineAndStillParsesOnlineResults()
    {
        bool offline = AudioAuditorSettings.OfflineMode;
        using var handler = new AcoustIdHandler();
        using var http = new HttpClient(handler);
        try
        {
            AudioAuditorSettings.OfflineMode = true;
            Assert.Empty(await AcoustIdService.Lookup(http, "fingerprint", 120, "key", CancellationToken.None));
            Assert.Equal(0, handler.Requests);

            AudioAuditorSettings.OfflineMode = false;
            var result = Assert.Single(await AcoustIdService.Lookup(http, "fingerprint", 120, "key", CancellationToken.None));
            Assert.Equal(1, handler.Requests);
            Assert.Equal("Match", result.Title);
        }
        finally { AudioAuditorSettings.OfflineMode = offline; }
    }

    private sealed class AcoustIdHandler : HttpMessageHandler
    {
        internal int Requests { get; private set; }
        internal TaskCompletionSource? Pause { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Pause != null) await Pause.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"results":[{"score":0.9,"recordings":[{"title":"Match"}]}]}"""),
            };
        }
    }

    [Fact]
    public async Task AcoustIdCancelsAnInProgressRequest()
    {
        bool offline = AudioAuditorSettings.OfflineMode;
        using var handler = new AcoustIdHandler { Pause = new() };
        using var http = new HttpClient(handler);
        using var cancellation = new CancellationTokenSource();
        try
        {
            AudioAuditorSettings.OfflineMode = false;
            var request = AcoustIdService.Lookup(http, "fingerprint", 120, "key", cancellation.Token);
            Assert.Equal(1, handler.Requests);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await request.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { AudioAuditorSettings.OfflineMode = offline; }
    }

    [Fact]
    public async Task PastedRenameMigratesTheActualPathWhenCancelledAfterACommit()
    {
        var directory = Directory.CreateTempSubdirectory("aa-paste-favorite-");
        var first = new AudioFileInfo { FilePath = Path.Combine(directory.FullName, "source.wav") };
        var second = new AudioFileInfo { FilePath = Path.Combine(directory.FullName, "second.wav") };
        string occupied = Path.Combine(directory.FullName, "occupied.wav");
        File.WriteAllText(first.FilePath, "first");
        File.WriteAllText(second.FilePath, "second");
        File.WriteAllText(occupied, "existing");
        FavoritesService.ToggleRange([first, second]);
        using var cancellation = new CancellationTokenSource();
        first.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AudioFileInfo.FilePath)) cancellation.Cancel();
        };
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PastedMetadataService.ApplyRenamesAsync(
                [(first, "occupied.wav"), (second, "never-renamed.wav")], cancellation.Token));
            Assert.NotEqual(occupied, first.FilePath);
            Assert.Equal("first", File.ReadAllText(first.FilePath));
            Assert.Equal("existing", File.ReadAllText(occupied));
            Assert.Equal(new[] { first.FilePath, second.FilePath }, FavoritesService.GetAll()
                .Where(r => r.FilePath.StartsWith(directory.FullName + Path.DirectorySeparatorChar)).Select(r => r.FilePath));
        }
        finally
        {
            FavoritesService.ToggleRange([first, second]);
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("direct sample channel")]
    [InlineData("conversion")]
    [InlineData("converted sample channel")]
    public void MediaFoundationPartialConstructionReleasesOwnedStreams(string failure)
    {
        var source = new TrackingWaveStream();
        TrackingWaveStream? converted = null;
        Func<WaveStream, WaveStream>? convert = failure == "direct sample channel" ? null : reader =>
        {
            if (failure == "conversion") throw new InvalidOperationException("conversion failed");
            return converted = new TrackingWaveStream(reader);
        };
        SampleChannel Wrap(WaveStream _) => throw new InvalidOperationException("sample channel failed");

        Assert.False(AudioDecoderFactory.TryOpenMediaFoundation(() => source, convert, Wrap, out var result));
        Assert.Null(result.Source);
        Assert.Equal(1, source.Disposals);
        if (converted != null) Assert.Equal(1, converted.Disposals);
    }

    private sealed class TrackingWaveStream(WaveStream? owned = null) : WaveStream
    {
        public override WaveFormat WaveFormat { get; } = new(44_100, 16, 2);
        public override long Length => 0;
        public override long Position { get; set; }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        internal int Disposals { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { Disposals++; owned?.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
