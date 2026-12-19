using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private void ViewAiEvidence_Click(object sender, RoutedEventArgs e)
    {
        if (FileGrid.SelectedItem is not AudioFileInfo file) return;

        string json = JsonSerializer.Serialize(file.AiEvidenceReport,
            new JsonSerializerOptions { WriteIndented = true });
        new AiEvidenceWindow(this, file.FileName, file.AiAssessmentDisplay,
            BuildCoverageTimeline(file),
            file.AiEvidenceDetail + Environment.NewLine + Environment.NewLine + json,
            json).ShowDialog();
    }

    // Watermark coverage track. The point is the three-way distinction: a detector that found
    // nothing in the 20% of a file it sampled has said nothing about the other 80%, and a flat
    // "not detected" hides that.
    private static readonly Brush WatermarkedBrush = FrozenBrush(255, 87, 34);   // matches AiToColorConverter
    private static readonly Brush ScannedCleanBrush = FrozenBrush(100, 116, 139);
    private static readonly Brush UnscannedBrush = FrozenBrush(64, 64, 70);

    private static Brush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static UIElement? BuildCoverageTimeline(AudioFileInfo file)
    {
        double duration = file.DurationSeconds;
        var tracked = file.AiEvidenceReport.Evidence
            .Where(e => e.ScannedRegions.Count > 0 || e.Regions.Count > 0)
            .ToList();
        if (duration <= 0 || tracked.Count == 0) return null;

        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        foreach (AiEvidenceRecord evidence in tracked)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
            row.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(evidence.Provider)
                    ? evidence.DetectorId : evidence.Provider,
                Width = 110,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            row.Children.Add(BuildTrack(evidence, duration));
            panel.Children.Add(row);
        }

        var legend = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(110, 2, 0, 0)
        };
        AddLegend(legend, WatermarkedBrush, "watermark found");
        AddLegend(legend, ScannedCleanBrush, "checked, nothing found");
        AddLegend(legend, UnscannedBrush, "not checked");
        legend.Children.Add(new TextBlock
        {
            Text = $"0:00 – {TimeSpan.FromSeconds(duration):m\\:ss}",
            FontSize = 10,
            Opacity = 0.7,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        });
        panel.Children.Add(legend);
        return panel;
    }

    private static void AddLegend(Panel target, Brush brush, string label)
    {
        target.Children.Add(new Rectangle
        {
            Width = 10, Height = 10, Fill = brush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        });
        target.Children.Add(new TextBlock
        {
            Text = label, FontSize = 10, Opacity = 0.7,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        });
    }

    /// <summary>
    /// Proportional-column grid rather than a canvas: star widths rescale with the window, so
    /// there is no redraw-on-resize code to keep correct.
    /// </summary>
    private static UIElement BuildTrack(AiEvidenceRecord evidence, double duration)
    {
        var grid = new Grid { Height = 16 };
        foreach (AiCoverageSegment segment in AiCoverageTimeline.Build(evidence, duration))
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(segment.EndSeconds - segment.StartSeconds, GridUnitType.Star)
            });
            var cell = new Rectangle
            {
                Fill = segment.Kind switch
                {
                    AiCoverageKind.Watermarked => WatermarkedBrush,
                    AiCoverageKind.CheckedClean => ScannedCleanBrush,
                    _ => UnscannedBrush
                },
                ToolTip = DescribeSegment(evidence, segment)
            };
            Grid.SetColumn(cell, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(cell);
        }

        return new Border
        {
            Child = grid,
            CornerRadius = new CornerRadius(3),
            ClipToBounds = true
        };
    }

    private static string DescribeSegment(AiEvidenceRecord evidence, AiCoverageSegment segment)
    {
        string range = $"{segment.StartSeconds:F1}s – {segment.EndSeconds:F1}s";
        switch (segment.Kind)
        {
            case AiCoverageKind.Watermarked:
                double? confidence = evidence.Regions
                    .FirstOrDefault(region => region.StartSeconds <= segment.StartSeconds + 1e-6
                                              && region.EndSeconds >= segment.EndSeconds - 1e-6)
                    ?.Confidence;
                return range + (confidence is double value ? $" · {value:P0}" : "");
            case AiCoverageKind.CheckedClean:
                return range + " · checked, no signal";
            default:
                return range + " · not checked";
        }
    }

    private void ViewAiCapabilities_Click(object sender, RoutedEventArgs e) =>
        new AiCapabilityWindow(this).ShowDialog();

    private async void VerifyWithOpenAi_Click(object sender, RoutedEventArgs e)
    {
        if (FileGrid.SelectedItem is not AudioFileInfo file) return;
        if (ThemeManager.OfflineModeEnabled)
        {
            MessageBox.Show(this,
                "OpenAI verification is disabled while Offline Mode is enabled.",
                "OpenAI verification", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string key = CredentialStore.Load()
            .GetValueOrDefault(OpenAiProvenanceVerifier.CredentialKey, "");
        if (string.IsNullOrWhiteSpace(key))
        {
            MessageBox.Show(this,
                "Add an OpenAI API key in Settings > Analysis > AI Detection before using this verifier.",
                "OpenAI verification", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var segments = ProviderAudioSegmentPlanner.Create(file.DurationSeconds);
        double seconds = segments.Sum(segment => segment.DurationSeconds);
        var answer = MessageBox.Show(this,
            $"Verify this file using OpenAI's supported SynthID detector?\n\n"
            + $"Audio uploaded: {segments.Count} segment(s), up to {seconds:F0} seconds total.\n"
            + "The audio leaves this computer. OpenAI states that provenance checks are not eligible for Zero Data Retention.",
            "Verify with OpenAI", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        Cursor previousCursor = Cursor;
        Cursor = Cursors.Wait;
        try
        {
            var consent = new RemoteVerificationConsent(
                Guid.NewGuid().ToString("N"), "openai", DateTime.UtcNow, true);
            AiEvidenceRecord result = await RemoteAiVerificationService.VerifyAsync(
                new OpenAiProvenanceVerifier(apiKey: () => key),
                file.FilePath, file.DurationSeconds, consent);
            file.AiEvidenceReport.Evidence.RemoveAll(e =>
                e.DetectorId == "openai-provenance-api");
            file.AiEvidenceReport.Add(result);
            file.NotifyAiEvidenceChanged();
            // The new verdict changes the AI tally and maybe this row's sort position; a bare
            // property notification updates neither.
            if (_filteredView is System.ComponentModel.IEditableCollectionView editable)
            {
                editable.EditItem(file);
                editable.CommitEdit();
            }
            UpdateStatusSummary();
            MessageBox.Show(this, file.AiAssessmentDisplay + Environment.NewLine + result.Details.FirstOrDefault(),
                "OpenAI verification", MessageBoxButton.OK,
                result.Outcome == AiEvidenceOutcome.Detected
                    ? MessageBoxImage.Information : MessageBoxImage.None);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
                                   or InvalidOperationException or OperationCanceledException)
        {
            MessageBox.Show(this, "OpenAI verification could not be completed.",
                "OpenAI verification", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            Cursor = previousCursor;
        }
    }
}
