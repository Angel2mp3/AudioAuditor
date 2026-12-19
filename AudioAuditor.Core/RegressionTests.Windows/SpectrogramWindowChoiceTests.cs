using System.IO;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AudioQualityChecker;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using NAudio.Wave;

namespace AudioAuditor.Windows.RegressionTests;

public sealed class SpectrogramWindowChoiceTests : IDisposable
{
    private const int SampleRate = 44100;
    private const double ToneHz = 5003.3;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "spectrogram-window-" + Guid.NewGuid().ToString("N"));

    public SpectrogramWindowChoiceTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, true);

    /// <summary>A loud tone that falls between two FFT bins over digital silence, so all other light in the picture comes from the window.</summary>
    private string WriteTone()
    {
        string path = Path.Combine(_directory, "tone.wav");
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1));
        for (int i = 0; i < SampleRate * 4; i++) writer.WriteSample((float)(.5 * Math.Sin(2 * Math.PI * ToneHz * i / SampleRate)));
        return path;
    }

    private static T? Field<T>(object target, string name) where T : class
        => (T?)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);

    /// <summary>The level at a frequency in the middle column of the picture.</summary>
    private static double LevelAt(SpectrogramData data, double hz)
        => data.LevelsDb![(int)Math.Round((1 - data.Metadata.FractionOf(hz)) * (data.Height - 1)) * data.Width + data.Width / 2];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PickingAWindowInTheLargeViewerRedrawsThePictureWithIt(bool highFidelity) => WindowTestHost.Run(async () =>
    {
        var oldWindow = ThemeManager.SpectrogramWindowFunction;
        bool oldHiFi = ThemeManager.SpectrogramHiFiMode;
        ThemeManager.SpectrogramWindowFunction = SpectrogramWindowFunction.Kaiser;
        ThemeManager.SpectrogramHiFiMode = highFidelity;
        var row = new AudioFileInfo { FilePath = WriteTone(), FileName = "tone.wav", DurationSeconds = 4 };
        var main = new MainWindow();
        main.Show();
        var viewer = new SpectrogramViewWindow(row, main) { Owner = main, Width = 1100, Height = 700 };
        try
        {
            viewer.Show();
            var choices = (ComboBox)viewer.FindName("WindowCombo");
            var pictures = new Dictionary<string, (SpectrogramData Data, byte[] Pixels)>();
            // Kaiser comes first and last, so going back has to bring the first picture back.
            foreach (string name in new[] { "Kaiser", "Blackman-Harris", "Hann", "Kaiser" })
            {
                var item = choices.Items.OfType<ComboBoxItem>().Single(i => (string)i.Content == name);
                choices.SelectedItem = item;
                var wanted = (SpectrogramWindowFunction)item.Tag;
                for (int i = 0; i < 800 && !(Field<SpectrogramData>(viewer, "_data")?.Metadata.Window == wanted
                    && Field<BitmapSource>(viewer, "_bitmap") != null); i++) await Task.Delay(25);

                var data = Field<SpectrogramData>(viewer, "_data");
                Assert.NotNull(data);
                Assert.Equal(wanted, data.Metadata.Window);
                Assert.Equal(wanted, ThemeManager.SpectrogramWindowFunction);
                Assert.Equal(highFidelity, data.Metadata.HighFidelity);
                var bitmap = Field<BitmapSource>(viewer, "_bitmap")!;
                var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
                bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
                if (pictures.TryGetValue(name, out var before)) Assert.Equal(before.Pixels, pixels);
                else pictures[name] = (data, pixels);
                Console.WriteLine($"{name}, HiFi {highFidelity}: " + string.Join(", ",
                    new[] { 5003.3, 5100, 5250, 5500, 7000, 12000 }.Select(hz => $"{hz:0} Hz {LevelAt(data, hz):0.0} dB")));
                Save(viewer, $"window-{name}-{(highFidelity ? "hifi" : "standard")}.png");
            }

            Assert.NotEqual(pictures["Kaiser"].Pixels, pictures["Blackman-Harris"].Pixels);
            Assert.NotEqual(pictures["Kaiser"].Pixels, pictures["Hann"].Pixels);
            Assert.NotEqual(pictures["Blackman-Harris"].Pixels, pictures["Hann"].Pixels);

            // Each window spreads a tone in its own way: Hann leaks most beside it and Kaiser least.
            double Beside(string name) => LevelAt(pictures[name].Data, 5100);
            Assert.True(Beside("Hann") > Beside("Blackman-Harris") + 5);
            Assert.True(Beside("Blackman-Harris") > Beside("Kaiser") + 5);
        }
        finally
        {
            viewer.Close(); main.Close();
            ThemeManager.SpectrogramWindowFunction = oldWindow;
            ThemeManager.SpectrogramHiFiMode = oldHiFi;
        }
    });

    [Fact]
    public void RestingThePointerOnTheLargePictureShowsNoPopup() => WindowTestHost.Run(() =>
    {
        var main = new MainWindow();
        main.Show();
        var viewer = new SpectrogramViewWindow(new AudioFileInfo { FilePath = WriteTone(), FileName = "tone.wav", DurationSeconds = 4 }, main) { Owner = main };
        try
        {
            viewer.Show();
            // A tooltip on anything around the picture opens over it too.
            for (System.Windows.DependencyObject? part = (System.Windows.DependencyObject)viewer.FindName("SpectImage"); part != null; part = VisualTreeHelper.GetParent(part))
                Assert.Null(ToolTipService.GetToolTip(part));
        }
        finally { viewer.Close(); main.Close(); }
        return Task.CompletedTask;
    });

    private static void Save(System.Windows.Window window, string name)
    {
        window.UpdateLayout();
        var picture = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        picture.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(picture));
        using var stream = File.Create(Path.Combine(AppContext.BaseDirectory, name));
        encoder.Save(stream);
    }
}
