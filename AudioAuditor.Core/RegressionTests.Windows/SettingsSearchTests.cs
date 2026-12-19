using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using AudioQualityChecker;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioAuditor.Windows.RegressionTests;

public sealed class SettingsSearchTests
{
    /// <summary>Finding a setting is not enough: every result row has to show its name and its page.</summary>
    [Fact]
    public void ResultsShowTheSettingAndItsPageAndOpenIt() => WindowTestHost.Run(async () =>
    {
        var settings = new SettingsWindow();
        try
        {
            settings.Show(); settings.Activate(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var box = (TextBox)settings.FindName("SettingsSearchBox");
            var popup = (Popup)settings.FindName("SettingsSearchPopup");
            var results = (ListBox)settings.FindName("SettingsSearchResults");
            var tabs = (TabControl)settings.FindName("SettingsTabControl");
            foreach (string query in new[] { "volume", "theme", "shortcut", "cosmic" })
            {
                box.Text = query; await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(popup.IsOpen, query);
                var hits = results.Items.Cast<SettingsWindow.SettingsSearchHit>().ToList();
                Assert.NotEmpty(hits);
                foreach (var hit in hits)
                {
                    results.ScrollIntoView(hit); results.UpdateLayout();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    var row = (ListBoxItem)results.ItemContainerGenerator.ContainerFromItem(hit);
                    var texts = WindowTestHost.Descendants(row).OfType<TextBlock>().ToList();
                    Assert.Equal(new[] { hit.Label, hit.TabName }, texts.Select(text => text.Text));
                    Assert.All(texts, text => Assert.True(text.ActualWidth > 0 && text.ActualHeight > 0, $"'{text.Text}' has no size"));
                }
                var chosen = hits[0];
                box.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(settings)!, 0, Key.Enter)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                Assert.Same(chosen.Tab, tabs.SelectedItem);
                Assert.False(popup.IsOpen);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            }
            box.Text = "zzzz no such setting"; await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.False(popup.IsOpen);
        }
        finally { settings.Close(); }
    });

    /// <summary>
    /// WPF draws nothing, without any error on screen, when a control asks for text that its data does not offer.
    /// It does report the problem to the debug log, so opening the windows and reading that log finds it.
    /// </summary>
    [Fact]
    public void NoWindowAsksForTextThatDoesNotExist() => WindowTestHost.Run(async () =>
    {
        using var problems = new MissingPropertyListener();
        bool restore = ThemeManager.RestoreLastSessionEnabled;
        ThemeManager.RestoreLastSessionEnabled = false;
        var windows = new List<Window>();
        async Task<T> Open<T>(T window) where T : Window
        {
            windows.Add(window); window.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); return window;
        }
        try
        {
            var main = await Open(new MainWindow());
            ((DataGrid)main.FindName("FileGrid")).ItemsSource = new[] { new AudioFileInfo { FileName = "Generated.wav", Title = "Sample Song", Artist = "Example Band" } };
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var settings = await Open(new SettingsWindow());
            ((TextBox)settings.FindName("SettingsSearchBox")).Text = "volume";
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            ((TextBox)settings.FindName("SettingsSearchBox")).Text = "";
            foreach (TabItem tab in ((TabControl)settings.FindName("SettingsTabControl")).Items)
            {
                tab.IsSelected = true; await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                foreach (var expander in WindowTestHost.Descendants(settings).OfType<Expander>().ToList()) expander.IsExpanded = true;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }

            await Open(new UserGuideWindow(main, "ai-cosmic"));
            foreach (var mode in new[] { GuidanceMode.FirstRun, GuidanceMode.Update })
            {
                var setup = await Open(new OnboardingWindow(mode));
                var next = (Button)setup.FindName("NextButton");
                for (int page = 0; page < 5 && Equals(next.Content, "Next"); page++)
                {
                    next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                }
            }
            Assert.Empty(problems.Messages);
        }
        finally
        {
            foreach (var window in Enumerable.Reverse(windows)) window.Close();
            ThemeManager.RestoreLastSessionEnabled = restore;
        }
    }, TimeSpan.FromSeconds(120));

    private sealed class MissingPropertyListener : TraceListener
    {
        private readonly TraceSource _source;
        private readonly SourceLevels _previous;
        internal List<string> Messages { get; } = [];

        internal MissingPropertyListener()
        {
            PresentationTraceSources.Refresh();
            _source = PresentationTraceSources.DataBindingSource;
            _previous = _source.Switch.Level;
            _source.Switch.Level = SourceLevels.Error;
            _source.Listeners.Add(this);
        }

        // 40 is "property not found". The other codes are start-up noise, such as a button without a tooltip.
        public override void TraceEvent(TraceEventCache? cache, string source, TraceEventType type, int id, string? message)
        {
            if (id == 40) Messages.Add(message ?? "");
        }

        public override void TraceEvent(TraceEventCache? cache, string source, TraceEventType type, int id, string? format, params object?[]? args) =>
            TraceEvent(cache, source, type, id, args is { Length: > 0 } ? string.Format(format ?? "", args) : format);

        public override void Write(string? message) { }
        public override void WriteLine(string? message) { }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _source.Listeners.Remove(this); _source.Switch.Level = _previous; }
            base.Dispose(disposing);
        }
    }
}
