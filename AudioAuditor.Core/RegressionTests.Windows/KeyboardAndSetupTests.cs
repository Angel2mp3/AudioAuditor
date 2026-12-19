using System.Collections.ObjectModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AudioQualityChecker;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using NAudio.Wave;

namespace AudioAuditor.Windows.RegressionTests;

public sealed class KeyboardAndSetupTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(Key.Left, 2, 0)]
    [InlineData(Key.Right, 2, 7)]
    [InlineData(Key.PageUp, 80, 90)]
    [InlineData(Key.PageDown, 10, 0)]
    [InlineData(Key.Home, 50, 0)]
    [InlineData(Key.End, 50, 90)]
    public void SeekKeysClampToTheTrack(Key key, double current, double expected)
    {
        var type = typeof(MainWindow).Assembly.GetType("AudioQualityChecker.Services.SeekBarInput")!;
        var method = type.GetMethod("TryKeyboardPosition", BindingFlags.Static | BindingFlags.NonPublic)!;
        object[] args = { key, current, 90d, 0d };
        Assert.True((bool)method.Invoke(null, args)!);
        Assert.Equal(expected, args[3]);
    }

    [Fact]
    public void StartupWorkWaitsForGuidanceAndDrainsBeforeIdle() => WindowTestHost.Run(async () =>
    {
        bool restore = ThemeManager.RestoreLastSessionEnabled;
        ThemeManager.RestoreLastSessionEnabled = false;
        var main = new MainWindow();
        try
        {
            var order = new List<int>();
            var enqueue = typeof(MainWindow).GetMethod("AfterStartupGuidance", Private)!;
            enqueue.Invoke(main, new object[] { (Action)(() => order.Add(1)) });
            enqueue.Invoke(main, new object[] { (Action)(() => order.Add(2)) });
            Assert.Empty(order);
            main.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(new[] { 1, 2 }, order);
        }
        finally { main.Close(); ThemeManager.RestoreLastSessionEnabled = restore; }
    });

    [Fact]
    public void GridEnterAndDeleteUseTheExistingFileCommands() => WindowTestHost.Run(async () =>
    {
        var main = new MainWindow();
        try
        {
            main.Show(); main.Activate(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var grid = (DataGrid)main.FindName("FileGrid");
            var row = new AudioFileInfo { FileName = "Generated.wav" };
            grid.ItemsSource = new[] { row }; grid.SelectedItem = row; grid.Focus();
            var calls = new List<string>();
            typeof(MainWindow).GetField("FileActionInvokedForTest", Private)!.SetValue(main, (Action<string>)calls.Add);
            foreach (var key in new[] { Key.Enter, Key.Delete })
            {
                var input = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main), 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                grid.RaiseEvent(input); Assert.True(input.Handled);
            }
            Assert.Equal(new[] { "PlayFile", "RemoveFromList" }, calls);
        }
        finally { main.Close(); }
    });

    [Fact]
    public void ArrowsStayWithFocusedControlsAndF6MovesBetweenRegions() => WindowTestHost.Run(async () =>
    {
        var main = new MainWindow();
        try
        {
            main.Show(); main.Activate(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var grid = (DataGrid)main.FindName("FileGrid");
            var files = new ObservableCollection<AudioFileInfo>(Enumerable.Range(0, 30).Select(i => new AudioFileInfo { FileName = "Track " + i }));
            grid.ItemsSource = files; grid.SelectedIndex = 2; grid.Focus();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            double volume = ((Slider)main.FindName("VolumeSlider")).Value;
            var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main), Environment.TickCount, Key.Up) { RoutedEvent = Keyboard.KeyDownEvent };
            typeof(MainWindow).GetMethod("OnKeyDown", Private)!.Invoke(main, [key]);
            Assert.Equal(volume, ((Slider)main.FindName("VolumeSlider")).Value);
            var seek = (Slider)main.FindName("SeekSlider");
            seek.Focus();
            var navigate = typeof(MainWindow).GetMethod("TryNavigationShortcut", Private)!;
            Assert.True((bool)navigate.Invoke(main, [Key.F6, ModifierKeys.None, false, false])!);
            Assert.True(((Slider)main.FindName("VolumeSlider")).IsKeyboardFocusWithin);
            Assert.True((bool)navigate.Invoke(main, [Key.F6, ModifierKeys.Shift, false, false])!);
            Assert.True(seek.IsKeyboardFocusWithin);
            var input = (TextBox)main.FindName("SearchBox"); input.Text = "keep"; input.Focus();
            var enter = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main), 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent };
            typeof(MainWindow).GetMethod("OnKeyDown", Private)!.Invoke(main, [enter]);
            Assert.Equal("keep", input.Text);
        }
        finally { main.Close(); }
    });

    [Theory]
    [InlineData(PlaybackState.Playing)] [InlineData(PlaybackState.Paused)]
    public void MediaStopStopsRatherThanPausesEvenWhileTyping(PlaybackState state) => WindowTestHost.Run(async () =>
    {
        var main = new MainWindow();
        try
        {
            main.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var player = (AudioPlayer)typeof(MainWindow).GetField("_player", Private)!.GetValue(main)!;
            var output = new TestOutput { PlaybackState = state };
            typeof(AudioPlayer).GetField("_waveOut", Private)!.SetValue(player, output);
            ((TextBox)main.FindName("SearchBox")).Focus();
            var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main), 0, Key.MediaStop) { RoutedEvent = Keyboard.KeyDownEvent };
            typeof(MainWindow).GetMethod("OnKeyDown", Private)!.Invoke(main, [key]);
            Assert.True(key.Handled); Assert.Equal(1, output.StopCalls); Assert.True(player.IsStopped);
        }
        finally { main.Close(); }
    });

    private sealed class TestOutput : IWavePlayer
    {
        public PlaybackState PlaybackState { get; set; }
        public WaveFormat OutputWaveFormat { get; } = new(44100, 16, 2);
        public float Volume { get; set; }
        public int StopCalls { get; private set; }
        public event EventHandler<StoppedEventArgs>? PlaybackStopped { add { } remove { } }
        public void Init(IWaveProvider provider) { }
        public void Play() => PlaybackState = PlaybackState.Playing;
        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void Stop() { StopCalls++; PlaybackState = PlaybackState.Stopped; }
        public void Dispose() { }
    }

    [Fact]
    public void MouseOnlyMuteControlAcceptsKeyboardActivation() => WindowTestHost.Run(async () =>
    {
        var main = new MainWindow();
        try
        {
            main.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var icon = (FrameworkElement)main.FindName("VolumeIcon");
            var volume = (Slider)main.FindName("VolumeSlider");
            volume.Value = 63;
            Assert.True(icon.Focusable);
            icon.Focus();
            icon.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main), 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
            Assert.Equal(0, volume.Value);
            icon.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main), 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
            Assert.Equal(63, volume.Value);
        }
        finally { main.Close(); }
    });

    [Fact]
    public void EachOptionalAiCheckKeepsItsResultsColumnVisibleWithoutEnablingLocalModels() => WindowTestHost.Run(() =>
    {
        bool local = ThemeManager.DefaultAiDetectionEnabled, experimental = ThemeManager.ExperimentalAiDetection,
            cosmic = ThemeManager.CosmicAiDetection, openAi = ThemeManager.OpenAiProvenanceBatchEnabled,
            resemble = ThemeManager.ResembleWatermarkEnabled;
        string hidden = ThemeManager.HiddenColumns;
        try
        {
            ThemeManager.DefaultAiDetectionEnabled = ThemeManager.ExperimentalAiDetection = ThemeManager.CosmicAiDetection =
                ThemeManager.OpenAiProvenanceBatchEnabled = ThemeManager.ResembleWatermarkEnabled = false;
            Action<bool>[] providers =
            {
                value => ThemeManager.ExperimentalAiDetection = value,
                value => ThemeManager.CosmicAiDetection = value,
                value => ThemeManager.OpenAiProvenanceBatchEnabled = value,
                value => ThemeManager.ResembleWatermarkEnabled = value
            };
            foreach (var enable in providers)
            {
                enable(true); ThemeManager.SyncHiddenColumnsWithAnalysisOptions();
                Assert.DoesNotContain("AI", ThemeManager.GetHiddenColumnSet());
                Assert.False(ThemeManager.IsAnalysisColumnEnabled("AI"));
                enable(false); ThemeManager.SyncHiddenColumnsWithAnalysisOptions();
                Assert.Contains("AI", ThemeManager.GetHiddenColumnSet());
            }
        }
        finally
        {
            ThemeManager.DefaultAiDetectionEnabled = local; ThemeManager.ExperimentalAiDetection = experimental;
            ThemeManager.CosmicAiDetection = cosmic; ThemeManager.OpenAiProvenanceBatchEnabled = openAi;
            ThemeManager.ResembleWatermarkEnabled = resemble; ThemeManager.HiddenColumns = hidden;
        }
        return Task.CompletedTask;
    });

    [Fact]
    public void SetupIncludesAdvancedChecksWithoutChangingSavedChoices() => WindowTestHost.Run(async () =>
    {
        bool mdct = ThemeManager.MdctAlignmentCheckEnabled, experimental = ThemeManager.ExperimentalAiDetection;
        var setup = new OnboardingWindow(GuidanceMode.FirstRun);
        try
        {
            setup.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(mdct, setup.ScanChoices["MDCT"]);
            Assert.Equal(experimental, setup.ScanChoices["Experimental AI"]);
            ((Button)setup.FindName("NextButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WindowTestHost.ShowScanChoices(setup);
            setup.ScanChoices["MDCT"] = !mdct; setup.ScanChoices["Experimental AI"] = !experimental;
            ((Button)setup.FindName("SkipStepButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(mdct, setup.ScanChoices["MDCT"]);
            Assert.Equal(experimental, setup.ScanChoices["Experimental AI"]);
            Assert.Equal(mdct, ThemeManager.MdctAlignmentCheckEnabled);
            Assert.Equal(experimental, ThemeManager.ExperimentalAiDetection);
        }
        finally { setup.Close(); }
    });

    [Fact]
    public void PreviouslyShownCosmicNoticeDoesNotRepeatOnNewVersions() => WindowTestHost.Run(async () =>
    {
        bool dismissed = ThemeManager.CosmicNoticeDismissed;
        string seen = ThemeManager.CosmicNoticeShownVersion;
        var main = new MainWindow();
        try
        {
            main.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            ThemeManager.CosmicNoticeDismissed = false; ThemeManager.CosmicNoticeShownVersion = "1.0.0";
            typeof(MainWindow).GetMethod("MaybeShowCosmicNotice", Private)!.Invoke(main, null);
            Assert.False(((FrameworkElement)main.FindName("CosmicNoticeOverlay")).IsVisible);
            main.ShowCosmicNotice();
            Assert.True(((FrameworkElement)main.FindName("CosmicNoticeOverlay")).IsVisible);
            ((FrameworkElement)main.FindName("CosmicNoticeOverlay")).RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main), 0, Key.Escape) { RoutedEvent = Keyboard.KeyDownEvent });
            Assert.False(((FrameworkElement)main.FindName("CosmicNoticeOverlay")).IsVisible);
        }
        finally { main.Close(); ThemeManager.CosmicNoticeDismissed = dismissed; ThemeManager.CosmicNoticeShownVersion = seen; }
    });
}
