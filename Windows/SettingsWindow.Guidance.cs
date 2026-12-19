using System.Windows;
using System.Windows.Controls;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class SettingsWindow
{
    public GuidanceMode? RequestedGuidance { get; private set; }

    private void BuildGuidanceControls()
    {
        StackPanel? ContentFor(string id) => SettingsTabControl.Items.OfType<TabItem>()
            .Where(tab => Equals(tab.Tag, id)).Select(tab => (tab.Content as ScrollViewer)?.Content).OfType<StackPanel>().FirstOrDefault();
        if (ContentFor("analysis") is { } analysis)
        {
            var check = new CheckBox { Content = "Deep integrity verification (reads complete files)",
                IsChecked = ThemeManager.IntegrityVerificationEnabled, Margin = new Thickness(0, 0, 0, 6), FontSize = 12,
                ToolTip = "Verify FLAC checksums and supported WAVE structure, or use strict FFmpeg decoding. Off by default. Checks and limitations appear in the Integrity column." };
            check.SetResourceReference(ForegroundProperty, "TextPrimary");
            check.SetResourceReference(FontFamilyProperty, "AppFontFamily");
            bool restoring = false;
            void Save(object sender, RoutedEventArgs args)
            {
                if (restoring) return;
                try { ThemeManager.IntegrityVerificationEnabled = check.IsChecked == true; }
                catch (Exception ex)
                {
                    restoring = true; check.IsChecked = ThemeManager.IntegrityVerificationEnabled; restoring = false;
                    MessageBox.Show(this, ex.Message, "Could not save analysis setting", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            check.Checked += Save; check.Unchecked += Save;
            ExtraChecksHost.Children.Add(check);
            BuildAnalysisGuideControls(analysis);
            BuildAudioDefectControls(analysis);
        }
        if (ContentFor("about") is { } about)
        {
            BuildUpdatePreferences(about);
            var buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 16) };
            var guide = UserGuideUi.Link(this, "getting-started", "Open guide");
            guide.Margin = new Thickness(0, 0, 8, 0);
            buttons.Children.Add(guide);
            foreach (var (label, mode) in new[] { ("Replay tutorial", GuidanceMode.FirstRun), ("What's new", GuidanceMode.Update) })
            {
                var button = new Button { Content = label, Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 0, 8, 0) };
                button.Style = TryFindResource("SmallButton") as Style;
                button.Click += (_, _) => { RequestedGuidance = mode; Close(); };
                buttons.Children.Add(button);
            }
            about.Children.Insert(1, buttons);
        }
    }
}
