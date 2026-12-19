using System.Collections;
using System.Collections.ObjectModel;
using System.IO;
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

public sealed class PlaybackVisualRegressionTests
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void VisualizerDefersSpectrogramUntilItIsRequested() => WindowTestHost.Run(async () =>
    {
        string path = Wave("deferred-visual.wav");
        var main = new MainWindow();
        try
        {
            // A hidden window defers strip renders until it is visible, so show it first.
            main.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            typeof(MainWindow).GetField("_visualizerMode", Instance)!.SetValue(main, true);
            var file = new AudioFileInfo { FilePath = path, FileName = Path.GetFileName(path), Status = AudioStatus.Valid };
            ((ObservableCollection<AudioFileInfo>)typeof(MainWindow).GetField("_files", Instance)!.GetValue(main)!).Add(file);
            ((DataGrid)main.FindName("FileGrid")).SelectedItem = file;
            var render = typeof(MainWindow).GetMethod("RenderSelectedSpectrogramAsync", Instance)!;
            await (Task)render.Invoke(main, [file, false])!;
            var cache = (IDictionary)typeof(MainWindow).GetField("_spectrogramCache", Instance)!.GetValue(main)!;
            Assert.Empty(cache);
            typeof(MainWindow).GetMethod("ToggleVisualizer_Click", Instance)!.Invoke(main, [main, new RoutedEventArgs()]);
            await (Task)render.Invoke(main, [file, false])!;
            Assert.Single(cache);
            Assert.NotNull(((Image)main.FindName("SpectrogramImage")).Source);
        }
        finally { main.Close(); }
    });

    [Fact]
    public void SharedArtworkReadsDetectChangedEmbeddedCovers() => WindowTestHost.Run(async () =>
    {
        string path = Wave("shared-artwork.wav");
        byte[] red = Cover(Colors.Red); StoreCover(path, red);
        var main = new MainWindow();
        try
        {
            var read = typeof(MainWindow).GetMethod("ReadTrackCoverBytesAsync", Instance)!;
            Task<byte[]?> Read() => (Task<byte[]?>)read.Invoke(main, [path, CancellationToken.None])!;
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Read()));
            Assert.Equal(red, results[0]);
            Assert.All(results, bytes => Assert.Same(results[0], bytes));
            // Legacy preloading can evict bytes independently of the file-version cache.
            ((IDictionary)typeof(MainWindow).GetField("_coverBytesCache", Instance)!.GetValue(main)!).Clear();
            Assert.Equal(red, await Read());
            byte[] blue = Cover(Colors.Blue); StoreCover(path, blue);
            File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(2));
            Assert.Equal(blue, await Read());
        }
        finally { main.Close(); }
    });

    [Theory]
    [InlineData("Dark", true)] [InlineData("Light", false)]
    public void UpdateDetailsKeepHighlightsAndProgressInsideTheWindow(string theme, bool canInstall) => WindowTestHost.Run(async () =>
    {
        ThemeManager.ApplyTheme(theme);
        var main = new MainWindow { Width = 1190, Height = 550 };
        try
        {
            main.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var notice = ReleaseAnnouncement.Parse("## Highlights\n" + string.Concat(Enumerable.Repeat(
                "- A longer release highlight with enough detail to wrap across several lines in a narrow window.\n", 5)));
            typeof(MainWindow).GetMethod("PresentUpdateAnnouncement", Instance)!.Invoke(main, [notice, "2.5.1", "2.5.0", canInstall]);
            typeof(MainWindow).GetMethod("UpdateDetails_Click", Instance)!.Invoke(main, [main, new RoutedEventArgs()]);
            Assert.Equal(notice.Highlights, ((ItemsControl)main.FindName("UpdateHighlightsList")).Items.Cast<string>());
            Assert.Equal(canInstall ? Visibility.Visible : Visibility.Collapsed, ((Button)main.FindName("BtnUpdateDownloadInstall")).Visibility);
            if (canInstall)
            {
                ((FrameworkElement)main.FindName("UpdateProgressPanel")).Visibility = Visibility.Visible;
                var progress = (TextBlock)main.FindName("UpdateProgressText");
                progress.Visibility = Visibility.Visible; progress.Text = "Downloading update... 50%";
            }
            main.UpdateLayout();
            var overlay = (FrameworkElement)main.FindName("UpdateOverlay");
            var panel = (FrameworkElement)VisualTreeHelper.GetChild(overlay, 1);
            Assert.True(panel.ActualHeight <= overlay.ActualHeight);
            Assert.True(((Button)main.FindName("BtnUpdateOpenBrowser")).IsVisible);
        }
        finally { main.Close(); }
    });

    private static string Wave(string name)
    {
        string path = Path.Combine(Environment.GetEnvironmentVariable("AUDIOAUDITOR_SETTINGS_DIR")!, name);
        using var writer = new WaveFileWriter(path, new WaveFormat(44100, 16, 1));
        float[] samples = Enumerable.Range(0, 4410).Select(i => (float)(.2 * Math.Sin(i * .04))).ToArray();
        writer.WriteSamples(samples, 0, samples.Length);
        return path;
    }

    private static byte[] Cover(Color color)
    {
        byte[] pixels = Enumerable.Range(0, 64).SelectMany(_ => new byte[] { color.B, color.G, color.R, 255 }).ToArray();
        var image = BitmapSource.Create(8, 8, 96, 96, PixelFormats.Bgra32, null, pixels, 32);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream(); encoder.Save(stream); return stream.ToArray();
    }

    private static void StoreCover(string path, byte[] bytes)
    {
        using var tags = TagLib.File.Create(path);
        tags.Tag.Pictures = [new TagLib.Picture(new TagLib.ByteVector(bytes)) { MimeType = "image/png", Type = TagLib.PictureType.FrontCover }];
        tags.Save();
    }
}
