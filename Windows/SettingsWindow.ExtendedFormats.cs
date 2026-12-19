using System.Windows;
using System.Windows.Controls;

namespace AudioQualityChecker;

public partial class SettingsWindow
{
    private void AddExtendedFormatsCategory()
    {
        var panel = new StackPanel { Margin = new Thickness(12, 14, 12, 14) };
        var heading = new TextBlock { Text = "Extended audio formats", FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        heading.SetResourceReference(TextBlock.FontFamilyProperty, "AppFontFamily");
        var description = new TextBlock { Text = "Enable optional FFmpeg tools for additional formats and conversion.", FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        description.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        description.SetResourceReference(TextBlock.FontFamilyProperty, "AppFontFamily");
        panel.Children.Add(heading); panel.Children.Add(description);
        var button = UserGuideUi.Button(this, "Set up extended formats…");
        button.HorizontalAlignment = HorizontalAlignment.Left;
        button.Click += (_, _) => new ExtendedFormatsWindow { Owner = this }.ShowDialog(); panel.Children.Add(button);
        SettingsTabControl.Items.Add(new TabItem { Header = "Extended Formats", Tag = "extended-formats",
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });
    }
}
