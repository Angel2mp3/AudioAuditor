using System.IO;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AudioQualityChecker;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using NAudio.Wave;

namespace AudioAuditor.Windows.RegressionTests;

public sealed class AudioDefectWindowTests
{
    private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;
    private static object Field(object target, string name) => target.GetType().GetField(name, Instance)!.GetValue(target)!;
    private static Window Review(AudioFileInfo row, Func<bool> accessible, Action<AudioDefectFinding> listen) =>
        (Window)Activator.CreateInstance(typeof(MainWindow).Assembly.GetType("AudioQualityChecker.AudioDefectReviewWindow")!,
            Instance, null, new object?[] { row, accessible, listen, new Func<AudioDefectSensitivity, CancellationToken, Task>((_, _) => Task.CompletedTask), null }, null)!;

    [Fact]
    public void ReviewUsesDecodedWaveformAndSelectionDoesNotStartPlayback() => WindowTestHost.Run(async () =>
    {
        string root = Path.Combine(Path.GetTempPath(), "aa-defect-review-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        string path = Path.Combine(root, "fixture.wav");
        var samples = Enumerable.Range(0, 96000).Select(i => (float)(.3 * Math.Sin(2 * Math.PI * 440 * i / 48000))).ToArray();
        samples[24000] = .95f; Array.Clear(samples, 48030, 240);
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(48000, 1))) writer.WriteSamples(samples, 0, samples.Length);
        var row = new AudioFileInfo { FilePath = path, FileName = "fixture.wav", DurationSeconds = 2 };
        row.AudioDefects = await Task.Run(() => AudioDefectScanner.Scan(row));
        int played = 0;
        var window = Review(row, () => true, _ => played++);
        try
        {
            window.Show();
            for (int i = 0; i < 200 && Field(Field(window, "_waveform"), "Overview") == null; i++) await Task.Delay(25);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var grid = (DataGrid)Field(window, "_findings");
            Assert.Equal(row.AudioDefects.Findings.Length, grid.Items.Count); Assert.True(grid.Items.Count >= 2);
            Assert.NotNull(Field(Field(window, "_waveform"), "Overview"));
            grid.SelectedIndex = 1; Assert.Equal(0, played);
            var listen = (Button)Field(window, "_listenButton"); Assert.True(listen.IsEnabled);
            listen.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Assert.Equal(1, played);
            window.Width = 720; window.UpdateLayout();
            Assert.True(((FrameworkElement)Field(window, "_waveform")).ActualWidth > 0);
            window.Width = 980; window.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            string output = Path.Combine(AppContext.BaseDirectory, "audio-defect-review.png");
            using (var stream = File.Create(output)) encoder.Save(stream);
            Console.WriteLine("Audio defect review window preview: " + output);
        }
        finally { window.Close(); await Task.Delay(50); Directory.Delete(root, true); }
    });

    [Fact]
    public void SavedFindingsRemainReadableWithoutSourceAccess() => WindowTestHost.Run(async () =>
    {
        var finding = new AudioDefectFinding { Kind = AudioDefectKind.ClickPop, StartSeconds = 2, EndSeconds = 2.001, Channels = [1], Evidence = "Impulse change 0.8." };
        var row = new AudioFileInfo { FileName = "Unavailable recording", AudioDefects = new AudioDefectResult
        {
            Status = AudioDefectStatus.SuspectedDefects, SampleRate = 48000, ChannelCount = 1, CoverageSeconds = 5,
            Findings = [finding], Counts = new() { [AudioDefectKind.ClickPop] = 1 }
        } };
        int played = 0;
        var window = Review(row, () => false, _ => played++);
        try
        {
            window.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Single(((DataGrid)Field(window, "_findings")).Items.Cast<object>());
            Assert.False(((Button)Field(window, "_listenButton")).IsEnabled);
            Assert.False(((Button)Field(window, "_scanButton")).IsEnabled);
            Assert.Equal(0, played);
            var method = typeof(MainWindow).GetMethod("AudioDefectListenPosition", BindingFlags.Static | BindingFlags.NonPublic)!;
            Assert.Equal(1d, method.Invoke(null, new object[] { finding, 5d }));
            Assert.Equal(0d, method.Invoke(null, new object[] { finding with { StartSeconds = .5 }, 5d }));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void PlaybarMarkersSeekAndOldPlaybackLoadsCannotConsumeANewerInspection() => WindowTestHost.Run(async () =>
    {
        string path = Path.Combine(Path.GetTempPath(), "aa-defect-markers-" + Guid.NewGuid() + ".wav");
        var samples = new float[96000]; samples[24000] = .8f; samples[48000] = .8f;
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(48000, 1))) writer.WriteSamples(samples, 0, samples.Length);
        var row = new AudioFileInfo { FilePath = path, FileName = "fixture.wav", DurationSeconds = 2 };
        row.AudioDefects = await Task.Run(() => AudioDefectScanner.Scan(row));
        var main = new MainWindow { Width = 1000, Height = 700 };
        var reader = new WaveFileReader(path);
        try
        {
            main.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            ((ObservableCollection<AudioFileInfo>)Field(main, "_files")).Add(row);
            var player = Field(main, "_player");
            player.GetType().GetField("_currentFile", Instance)!.SetValue(player, path);
            player.GetType().GetField("_waveStreamReader", Instance)!.SetValue(player, reader);
            typeof(MainWindow).GetField("_loadGeneration", Instance)!.SetValue(main, 10);
            var pending = typeof(MainWindow).GetField("_defectPlaybackRequest", Instance)!;
            pending.SetValue(main, (row, .25, 10));
            var ready = typeof(MainWindow).GetMethod("AudioDefectPlaybackReady", Instance)!;
            ready.Invoke(main, new object[] { row, 9 });
            Assert.NotNull(pending.GetValue(main)); Assert.Equal(TimeSpan.Zero, reader.CurrentTime);
            ready.Invoke(main, new object[] { row, 10 });
            Assert.Null(pending.GetValue(main)); Assert.InRange(reader.CurrentTime.TotalSeconds, .2499, .2501);
            var canvas = (Canvas)main.FindName("AudioDefectMarkersCanvas");
            Assert.Equal(2, canvas.Children.Count);
            var marker = (Button)canvas.Children[0];
            Assert.InRange(Canvas.GetLeft(marker), canvas.ActualWidth * .25 - 5, canvas.ActualWidth * .25);
            marker.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.InRange(reader.CurrentTime.TotalSeconds, .4999, .5001);
            main.Width = 800; main.UpdateLayout();
            typeof(MainWindow).GetMethod("UpdateAudioDefectMarkers", Instance)!.Invoke(main, null);
            Assert.Equal(2, canvas.Children.Count);
        }
        finally { main.Close(); reader.Dispose(); File.Delete(path); }
    });
}
