using System.IO;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Threading;
using AudioQualityChecker;
using AudioQualityChecker.Services;

namespace AudioAuditor.Windows.RegressionTests;

/// <summary>Slow translations and lookups must never land on a different song or different lyrics.</summary>
public sealed class LyricRaceTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private sealed class Harness(MainWindow main)
    {
        public readonly List<(List<string> Lines, string From, string To, TaskCompletionSource<List<string>> Reply)> Requests = [];

        public T Get<T>(string field) => (T)typeof(MainWindow).GetField(field, Private)!.GetValue(main)!;
        public void Set(string field, object? value) => typeof(MainWindow).GetField(field, Private)!.SetValue(main, value);
        public object? Call(string method, params object?[] arguments) =>
            typeof(MainWindow).GetMethod(method, Private)!.Invoke(main, arguments);

        public void HoldTranslations() => Set("_npTranslateLines", new Func<List<string>, string, string, Task<List<string>>>((lines, from, to) =>
        {
            var reply = new TaskCompletionSource<List<string>>();
            Requests.Add((lines, from, to, reply));
            return reply.Task;
        }));

        public async Task Answer(int request)
        {
            var (lines, _, to, reply) = Requests[request];
            reply.SetResult(lines.Select(line => $"{to}: {line}").ToList());
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }

        public string[] Translations() => ((Panel)main.FindName("NpLyricsPanel")).Children.OfType<Border>()
            .Select(host => host.Child).OfType<TextBlock>().Where(line => line.Tag is int).Select(line => line.Text).ToArray();
    }

    private static void Run(Func<MainWindow, Harness, Task> test) => WindowTestHost.Run(async () =>
    {
        var (offline, from, to) = (ThemeManager.OfflineModeEnabled, NowPlayingSettings.NpTranslateFrom, NowPlayingSettings.NpTranslateTo);
        bool translate = ThemeManager.NpTranslateEnabled;
        var main = new MainWindow();
        try
        {
            main.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            typeof(MainWindow).GetMethod("ToggleNowPlaying", Private)!.Invoke(main, [true]);
            var harness = new Harness(main);
            harness.HoldTranslations();
            ThemeManager.OfflineModeEnabled = false;
            NowPlayingSettings.NpTranslateFrom = "es"; NowPlayingSettings.NpTranslateTo = "en";
            harness.Set("_npTranslateEnabled", true);
            await test(main, harness);
        }
        finally
        {
            main.Close();
            (ThemeManager.OfflineModeEnabled, NowPlayingSettings.NpTranslateFrom, NowPlayingSettings.NpTranslateTo) = (offline, from, to);
            ThemeManager.NpTranslateEnabled = translate;
        }
    });

    private static LyricsResult Lyrics(string line) => LrcParser.Parse($"[00:10.00]{line} one\n[00:20.00]{line} two");

    [Fact]
    public void LateTranslationNeverShowsOnTheNextLyrics() => Run(async (_, np) =>
    {
        np.Call("NpApplyLyrics", Lyrics("first"));
        np.Call("NpApplyLyrics", Lyrics("second"));
        Assert.Equal(2, np.Requests.Count); // the second lyrics don't wait for the first reply
        await np.Answer(0);
        Assert.Empty(np.Translations());
        await np.Answer(1);
        Assert.Equal(["en: second one", "en: second two"], np.Translations());
    });

    [Fact]
    public void ChangingTheLanguageReplacesATranslationInProgress() => Run(async (main, np) =>
    {
        np.Call("NpApplyLyrics", Lyrics("line"));
        np.Call("NpTranslateSettings_Click", main, new System.Windows.RoutedEventArgs());
        var target = (ComboBox)main.FindName("NpTranslateToCombo");
        Assert.Equal("en", ((ComboBoxItem)target.SelectedItem).Tag);
        target.SelectedItem = target.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, "de"));
        Assert.Equal(["en", "de"], np.Requests.Select(request => request.To));
        await np.Answer(1);
        await np.Answer(0);
        Assert.Equal(["de: line one", "de: line two"], np.Translations());
        Assert.Contains("NpTranslateTo=de", File.ReadAllText(Path.Combine(AppPaths.AppDataDirectory, "options.txt")));
    });

    [Fact]
    public void LoadingAnLrcFileDropsTheOldTranslation() => Run(async (_, np) =>
    {
        np.Call("NpApplyLyrics", Lyrics("old"));
        await np.Answer(0);
        Assert.NotEmpty(np.Translations());
        string file = Path.Combine(AppPaths.AppDataDirectory, "sample.lrc");
        File.WriteAllText(file, "[00:01.00]new one\n[00:02.00]new two");
        var data = new System.Windows.DataObject(System.Windows.DataFormats.FileDrop, new[] { file });
        var drop = (System.Windows.DragEventArgs)Activator.CreateInstance(typeof(System.Windows.DragEventArgs), BindingFlags.Instance | BindingFlags.NonPublic, null,
            [data, System.Windows.DragDropKeyStates.None, System.Windows.DragDropEffects.Copy, new Button(), default(System.Windows.Point)], null)!;
        np.Call("NpLyrics_Drop", null, drop);
        Assert.Equal("new one", np.Get<LyricsResult>("_npCurrentLyrics").Lines[0].Text);
        Assert.Empty(np.Translations());
    });

    [Fact]
    public void LyricsChosenForThePreviousSongAreNotUsed() => Run((_, np) =>
    {
        np.Call("NpApplyLyrics", Lyrics("current"));
        Assert.False((bool)np.Call("NpApplyLyricsFor", "C:\\Music\\previous-sample.flac", Lyrics("previous"))!);
        Assert.Equal("current one", np.Get<LyricsResult>("_npCurrentLyrics").Lines[0].Text);
        return Task.CompletedTask;
    });

    [Fact]
    public void LyricsSourceIsRemembered() => Run((main, np) =>
    {
        np.Call("NpSetLyricProvider", 3);
        Assert.Equal("LrcLib", NowPlayingSettings.NpLyricSource);
        np.Set("_npPrefsLoaded", false); np.Set("_npProviderIndex", 0);
        np.Call("NpLoadPreferences");
        Assert.Equal(3, np.Get<int>("_npProviderIndex"));
        np.Call("NpSetLyricProvider", 0);
        return Task.CompletedTask;
    });

    [Fact]
    public void LyricsModeButtonOnlySwitches() => Run((main, np) =>
    {
        var button = (Button)main.FindName("NpFocusedLyricsBtn");
        string Mode() => np.Get<object>("_npLyricMode").ToString()!;
        string before = Mode();
        button.RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
        Assert.NotEqual(before, Mode());
        Assert.NotEqual("Uniform", Mode());
        button.RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(before, Mode());
        Assert.Equal(System.Windows.Visibility.Collapsed, ((System.Windows.FrameworkElement)main.FindName("NpControlsPanel")).Visibility);
        return Task.CompletedTask;
    });
}
