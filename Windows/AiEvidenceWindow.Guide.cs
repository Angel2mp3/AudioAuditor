using System.Windows;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class AiEvidenceWindow
{
    internal AiEvidenceWindow WithQualityGuide(AudioFileInfo file)
    {
        CoverageHost.Content = UserGuideUi.Link(this, UserGuideCatalog.TopicForStatus(file.Status), "Understand this verdict");
        CoverageHost.Margin = new Thickness(16, 0, 16, 12);
        DetailsBox.FontSize = 13;
        DetailsBox.Text = FormatQualityGuideDetails(file);
        return this;
    }

    internal static string FormatQualityGuideDetails(AudioFileInfo file)
    {
        var evidence = file.QualityEvidence;
        string measurementText = evidence is { Measurements.Count: > 0 }
            ? (evidence with { Summary = "", Limitations = Array.Empty<string>(), NextSteps = Array.Empty<string>() }).Detail
            : "No measurements were recorded for this result.";
        string limitations = evidence is { Limitations.Length: > 0 } ? string.Join("\n", evidence.Limitations.Select(value => "• " + value))
            : "No limitations were saved with this result. Missing or incomplete checks do not count as a pass.";
        string next = evidence is { NextSteps.Length: > 0 } ? string.Join("\n", evidence.NextSteps.Select(value => "• " + value))
            : "Listen to the track and compare a copy you trust before you change any files. If you can still reach the audio, re-analyze it to save the current details.";
        return "Why this verdict\n" + UserGuideCatalog.Get(UserGuideCatalog.TopicForStatus(file.Status)).Summary
            + "\n\n" + (evidence == null ? file.QualityDetail : file.QualitySummary)
            + "\n\nMeasurements\n" + measurementText
            + "\n\nLimitations\n" + limitations
            + "\n\nWhat to do next\n" + next;
    }
}
