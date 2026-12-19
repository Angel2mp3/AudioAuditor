using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AudioQualityChecker;
using AudioQualityChecker.Services;

namespace AudioAuditor.Windows.RegressionTests;

/// <summary>The Player controls menu scrolls as one page, shows everything and never stacks windows.</summary>
public sealed class NpMenuTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly string[] Pages = ["NpPagePlayback", "NpPageLyrics", "NpPageLook", "NpPageLayout"];
    private static readonly string[] SmallPopups = ["NpCrossfadeBtn", "NpVizStyleBtn", "NpBgFxBtn", "NpEqBtn", "NpColorMatchBtn", "NpSearchBtn"];

    private static T Find<T>(MainWindow main, string name) where T : class => (T)main.FindName(name);
    private static void Call(MainWindow main, string method, params object?[] arguments) =>
        typeof(MainWindow).GetMethod(method, Private)!.Invoke(main, arguments);
    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    private static Popup[] OpenPopups(MainWindow main) => Find<Panel>(main, "NpOptionsBar").Children.OfType<Popup>().Where(popup => popup.IsOpen).ToArray();
    private static bool MenuOpen(MainWindow main) => Find<FrameworkElement>(main, "NpControlsPanel").IsVisible;

    private static void Run(Func<MainWindow, Task> test, bool openMenu = true, double height = 700) => WindowTestHost.Run(async () =>
    {
        var before = NowPlayingSettings.SaveEntries().ToList();
        ThemeManager.NpToolbarPreset = "Classic";
        var main = new MainWindow { Width = 1190, Height = height };
        try
        {
            main.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Call(main, "ToggleNowPlaying", true);
            if (openMenu) Click(Find<Button>(main, "NpControlsButton"));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await test(main);
        }
        finally
        {
            main.Close();
            var seen = new NowPlayingSettings.LayoutSeen();
            foreach (var (key, value) in before) NowPlayingSettings.TryLoad(key, value ?? "", ref seen);
            ThemeManager.SavePlayOptions();
        }
    }, TimeSpan.FromMinutes(3));

    private static async Task<StackPanel> SelectTab(MainWindow main, int index, bool openFolds)
    {
        Click(Find<Panel>(main, "NpMenuTabs").Children.OfType<RadioButton>().ElementAt(index) is var tab ? Check(tab) : null!);
        var page = Find<StackPanel>(main, Pages[index]);
        foreach (var fold in page.Children.OfType<Expander>()) fold.IsExpanded = openFolds;
        main.UpdateLayout(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(Pages[index], Assert.Single(Pages, name => Find<FrameworkElement>(main, name).IsVisible));
        return page;

        static RadioButton Check(RadioButton tab) { tab.IsChecked = true; return tab; }
    }

    private static IEnumerable<FrameworkElement> Controls(DependencyObject root) => WindowTestHost.Descendants(root).OfType<FrameworkElement>()
        .Where(element => element.IsVisible && element is ButtonBase or Slider or ComboBox or TextBlock && element.TemplatedParent == null);

    private static string State(MainWindow main) => string.Join("\n", NowPlayingSettings.SaveEntries().Select(pair => pair.Key + "=" + pair.Value)
        .Concat(WindowTestHost.Descendants(Find<FrameworkElement>(main, "NpControlsPanel")).Select(element => element switch
        {
            RangeBase range and not ScrollBar => range.Name + range.Value,
            Selector selector => selector.Name + selector.SelectedIndex,
            ToggleButton toggle and not RadioButton => toggle.Name + toggle.IsChecked,
            _ => ""
        }).Where(text => text.Length > 0)));

    [Fact]
    public void WheelOverEverySettingScrollsThePageAndChangesNothing() => Run(async main =>
    {
        var scroller = Find<ScrollViewer>(main, "NpControlsScroller");
        for (int tab = 0; tab < Pages.Length; tab++)
        {
            var page = await SelectTab(main, tab, openFolds: true);
            Assert.True(scroller.ScrollableHeight > 0, $"{Pages[tab]} should be long enough to scroll");
            foreach (var control in Controls(page).ToArray())
            {
                scroller.ScrollToTop(); main.UpdateLayout();
                if (control.Focusable) control.Focus();
                scroller.ScrollToTop(); main.UpdateLayout();
                string before = State(main);
                // What a real wheel notch does: the tunnelling event, then the bubbling one if nobody took it.
                var preview = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = Mouse.PreviewMouseWheelEvent };
                control.RaiseEvent(preview);
                if (!preview.Handled) control.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = Mouse.MouseWheelEvent });
                main.UpdateLayout();
                string name = $"{Pages[tab]}: {control.GetType().Name} {control.Name} {(control as TextBlock)?.Text}";
                Assert.True(scroller.VerticalOffset > 0, name + " stopped the scrolling");
                Assert.True(before == State(main), name + " changed a setting");
            }
        }
    }, height: 550);

    [Fact]
    public void OnlyThePageScrolls() => Run(async main =>
    {
        var page = Find<ScrollViewer>(main, "NpControlsScroller");
        for (int tab = 0; tab < Pages.Length; tab++)
        {
            await SelectTab(main, tab, openFolds: true);
            Assert.DoesNotContain(WindowTestHost.Descendants(page).OfType<ScrollViewer>(),
                inner => inner.TemplatedParent is not (ComboBox or TextBoxBase) && inner.IsVisible);
        }
    });

    [Theory]
    [InlineData(1190, 550, "Segoe UI", false)]
    [InlineData(1190, 700, "Segoe UI", false)]
    [InlineData(1190, 550, "Verdana", false)] // noticeably wider letters
    [InlineData(1600, 900, "Segoe UI", true)]
    public void NothingInTheMenuIsCutOff(double width, double height, string font, bool maximized) => Run(async main =>
    {
        var previous = Application.Current.Resources["AppFontFamily"];
        try
        {
            Application.Current.Resources["AppFontFamily"] = new FontFamily(font);
            main.FontFamily = new FontFamily(font);
            main.Width = width; main.Height = height;
            if (maximized) main.WindowState = WindowState.Maximized;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var panel = Find<FrameworkElement>(main, "NpControlsPanel");
            var rows = Find<FrameworkElement>(main, "NpControlRows");
            var bar = Find<FrameworkElement>(main, "NpBottomBar");
            Assert.True(panel.TranslatePoint(new Point(), main).Y >= 0, "the menu starts above the window");
            Assert.True(panel.TranslatePoint(new Point(0, panel.ActualHeight), main).Y <= bar.TranslatePoint(new Point(), main).Y + 1, "the menu covers the player bar");
            Assert.True(panel.ActualHeight > 300, "the menu is too small to use");
            for (int tab = 0; tab < Pages.Length; tab++)
            {
                var page = await SelectTab(main, tab, openFolds: true);
                foreach (var control in Controls(page))
                {
                    string name = $"{Pages[tab]}: {control.GetType().Name} {control.Name} {(control as TextBlock)?.Text}";
                    var area = control.TransformToAncestor(rows).TransformBounds(new Rect(control.RenderSize));
                    Assert.True(area.Left >= -0.5 && area.Right <= rows.ActualWidth + 0.5, $"{name} runs outside the menu ({area.Left:0}-{area.Right:0} of {rows.ActualWidth:0})");
                    Assert.True(LayoutInformation.GetLayoutClip(control) == null, name + " is cut off");
                    for (DependencyObject? parent = VisualTreeHelper.GetParent(control); parent != null && parent != rows; parent = VisualTreeHelper.GetParent(parent))
                        if (parent is FrameworkElement box && LayoutInformation.GetLayoutClip(box) is { } clip)
                            Assert.True(clip.Bounds.Contains(Rect.Inflate(control.TransformToAncestor(box).TransformBounds(new Rect(control.RenderSize)), -0.6, -0.6)), name + " is cut off by its container");
                }
            }
        }
        finally { Application.Current.Resources["AppFontFamily"] = previous; main.WindowState = WindowState.Normal; }
    });

    [Fact]
    public void OnlyOneSmallPopupIsEverOpen() => Run(async main =>
    {
        foreach (string name in SmallPopups.Concat(SmallPopups.Reverse().Skip(1)))
        {
            Click(Find<Button>(main, name));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var open = OpenPopups(main);
            Assert.True(open.Length == 1, $"{name} left {open.Length} popups open");
            var popup = open[0];
            Assert.Equal(name.Replace("Btn", "Popup"), popup.Name);
            Assert.True(((FrameworkElement)popup.Child).ActualHeight > 20, popup.Name + " is empty");
            Assert.False(MenuOpen(main));
        }
        // The button that opened a popup closes it again.
        Click(Find<Button>(main, SmallPopups[0]));
        Assert.Empty(OpenPopups(main));
    }, openMenu: false);

    [Fact]
    public void OnOffButtonsOpenNothing() => Run(main =>
    {
        foreach (string name in new[] { "NpAutoPlayBtn", "NpVisualizerBtn", "NpLyricsOffBtn", "NpFocusedLyricsBtn", "NpKaraokeBtn", "NpProviderBtn", "NpShuffleBtn", "NpLoopBtn" })
        {
            Click(Find<Button>(main, name));
            Assert.Empty(OpenPopups(main));
            Assert.False(MenuOpen(main), name + " opened the menu");
            if (name is "NpShuffleBtn" or "NpAutoPlayBtn") Click(Find<Button>(main, name));
        }
        Click(Find<Button>(main, "NpLoopBtn")); Click(Find<Button>(main, "NpLoopBtn"));
        return Task.CompletedTask;
    }, openMenu: false);

    [Theory]
    [InlineData("NpCrossfadeBtn", 0, "NpCrossfadeDurationSlider")]
    [InlineData("NpEqBtn", 0, "EqPanel")]
    [InlineData("NpTranslateSettingsBtn", 1, "NpTranslateToCombo")]
    [InlineData("NpSaveLyricsBtn", 1, "NpMenuSaveAll")]
    [InlineData("NpSearchBtn", 1, "NpSearchServicesList")]
    [InlineData("NpBgFxBtn", 2, "NpBgFxModeCombo")]
    [InlineData("NpColorMatchBtn", 2, "NpColorMatchToggleBtn")]
    [InlineData("NpLayoutBtn", 3, "NpToolbarPresetCombo")]
    public void WithTheMenuOpenAButtonShowsItsSettingThere(string button, int tab, string setting) => Run(async main =>
    {
        Click(Find<Button>(main, button));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Empty(OpenPopups(main));
        Assert.True(Find<FrameworkElement>(main, Pages[tab]).IsVisible);
        var scroller = Find<ScrollViewer>(main, "NpControlsScroller");
        var target = Find<FrameworkElement>(main, setting);
        Assert.Contains(target, WindowTestHost.Descendants(scroller));
        Assert.InRange(target.TranslatePoint(new Point(), scroller).Y, -1, scroller.ActualHeight);
    });

    [Fact]
    public void ClosingTheMenuGivesThePopupsAndTheEqualizerBack() => Run(async main =>
    {
        var equalizer = Find<FrameworkElement>(main, "EqPanel");
        for (int i = 0; i < 2; i++)
        {
            Find<Slider>(main, "NpCrossfadeDurationSlider").Value = 7 + i;
            Assert.Equal(7 + i, ThemeManager.CrossfadeDuration);
            Click(Find<Button>(main, "NpControlsButton"));
            Assert.False(MenuOpen(main));
            Click(Find<Button>(main, "NpEqBtn")); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Same(equalizer, Find<Popup>(main, "NpEqPopup").Child);
            Assert.True(equalizer.ActualWidth >= 440);
            Click(Find<Button>(main, "NpCrossfadeBtn")); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(Find<Slider>(main, "NpCrossfadeDurationSlider").IsVisible);
            Click(Find<Button>(main, "NpEqBtn"));
            Click(Find<Button>(main, "NpControlsButton")); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await Task.Delay(400); // past the popup's closing fade, which reports back late
            Assert.True(equalizer.IsVisible, "the equalizer left the menu");
        }
        Call(main, "ToggleNowPlaying", false);
        Assert.IsAssignableFrom<Panel>(equalizer.Parent);
        Assert.NotSame(Find<Border>(main, "NpEqHost"), equalizer.Parent);
    });

    [Fact]
    public void RaisingAnEqualizerSliderBoostsThatBand() => Run(async main =>
    {
        float[] before = [.. ThemeManager.EqualizerGains];
        try
        {
            new float[] { 6, -6, 0, 0, 0, 0, 0, 0, 0, 0 }.CopyTo(ThemeManager.EqualizerGains, 0);
            Click(Find<Button>(main, "NpControlsButton")); // closes the menu; the popup builds its own sliders
            Click(Find<Button>(main, "NpEqBtn")); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var panel = Find<Panel>(main, "EqSlidersPanel");
            double Height(int band) => WindowTestHost.Descendants(panel.Children[band]).OfType<Thumb>().Single().TranslatePoint(new Point(), panel).Y;
            string Label(int band) => ((Panel)panel.Children[band]).Children.OfType<TextBlock>().First().Text;

            Assert.True(Height(0) < Height(2), "+6 dB must sit above 0 dB");
            Assert.True(Height(1) > Height(2), "-6 dB must sit below 0 dB");
            Assert.Equal(["+6", "-6", "0"], Enumerable.Range(0, 3).Select(Label));
            Assert.Null(Find<ComboBox>(main, "EqProfileCombo").SelectedItem); // no preset has these values
        }
        finally { before.CopyTo(ThemeManager.EqualizerGains, 0); }
    });

    [Fact]
    public void SelectingATabWithoutClickingShowsItsPage() => Run(async main =>
    {
        var tabs = Find<Panel>(main, "NpMenuTabs").Children.OfType<RadioButton>().ToArray();
        for (int i = tabs.Length - 1; i >= 0; i--)
        {
            // Screen readers select a tab this way.
            var item = (System.Windows.Automation.Provider.ISelectionItemProvider)new System.Windows.Automation.Peers.RadioButtonAutomationPeer(tabs[i]);
            item.Select(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(Pages[i], Assert.Single(Pages, name => Find<FrameworkElement>(main, name).IsVisible));
        }
    });

    [Theory]
    [InlineData("snow", "bgfx")]
    [InlineData("blur", "focusedlyrics", "blur", "backdrop")]
    [InlineData("shuffle", "t_shuffle")]
    [InlineData("cover ↔", "positions")]
    [InlineData("language", "translateset")]
    public void SearchFindsSettingsOnEveryTab(string query, params string[] expected) => Run(async main =>
    {
        var folds = Pages.SelectMany(page => Find<Panel>(main, page).Children.OfType<Expander>()).ToArray();
        var search = Find<TextBox>(main, "NpControlsSearch");
        search.Text = query;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var shown = Pages.SelectMany(page => Find<Panel>(main, page).Children.OfType<FrameworkElement>().Skip(1)).Where(row => row.IsVisible).ToArray();
        Assert.All(expected, id => Assert.Contains(shown, row => Equals(row.Tag, id)));
        Assert.All(shown.OfType<Expander>(), fold => Assert.True(fold.IsExpanded));
        search.Text = "zzz nothing";
        Assert.True(Find<FrameworkElement>(main, "NpControlsEmpty").IsVisible || Find<FrameworkElement>(main, "NpControlsEmpty").Visibility == Visibility.Visible);
        search.Text = "";
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal("NpPagePlayback", Assert.Single(Pages, name => Find<FrameworkElement>(main, name).IsVisible));
        Assert.All(folds, fold => Assert.False(fold.IsExpanded));
    });
}
