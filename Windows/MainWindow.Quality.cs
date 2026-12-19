using System.Text.Json;
using System.Windows;
using AudioQualityChecker.Models;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private void ViewQualityDetails_Click(object sender, RoutedEventArgs e)
    {
        if (FileGrid.SelectedItem is not AudioFileInfo file) return;
        CreateQualityDetailsWindow(file).ShowDialog();
    }

    internal Window CreateQualityDetailsWindow(AudioFileInfo file)
    {
        string json = JsonSerializer.Serialize(file.QualityEvidence, new JsonSerializerOptions { WriteIndented = true });
        return new AiEvidenceWindow(this, file.FileName, file.QualitySummary, null, file.QualityDetail, json)
        {
            Title = "Quality Details - " + file.FileName
        }.WithQualityGuide(file);
    }
}
