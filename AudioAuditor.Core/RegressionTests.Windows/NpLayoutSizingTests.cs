using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using AudioQualityChecker;
using AudioQualityChecker.Services;

namespace AudioAuditor.Windows.RegressionTests;

public sealed class NpLayoutSizingTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static T Get<T>(MainWindow main, string field) => (T)typeof(MainWindow).GetField(field, Private)!.GetValue(main)!;
    private static void Set(MainWindow main, string field, object value) => typeof(MainWindow).GetField(field, Private)!.SetValue(main, value);
    private static void Call(MainWindow main, string method, params object[] args) => typeof(MainWindow).GetMethod(method, Private)!.Invoke(main, args);
    private static T Find<T>(MainWindow main, string name) where T : class => (T)main.FindName(name);

    private static async Task<MainWindow> OpenNowPlaying(double width, double height)
    {
        var main = new MainWindow { Width = width, Height = height };
        main.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Call(main, "ToggleNowPlaying", true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        return main;
    }

    private static void ClearSavedSizes(MainWindow main)
    {
        foreach (var field in new[] { "_npCoverSize", "_npTitleSize", "_npSubTextSize", "_npLyricsSize", "_npVizSize" })
            Set(main, field, 0);
    }

    [Fact]
    public void AutomaticSizesFollowALiveResizeButSavedSizesStayPut() => WindowTestHost.Run(async () =>
    {
        var main = await OpenNowPlaying(1360, 700);
        try
        {
            ClearSavedSizes(main);
            Call(main, "NpApplyLayoutSizes");
            var title = Find<TextBlock>(main, "NpBigTitle");
            var cover = Find<Image>(main, "NpCoverImage");
            double smallTitle = title.FontSize, smallCover = cover.MaxWidth, smallTitleWidth = title.MaxWidth;
            double smallHeight = main.ActualHeight, smallWidth = main.ActualWidth;
            Assert.Equal(NpAutoLayout.Compute(main.ActualHeight, 5000).Title, smallTitle);

            main.Width = 1700; main.Height = 1080;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(NpAutoLayout.Compute(main.ActualHeight, 5000).Title, title.FontSize);
            // The OS may cap both requested sizes on a small or heavily scaled display.
            if (main.ActualHeight >= smallHeight + 50)
            {
                Assert.True(title.FontSize > smallTitle);
                Assert.True(cover.MaxWidth > smallCover);
            }
            if (main.ActualWidth > smallWidth)
                Assert.True(title.MaxWidth > smallTitleWidth, "the title's width limit must follow a resize without re-entering Now Playing");

            Set(main, "_npTitleSize", 41);
            Call(main, "NpApplyLayoutSizes");
            main.Height = 800;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(41, title.FontSize);
        }
        finally { main.Close(); }
    });

    [Fact]
    public void MovingOneLayoutSliderLeavesTheOtherAutomaticSizesAlone() => WindowTestHost.Run(async () =>
    {
        var main = await OpenNowPlaying(1360, 700);
        try
        {
            ClearSavedSizes(main);
            Call(main, "NpSeedLayoutSliders");
            Find<Slider>(main, "NpLayoutCoverGlowSlider").Value = 1.5;
            Call(main, "NpPreviewLayoutSliders");
            Assert.Equal(0, Get<int>(main, "_npCoverSize"));
            Assert.Equal(0, Get<int>(main, "_npTitleSize"));
            Assert.Equal(0, Get<int>(main, "_npSubTextSize"));
            Assert.Equal(0, Get<int>(main, "_npLyricsSize"));
            Assert.Equal(0, Get<int>(main, "_npVizSize"));

            Find<Slider>(main, "NpLayoutTitleSlider").Value = 40;
            Call(main, "NpPreviewLayoutSliders");
            Assert.Equal(40, Get<int>(main, "_npTitleSize"));
            Assert.Equal(0, Get<int>(main, "_npCoverSize"));

            // Reset hands the size back to automatic, and a later unrelated move must not re-freeze it.
            Call(main, "NpResetLayoutControl", "TitleSize");
            Assert.Equal(0, Get<int>(main, "_npTitleSize"));
            Find<Slider>(main, "NpLayoutCoverGlowSlider").Value = 1.2;
            Call(main, "NpPreviewLayoutSliders");
            Assert.Equal(0, Get<int>(main, "_npTitleSize"));
        }
        finally { main.Close(); }
    });

    [Fact]
    public void LayoutWithoutASavedVisualizerHeightUsesTheDefaultNotThePreviousLayouts() => WindowTestHost.Run(async () =>
    {
        var main = await OpenNowPlaying(1360, 700);
        try
        {
            Set(main, "_npVizSize", 180);
            Call(main, "NpApplyLayoutSizes");
            Assert.Equal(180d, Get<double>(main, "_npVizBarHeight"));
            Set(main, "_npVizSize", 0);
            Call(main, "NpApplyLayoutSizes");
            Assert.Equal(100d, Get<double>(main, "_npVizBarHeight"));
        }
        finally { main.Close(); }
    });

    [Fact]
    public void MainPlaybarCatchesUpOnASeekMadeWhileNowPlayingCoveredIt() => WindowTestHost.Run(async () =>
    {
        var style = ThemeManager.MainPlaybarAnimationStyle;
        ThemeManager.MainPlaybarAnimationStyle = PlaybarAnimationStyle.Regular;
        var main = await OpenNowPlaying(1360, 700);
        try
        {
            var seek = Find<Slider>(main, "SeekSlider");
            seek.Maximum = 100;
            seek.Value = 50;   // the main slider moves, but its bar isn't drawn while Now Playing is up
            Call(main, "ToggleNowPlaying", false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var canvas = Find<Canvas>(main, "PlaybarAnimCanvas");
            var bar = Assert.Single(canvas.Children.OfType<System.Windows.Shapes.Rectangle>());
            Assert.Equal(canvas.ActualWidth * 0.5, bar.Width, 1);
        }
        finally { main.Close(); ThemeManager.MainPlaybarAnimationStyle = style; }
    });

    private static byte[] AlphaOf(System.Windows.Media.Imaging.BitmapSource source)
    {
        int width = source.PixelWidth, height = source.PixelHeight;
        var pixels = new byte[width * height * 4];
        source.CopyPixels(pixels, width * 4, 0);
        var alpha = new byte[width * height];
        for (int i = 0; i < alpha.Length; i++) alpha[i] = pixels[i * 4 + 3];
        return alpha;
    }

    [Fact]
    public void GlowMaskMatchesAFullResolutionBlurOfTheSameShape() => WindowTestHost.Run(async () =>
    {
        var main = await OpenNowPlaying(1360, 700);
        try
        {
            const int cover = 300, inset = 24, blur = 30, corner = 20;   // the outer glow
            Call(main, "NpRebuildGlowMasks", new Size(cover, cover));
            var mask = Assert.IsType<ImageBrush>(Find<Border>(main, "NpCoverGlow1").OpacityMask);

            int full = cover + 2 * (inset + blur);
            System.Windows.Media.Imaging.RenderTargetBitmap Bitmap(Visual visual)
            {
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(full, full, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                return bitmap;
            }

            // What the screen shows: the small mask scaled up to the element's size.
            var scaled = new DrawingVisual();
            using (var context = scaled.RenderOpen())
                context.DrawRectangle(mask, null, new Rect(0, 0, full, full));

            // What a live blur of the same box would give.
            var host = new Grid { Width = full, Height = full };
            host.Children.Add(new Border
            {
                Width = cover + 2 * inset,
                Height = cover + 2 * inset,
                CornerRadius = new CornerRadius(corner),
                Background = Brushes.Black,
                Effect = new BlurEffect { Radius = blur }
            });
            host.Measure(new Size(full, full));
            host.Arrange(new Rect(0, 0, full, full));

            byte[] actual = AlphaOf(Bitmap(scaled)), expected = AlphaOf(Bitmap(host));
            int worst = 0;
            for (int i = 0; i < actual.Length; i++) worst = Math.Max(worst, Math.Abs(actual[i] - expected[i]));
            // On screen this is scaled again by the glow's colour and its opacity of at most 0.62.
            Assert.InRange(worst, 0, 8);
        }
        finally { main.Close(); }
    });

    [Fact]
    public void GlowMaskLeavesRoomForItsSoftEdgeAndTracksTheCover() => WindowTestHost.Run(async () =>
    {
        var main = await OpenNowPlaying(1360, 700);
        try
        {
            var glow1 = Find<Border>(main, "NpCoverGlow1");
            var glow2 = Find<Border>(main, "NpCoverGlow2");
            Call(main, "NpRebuildGlowMasks", new Size(300, 300));

            // Masks are half the element's size. If they cover a different area than the element's
            // margin allows, the soft edge is cut off or lands in the wrong place.
            var mask = Assert.IsType<ImageBrush>(glow1.OpacityMask);
            var source = (System.Windows.Media.Imaging.BitmapSource)mask.ImageSource;
            Assert.Equal((300 + 2 * -glow1.Margin.Left) / 2, source.PixelWidth);
            source = (System.Windows.Media.Imaging.BitmapSource)Assert.IsType<ImageBrush>(glow2.OpacityMask).ImageSource;
            Assert.Equal((300 + 2 * -glow2.Margin.Left) / 2, source.PixelWidth);

            var first = glow1.OpacityMask;
            Call(main, "NpRebuildGlowMasks", new Size(300, 300));
            Assert.Same(first, glow1.OpacityMask);
            Call(main, "NpRebuildGlowMasks", new Size(420, 420));
            Assert.NotSame(first, glow1.OpacityMask);
        }
        finally { main.Close(); }
    });
}
