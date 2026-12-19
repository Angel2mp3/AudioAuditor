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

namespace AudioAuditor.Windows.RegressionTests;

public sealed class VisualParityAuditTests
{
    [Fact]
    public void RenderCurrentWpfVisualBaseline() => WindowTestHost.Run(async () =>
    {
        string? output = Environment.GetEnvironmentVariable("AUDIOAUDITOR_VISUAL_AUDIT_DIR");
        if (string.IsNullOrWhiteSpace(output)) return;
        Directory.CreateDirectory(output);
        string wave = Path.Combine(output, "visual-audit.wav");
        using (var writer = new NAudio.Wave.WaveFileWriter(wave, new NAudio.Wave.WaveFormat(44100, 16, 2)))
        {
            var samples = new float[44100 * 2 * 2];
            for (int i = 0; i < samples.Length; i += 2)
            {
                samples[i] = (float)(0.25 * Math.Sin(2 * Math.PI * 440 * (i / 2) / 44100));
                samples[i + 1] = (float)(0.2 * Math.Sin(2 * Math.PI * 880 * (i / 2) / 44100));
            }
            writer.WriteSamples(samples, 0, samples.Length);
        }
        File.WriteAllText(Path.ChangeExtension(wave, ".lrc"),
            "[00:00.00]First synthetic lyric line\n[00:01.00]Second synthetic lyric line");
        var cover = new DrawingVisual();
        using (DrawingContext context = cover.RenderOpen())
        {
            context.DrawRectangle(Brushes.DarkSlateBlue, null, new Rect(0, 0, 96, 96));
            context.DrawEllipse(Brushes.Gold, null, new Point(48, 48), 28, 28);
        }
        var coverBitmap = new RenderTargetBitmap(96, 96, 96, 96, PixelFormats.Pbgra32);
        coverBitmap.Render(cover);
        var coverEncoder = new PngBitmapEncoder();
        coverEncoder.Frames.Add(BitmapFrame.Create(coverBitmap));
        using (var coverBytes = new MemoryStream())
        using (var audio = TagLib.File.Create(wave))
        {
            coverEncoder.Save(coverBytes);
            audio.GetTag(TagLib.TagTypes.Id3v2, true).Pictures =
                [new TagLib.Picture(new TagLib.ByteVector(coverBytes.ToArray())) { MimeType = "image/png", Type = TagLib.PictureType.FrontCover }];
            audio.Save();
        }

        ThemeManager.ApplyTheme("Blurple");
        NowPlayingSettings.ShowMiniPlayerButton = true;
        NowPlayingSettings.ShowWrappedButton = false;
        ThemeManager.SavePlayOptions();
        File.Copy(GuidanceState.OptionsPath, Path.Combine(output, "fixture-options.txt"), overwrite: true);
        var track = new AudioFileInfo
        {
            FilePath = wave, FileName = "An unusually long title - synthetic audio.wav",
            Title = "An unusually long title to check trimming and layout",
            Artist = "Synthetic artist", Album = "Synthetic album", Status = AudioStatus.Fake,
            SampleRate = 44100, BitsPerSample = 16, Channels = 2, Duration = "0:02",
            DurationSeconds = 2, FolderPath = Path.GetDirectoryName(wave)!,
            HasClipping = true, ClippingPercentage = 0.2
        };
        var main = new MainWindow();
        try
        {
            main.Show(); await Settle();
            await Render(main, output, "main-empty", 1190, 650);
            Files(main).Add(track);
            await Render(main, output, "main-1190", 1190, 650);
            await Render(main, output, "main-125", 1190, 650, 1.25);
            await Render(main, output, "main-150", 1190, 650, 1.5);
            var secondTrack = new AudioFileInfo
            {
                FilePath = wave + ".second", FileName = "Second synthetic audio.wav", Title = "Second synthetic title",
                Artist = "Second artist", Status = AudioStatus.Valid, Duration = "0:02", DurationSeconds = 2
            };
            Files(main).Add(secondTrack);
            main.FileGrid.SelectedIndex = 0;
            await Render(main, output, "main-selected-alt", 1190, 650);
            Files(main).Remove(secondTrack); main.FileGrid.SelectedIndex = -1;
            await Render(main, output, "main-wide", 1500, 850);
            main.Width = 1190; main.MinWidth = 900;
            await Render(main, output, "main-900", 900, 550);
            main.MinWidth = 1190;
            Call(main, "ToggleNowPlaying", true);
            await Render(main, output, "now-playing", 1190, 700);
            var npPlayer = (AudioPlayer)typeof(MainWindow).GetField("_player", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;
            typeof(AudioPlayer).GetField("_currentFile", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(npPlayer, wave);
            Call(main, "NpSetTrack", track);
            await Render(main, output, "now-playing-track", 1190, 700);
            typeof(MainWindow).GetField("_npLyricsHidden", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(main, true);
            Call(main, "NpApplyLyricsOffMode");
            await Render(main, output, "now-playing-art-mode", 1190, 700);
            typeof(MainWindow).GetField("_npLyricsHidden", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(main, false);
            Call(main, "NpApplyLyricsOffMode");
            Call(main, "NpShowControls");
            await Render(main, output, "now-playing-controls", 1190, 700);
            Call(main, "ToggleNowPlaying", false);

            var settings = new SettingsWindow { Owner = main };
            try
            {
                settings.Show(); await Settle();
                var tabs = (TabControl)settings.FindName("SettingsTabControl");
                foreach (TabItem tab in tabs.Items)
                {
                    tabs.SelectedItem = tab;
                    await Render(settings, output, "settings-" + tab.Tag, 740, 740);
                }
            }
            finally { settings.Close(); }

            var rows = new List<AudioFileInfo> { track };
            await RenderStandalone(new CreditsWindow(), main, output);
            await RenderStandalone(new QueueWindow(new ObservableCollection<AudioFileInfo>(rows), () => rows), main, output);
            var capabilities = new AiCapabilityWindow(main);
            await RenderStandalone(capabilities, main, output, "DetectionCapabilitiesWindow",
                ready: () => capabilities.StatusText.Text is "Availability checked." or "Availability could not be checked. Try Refresh.");
            await RenderStandalone(new AiEvidenceWindow(main, track.FileName!, "Synthetic offline evidence", null,
                "Synthetic offline evidence details.", "{}"), main, output, "AnalysisDetailsWindow");
            await RenderStandalone(new MetadataEditorWindow(track, main), main, output);
            await RenderStandalone(new MetadataStripWindow(rows, main), main, output);
            await RenderStandalone(new PasteMetadataWindow(rows, main), main, output);
            await RenderStandalone(new WriteAnalysisWindow(rows, main), main, output);
            await RenderStandalone(new RestoreBackupWindow(rows, main), main, output);
            await RenderStandalone(new DuplicateDetectionWindow(rows), main, output);
            await RenderStandalone(new BatchEditorWindow(rows, main, (_, _) => { }, BatchEditorTab.ManualEdit), main, output);
            await RenderStandalone(new ErrorDialog("Test message", "Synthetic error text.", main), main, output);
            await RenderStandalone(new CdRipCheckerWindow(main), main, output);
            await RenderStandalone(new ExtendedFormatsWindow(), main, output);
            await RenderStandalone(new UserGuideWindow(main, "verdicts"), main, output, width: 928, height: 703);
            await RenderStandalone(new OnboardingWindow(GuidanceMode.FirstRun), main, output, "WelcomeWindow-FirstRun");
            await RenderStandalone(new OnboardingWindow(GuidanceMode.Update), main, output, "WelcomeWindow-Update");
            var spectrogram = new SpectrogramViewWindow(track, main);
            await RenderStandalone(spectrogram, main, output,
                ready: () => spectrogram.FindName("SpectImage") is Image { Source: not null });
            var comparison = new SpectrogramCompareWindow(wave, wave);
            await RenderStandalone(comparison, main, output,
                ready: () => comparison.FindName("ImageA") is Image { Source: not null });
            var difference = new SpectrogramCompareWindow(wave, wave);
            difference.BtnOverlay.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await RenderStandalone(difference, main, output, "SpectrogramCompareWindow-DbDifference",
                ready: () => difference.FindName("DiffImage") is Image { Source: not null });
            await RenderStandalone(new WaveformCompareWindow(wave, wave), main, output);
            var player = (AudioPlayer)typeof(MainWindow).GetField("_player", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;
            await RenderStandalone(new SheetMusicResultsWindow(rows), main, output);
            track.AudioDefects = new AudioDefectResult
            {
                Status = AudioDefectStatus.SuspectedDefects, Sensitivity = AudioDefectSensitivity.Conservative,
                SampleRate = 44100, ChannelCount = 2, CoverageSeconds = 2,
                Findings = [new AudioDefectFinding
                {
                    Kind = AudioDefectKind.ClickPop, StartSeconds = .75, EndSeconds = .752,
                    Channels = [0], Evidence = "Synthetic transient above the surrounding noise floor."
                }],
                Counts = new() { [AudioDefectKind.ClickPop] = 1 }, Details = "One synthetic click for visual review.",
                SourceLength = new FileInfo(wave).Length, SourceLastWriteUtc = new FileInfo(wave).LastWriteTimeUtc,
                StreamIdentity = "default-audio"
            };
            await RenderStandalone(new AudioDefectReviewWindow(track, () => true, _ => { }, (_, _) => Task.CompletedTask), main, output,
                width: 980, height: 700);
            var mini = new MiniPlayerWindow(player, () => { }, () => { }, () => { }, () => { },
                () => track, () => { }, () => { }, () => { });
            // Artwork loads in the background; capture once it is shown.
            await RenderStandalone(mini, main, output, ready: () => mini.CoverImage.Source != null);
            ThemeManager.StatsCollectionEnabled = true;
            LocalStatsCollector.Reset();
            LocalStatsCollector.RecordTrackPlayed(track, 125.5);
            LocalStatsCollector.RecordScan(1, 12345);
            main.ShowWrappedOverlay();
            await Render(main, output, "WrappedWindow-Populated", 1190, 700);
            Call(main, "HideWrappedOverlay");
            LocalStatsCollector.Reset();
            main.ShowWrappedOverlay();
            await Render(main, output, "WrappedWindow", 1190, 700);
            Call(main, "HideWrappedOverlay");
            ThemeManager.ApplyTheme("Light");
            await Render(main, output, "main-light", 1190, 650);
        }
        finally { main.Close(); }
        Console.WriteLine("VISUAL_AUDIT_OUTPUT=" + output);
    }, TimeSpan.FromMinutes(5));

    private static ObservableCollection<AudioFileInfo> Files(MainWindow main) =>
        (ObservableCollection<AudioFileInfo>)typeof(MainWindow)
            .GetField("_files", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;

    private static void Call(MainWindow main, string method, params object[] args) =>
        typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, args);

    private static async Task Settle()
    {
        await Task.Delay(100);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    private static async Task RenderStandalone(Window window, MainWindow owner, string output, string? name = null,
        Func<bool>? ready = null, int width = 0, int height = 0)
    {
        try
        {
            window.Owner ??= owner;
            window.Show();
            await Settle();
            if (ready != null)
            {
                for (int attempt = 0; attempt < 900 && !ready(); attempt++) await Settle();
                if (!ready()) throw new TimeoutException(window.GetType().Name + " did not finish rendering.");
            }
            var content = (FrameworkElement)window.Content;
            await Render(window, output, name ?? window.GetType().Name,
                width > 0 ? width : (int)Math.Round(content.ActualWidth),
                height > 0 ? height : (int)Math.Round(content.ActualHeight));
        }
        finally { window.Close(); }
    }

    private static async Task Render(Window window, string output, string name, int width, int height, double scale = 1)
    {
        window.Width = width; window.Height = height; window.UpdateLayout(); await Settle();
        var content = (FrameworkElement)window.Content;
        // Match the requested client area, excluding the native Windows title bar from the comparison.
        window.Width += width - content.ActualWidth;
        window.Height += height - content.ActualHeight;
        window.UpdateLayout(); await Settle();
        content.Measure(new Size(width, height));
        content.Arrange(new Rect(0, 0, width, height));
        content.UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.Render);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(output, name + ".png"));
        encoder.Save(stream);
    }
}
