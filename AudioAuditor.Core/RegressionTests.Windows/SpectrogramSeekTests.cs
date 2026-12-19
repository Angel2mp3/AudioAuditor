using System.IO;
using System.Reflection;
using AudioQualityChecker;
using AudioQualityChecker.Services;
using AudioQualityChecker.Models;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NAudio.Wave;

namespace AudioAuditor.Windows.RegressionTests;

public sealed class SpectrogramSeekTests : IDisposable
{
    private const int SampleRate = 44100, Seconds = 30;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "spectrogram-seek-" + Guid.NewGuid().ToString("N"));

    public SpectrogramSeekTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, true);

    private string WriteWave(string name)
    {
        string path = Path.Combine(_directory, name);
        var random = new Random(7);
        using var writer = new WaveFileWriter(path, new WaveFormat(SampleRate, 16, 2));
        var frame = new float[2];
        for (int i = 0; i < SampleRate * Seconds; i++)
        {
            // Pitch and noise both change with time, so an offset render can't produce the same picture.
            double t = (double)i / SampleRate;
            frame[0] = (float)(.4 * Math.Sin(2 * Math.PI * (200 + 40 * t) * t) + .05 * (random.NextDouble() - .5));
            frame[1] = (float)(.4 * Math.Sin(2 * Math.PI * (900 - 10 * t) * t) + .05 * (random.NextDouble() - .5));
            writer.WriteSamples(frame, 0, 2);
        }
        return path;
    }

    private static SpectrogramData Render(string path, SpectrogramOptions options, double endZoom, bool seek)
    {
        var core = typeof(SpectrogramGenerator).GetMethod("GenerateDataCore", BindingFlags.NonPublic | BindingFlags.Static)!;
        return (SpectrogramData)core.Invoke(null,
            [path, 400, 100, false, SpectrogramChannel.Mono, endZoom, false, options, CancellationToken.None, null, seek])!;
    }

    [Theory]
    [InlineData(20, 25, 0)]   // a zoomed section late in the file
    [InlineData(0, 0, 3)]     // end zoom
    public void WaveSeekDrawsTheSamePictureAsDecodingFromTheStart(double start, double end, double endZoom)
    {
        string path = WriteWave("tone.wav");
        var options = new SpectrogramOptions(StartSeconds: start, EndSeconds: end);
        Assert.Equal(Render(path, options, endZoom, seek: false).Pixels, Render(path, options, endZoom, seek: true).Pixels);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(.25, 2.5)]
    [InlineData(1, 10)]
    public void PlaybackFractionAndTimeRoundTripAcrossACueRange(double fraction, double seconds)
    {
        var metadata = new SpectrogramMetadata(44100, 44100 * 60, 441000, 441000, 4096,
            false, SpectrogramChannel.Mono, false, false, 0, 441000, 882000) { TimeOriginFrame = 441000 };
        Assert.Equal(seconds, metadata.TimeAt(fraction), 6);
        Assert.Equal(fraction, metadata.FractionAtTime(seconds), 6);
    }

    [Fact]
    public void SingleColumnPlaybackFractionIsFinite()
    {
        var metadata = new SpectrogramMetadata(44100, 44100, 0, 1, 4096,
            false, SpectrogramChannel.Mono, false, false, 0, 22050, 22050);
        Assert.Equal(0, metadata.FractionAtTime(1));
    }

    [Fact]
    public void SpectrogramSeekRoutesOnlyToItsLoadedTrack() => WindowTestHost.Run(async () =>
    {
        string path = WriteWave("playback.wav");
        var row = new AudioFileInfo { FilePath = path, FileName = "playback.wav", DurationSeconds = Seconds };
        var other = new AudioFileInfo { FilePath = path, FileName = "other.wav", DurationSeconds = Seconds };
        var main = new MainWindow();
        var reader = new WaveFileReader(path);
        var output = new TestWavePlayer();
        try
        {
            main.Show();
            var player = (AudioPlayer)typeof(MainWindow).GetField("_player", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;
            player.GetType().GetField("_currentFile", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(player, path);
            player.GetType().GetField("_waveStreamReader", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(player, reader);
            player.GetType().GetField("_waveOut", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(player, output);
            typeof(MainWindow).GetField("_playbackTrack", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(main, row);

            Assert.False(main.TrySeekSpectrogram(other, 12));
            Assert.True(main.TrySeekSpectrogram(row, 12.5));
            Assert.InRange(reader.CurrentTime.TotalSeconds, 12.499, 12.501);
            output.PlaybackState = PlaybackState.Paused;
            Assert.True(main.TrySeekSpectrogram(row, 11));
            Assert.InRange(reader.CurrentTime.TotalSeconds, 10.999, 11.001);
            var viewer = new SpectrogramViewWindow(row, main) { Owner = main, Width = 1100, Height = 700 };
            viewer.Show();
            for (int i = 0; i < 400; i++)
            {
                if (viewer.GetType().GetField("_data", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer) != null
                    && viewer.GetType().GetField("_playbackSeconds", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer) != null) break;
                await Task.Delay(25);
            }
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.NotNull(viewer.GetType().GetField("_playbackSeconds", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer));
            viewer.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)viewer.ActualWidth, (int)viewer.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(viewer);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            string preview = Path.Combine(AppContext.BaseDirectory, "spectrogram-playhead.png");
            using (var stream = File.Create(preview)) encoder.Save(stream);
            Console.WriteLine("Spectrogram playhead preview: " + preview);
            viewer.Close();
            output.PlaybackState = PlaybackState.Stopped;
            Assert.False(main.TrySeekSpectrogram(row, 10));
        }
        finally { main.Close(); reader.Dispose(); }
        await Task.CompletedTask;
    });

    private sealed class TestWavePlayer : IWavePlayer
    {
        public PlaybackState PlaybackState { get; set; } = PlaybackState.Playing;
        public WaveFormat OutputWaveFormat => new(SampleRate, 16, 2);
        public float Volume { get; set; } = 1;
        public event EventHandler<StoppedEventArgs>? PlaybackStopped { add { } remove { } }
        public void Init(IWaveProvider waveProvider) { }
        public void Play() => PlaybackState = PlaybackState.Playing;
        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void Stop() => PlaybackState = PlaybackState.Stopped;
        public void Dispose() { }
    }

    [Fact]
    public void HeaderClaimingMoreAudioThanTheFileHoldsBehavesAsWithoutSeeking()
    {
        // Cuts the file to a third while its header still claims the full length.
        string path = WriteWave("truncated.wav");
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write))
            stream.SetLength(44 + SampleRate * 4 * (Seconds / 3));

        var options = new SpectrogramOptions(StartSeconds: 20, EndSeconds: 25);
        var error = Assert.ThrowsAny<Exception>(() => SpectrogramGenerator.GenerateData(path, options, 400, 100));
        Assert.IsNotType<TargetInvocationException>(error);
        Assert.DoesNotContain("seek", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
