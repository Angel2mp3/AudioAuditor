using System.Windows;
using System.Windows.Controls;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class SettingsWindow
{
    private void BuildAnalysisGuideControls(StackPanel analysis)
    {
        var introduction = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        introduction.Children.Add(GuideDescription(UserGuideCatalog.Get("verdicts").Summary));
        introduction.Children.Add(UserGuideUi.Link(this, "verdicts", "Understand checks and verdicts"));
        analysis.Children.Insert(1, introduction);

        int columnsIndex = analysis.Children.IndexOf(ColumnsSection);
        var settingsLink = UserGuideUi.Link(this, "scan-settings", "How checks and columns work");
        settingsLink.Margin = new Thickness(0, 0, 0, 8);
        analysis.Children.Insert(columnsIndex + 1, settingsLink);
    }

    private static TextBlock GuideDescription(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13,
            LineHeight = 20, Margin = new Thickness(0, 0, 0, 8) };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        return block;
    }
}
