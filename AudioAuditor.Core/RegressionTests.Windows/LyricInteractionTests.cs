using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using AudioQualityChecker;
using AudioQualityChecker.Services;

namespace AudioAuditor.Windows.RegressionTests;

public sealed class LyricInteractionTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void BlurAppliesBeforeFirstLineAndAfterRewinding() => WindowTestHost.Run(async () =>
    {
        bool animations = ThemeManager.AnimationsEnabled;
        ThemeManager.AnimationsEnabled = false;
        var main = new MainWindow();
        try
        {
            main.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            typeof(MainWindow).GetMethod("ToggleNowPlaying", Private)!.Invoke(main, [true]);
            var mode = typeof(MainWindow).GetField("_npLyricMode", Private)!;
            mode.SetValue(main, Enum.Parse(mode.FieldType, "Blur"));
            typeof(MainWindow).GetField("_npFocusedLyricsBlurRadius", Private)!.SetValue(main, 4d);
            typeof(MainWindow).GetField("_npCurrentLyrics", Private)!.SetValue(main,
                LrcParser.Parse("[00:10.00]First line\n[00:20.00]Second line"));
            typeof(MainWindow).GetField("_npTranslateEnabled", Private)!.SetValue(main, true);
            typeof(MainWindow).GetField("_npTranslatedLines", Private)!.SetValue(main, new List<string> { "Translated first", "Translated second" });
            typeof(MainWindow).GetField("_npCurrentLyricIndex", Private)!.SetValue(main, -1);
            typeof(MainWindow).GetMethod("NpBuildLyricLines", Private)!.Invoke(main, null);
            var blocks = ((Panel)main.FindName("NpLyricsPanel")).Children.OfType<Border>()
                .Select(host => host.Child).OfType<TextBlock>().ToArray();
            var lines = blocks.Where(line => line.Tag is not int).ToArray();
            var translations = blocks.Where(line => line.Tag is int).ToArray();
            Assert.Equal(2, lines.Length); Assert.Equal(2, translations.Length);
            // A blurred line's host must be cached, and a sharp line's must not: the cache is what
            // keeps the blur from re-running, and caching sharp text would change how it renders.
            void AssertCachesFollowBlur() => Assert.All(blocks, line =>
                Assert.Equal(line.Effect != null, ((Border)line.Parent).CacheMode != null));
            Assert.All(translations, line => Assert.IsType<BlurEffect>(line.Effect));
            Assert.All(lines, line => { Assert.IsType<BlurEffect>(line.Effect); Assert.True(line.Opacity < 1); Assert.True(line.Focusable); });
            AssertCachesFollowBlur();
            void Highlight(double seconds) => typeof(MainWindow).GetMethod("NpUpdateLyricHighlight", Private)!.Invoke(main, [TimeSpan.FromSeconds(seconds), true]);
            Highlight(11);
            Assert.Null(lines[0].Effect); Assert.IsType<BlurEffect>(lines[1].Effect);
            Assert.Null(translations[0].Effect); Assert.IsType<BlurEffect>(translations[1].Effect);
            AssertCachesFollowBlur();
            Highlight(0);
            Assert.All(lines, line => Assert.IsType<BlurEffect>(line.Effect));
            AssertCachesFollowBlur();
            mode.SetValue(main, Enum.Parse(mode.FieldType, "Standard"));
            Highlight(0);
            Assert.All(blocks, line => { Assert.Null(line.Effect); Assert.Equal(1, line.Opacity); });
            AssertCachesFollowBlur();
        }
        finally { main.Close(); ThemeManager.AnimationsEnabled = animations; }
    });
}
