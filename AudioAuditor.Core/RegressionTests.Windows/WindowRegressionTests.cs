using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using AudioQualityChecker;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace AudioAuditor.Windows.RegressionTests;

internal static class WindowTestHost
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        string directory = Path.Combine(Path.GetTempPath(), "audioauditor-window-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable("AUDIOAUDITOR_SETTINGS_DIR", directory);
        Environment.SetEnvironmentVariable("AUDIOAUDITOR_SENSITIVE_FILE", Path.Combine(directory, "session.dat"));
        typeof(Application).GetField("_resourceAssembly", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, typeof(MainWindow).Assembly);
        GuidanceState.MarkSeen(GuidanceMode.FirstRun);
    }

    private static readonly Lazy<Dispatcher> Ui = new(() =>
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/AudioAuditor;component/Resources/ScrollBarStyles.xaml", UriKind.Relative) });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/AudioAuditor;component/Resources/WinterDecor.xaml", UriKind.Relative) });
            ThemeManager.Initialize(); ThemeManager.OfflineModeEnabled = true; ThemeManager.CheckForUpdates = false;
            ThemeManager.FirstLaunchComplete = true; ThemeManager.CosmicNoticeDismissed = true; ThemeManager.AiConfigDismissed = true;
            ThemeManager.StatsCollectionEnabled = false; ThemeManager.CloseToTray = false; ThemeManager.DiscordRpcEnabled = false;
            ThemeManager.DonationDismissed = true; ThemeManager.Donation30DayShown = true; ThemeManager.FeedbackOneHourShown = true;
            ready.SetResult(dispatcher); Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); return ready.Task.GetAwaiter().GetResult();
    });

    internal static void Run(Func<Task> action, TimeSpan? timeout = null) => Ui.Value.InvokeAsync(action).Task.Unwrap()
        .WaitAsync(timeout ?? TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
    internal static void ShowScanChoices(OnboardingWindow window)
    {
        var heading = (TextBlock)window.FindName("StepTitle");
        var next = (Button)window.FindName("NextButton");
        for (int i = 0; heading.Text != "Choose what to measure." && i < 3; i++)
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("Choose what to measure.", heading.Text);
    }
    internal static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i); yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}

public sealed class WindowRegressionTests
{
    [Theory]
    [InlineData(3)] [InlineData(28)]
    public void LegacyBpmColumnLayoutRetainsWidthAndKeepsEstimatesAdjacent(int index) => WindowTestHost.Run(async () =>
    {
        string previous = ThemeManager.ColumnLayout;
        ThemeManager.ColumnLayout = $"BPM:{index}:88|Filename:2:300";
        var main = new MainWindow();
        try
        {
            main.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var grid = (DataGrid)main.FindName("FileGrid");
            var reported = grid.Columns.Single(column => Equals(column.Header, "Reported BPM"));
            var detected = grid.Columns.Single(column => Equals(column.Header, "Detected BPM"));
            Assert.Equal(88, reported.Width.Value);
            Assert.Equal(reported.DisplayIndex + 1, detected.DisplayIndex);
        }
        finally { main.Close(); ThemeManager.ColumnLayout = previous; ThemeManager.SavePlayOptions(); }
    });

    [Theory]
    [InlineData("Dark", "D:\\Music")]
    [InlineData("Light", "D:\\Music\\An artist with a long name\\An album with a very long descriptive name")]
    public void FolderSummaryStaysBesideItsPathAcrossHorizontalScrolling(string theme, string folder) => WindowTestHost.Run(async () =>
    {
        ThemeManager.ApplyTheme(theme);
        var main = new MainWindow();
        try
        {
            var rows = new ObservableCollection<AudioFileInfo> { new() { FolderPath = folder, FileName = "generated.wav", Status = AudioStatus.Valid } };
            var view = new ListCollectionView(rows); view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(AudioFileInfo.FolderPath)));
            var grid = (DataGrid)main.FindName("FileGrid"); grid.ItemsSource = view;
            main.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var scroll = WindowTestHost.Descendants(grid).OfType<ScrollViewer>().First();
            var summary = WindowTestHost.Descendants(grid).OfType<TextBlock>().Single(text => FolderResultHeader.GetGroup(text) != null);
            var panel = (Panel)VisualTreeHelper.GetParent(summary); var path = (TextBlock)panel.Children[0];
            var background = (Border)VisualTreeHelper.GetParent(panel);
            void Check()
            {
                Assert.InRange(summary.TranslatePoint(default, panel).X - path.ActualWidth, 7.9, 8.1);
                Assert.True(background.ActualWidth + 1 >= Math.Max(scroll.ExtentWidth, scroll.ViewportWidth));
            }
            Check(); scroll.ScrollToRightEnd(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); Check();
        }
        finally { main.Close(); }
    });

    [Theory]
    [InlineData(GuidanceMode.FirstRun)] [InlineData(GuidanceMode.Update)]
    public void GuidanceCanAdvanceWithoutChangingSavedPreferences(GuidanceMode mode) => WindowTestHost.Run(async () =>
    {
        bool offline = ThemeManager.OfflineModeEnabled, stats = ThemeManager.StatsCollectionEnabled, bpm = ThemeManager.BpmDetectionEnabled;
        var window = new OnboardingWindow(mode);
        try
        {
            window.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var next = (Button)window.FindName("NextButton"); var skip = (Button)window.FindName("SkipStepButton");
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (mode == GuidanceMode.FirstRun)
            {
                WindowTestHost.ShowScanChoices(window);
                window.ScanChoices["BPM"] = !bpm;
                skip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(bpm, window.ScanChoices["BPM"]);
            }
            Assert.Equal(offline, ThemeManager.OfflineModeEnabled); Assert.Equal(stats, ThemeManager.StatsCollectionEnabled);
            Assert.Equal(bpm, ThemeManager.BpmDetectionEnabled); Assert.False(window.StartTour);
            Assert.True(((Button)window.FindName("SkipAllButton")).IsVisible);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void ClosingTheWindowRecordsTheTrackStillPlaying() => WindowTestHost.Run(async () =>
    {
        bool previous = AudioAuditorSettings.StatsCollectionEnabled;
        AudioAuditorSettings.StatsCollectionEnabled = true;
        string title = "Close " + Guid.NewGuid().ToString("N");
        var row = new AudioFileInfo { FilePath = "close-test.flac", FileName = "close-test.flac", Artist = "Close Artist", Title = title };
        var main = new MainWindow();
        try
        {
            main.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(MainWindow).GetField("_playbackTrack", flags)!.SetValue(main, row);
            typeof(MainWindow).GetField("_playbackStartTime", flags)!.SetValue(main, DateTime.UtcNow.AddSeconds(-30));
            main.Close();

            Assert.Null(typeof(MainWindow).GetField("_playbackTrack", flags)!.GetValue(main));
            var played = LocalStatsCollector.GetSnapshot().TrackPlayCounts["Close Artist|" + row.DisplayTitle];
            Assert.Equal(1, played.PlayCount);
            Assert.InRange(played.SecondsListened, 29, 60);
        }
        finally { AudioAuditorSettings.StatsCollectionEnabled = previous; }
    });
}
