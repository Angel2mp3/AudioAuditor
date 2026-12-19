using System.Windows;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class OnboardingWindow
{
    private int SetupContentStep => _step > 1 ? _step - 1 : _step;

    private void ShowUnderstandingResults()
    {
        SetText("Understand your results.", UserGuideCatalog.Get("verdicts").Summary);
        foreach (string id in new[] { "fake", "real", "unknown", "optimized", "corrupted" })
        {
            var topic = UserGuideCatalog.Get(id);
            Note(topic.Title, topic.Summary);
        }
        var example = UserGuideCatalog.Get("fake").Sections[0];
        Note(example.Heading, example.Text);
        var link = UserGuideUi.Link(this, "verdicts", "Open the results guide");
        link.Margin = new Thickness(0, 8, 0, 8); StepContent.Children.Add(link);
    }
}
