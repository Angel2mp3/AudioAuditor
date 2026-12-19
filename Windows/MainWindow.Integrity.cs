using System.Windows;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private bool _verifyingIntegrity;
    private async void VerifyIntegrity_Click(object sender, RoutedEventArgs args)
    {
        if (_verifyingIntegrity) return;
        var rows = FileGrid.SelectedItems.OfType<AudioFileInfo>().Where(row => !row.IsCueVirtualTrack).ToArray();
        if (rows.Length == 0) return;
        _verifyingIntegrity = true;
        foreach (var column in FileGrid.Columns.Where(column => Equals(column.Header, "Integrity"))) column.Visibility = Visibility.Visible;
        using var cancellation = new CancellationTokenSource();
        var progress = new IntegrityProgressWindow { Owner = this };
        progress.CancelRequested += (_, _) => cancellation.Cancel();
        progress.Show();
        try
        {
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                progress.SetProgress(i + 1, rows.Length, row.FileName);
                var result = await Task.Run(() => AudioIntegrityService.Verify(row.FilePath, cancellation.Token), cancellation.Token);
                row.CopyAnalysisFrom(new AudioFileInfo { Integrity = result }, new[] { nameof(AudioFileInfo.Integrity) });
                if (result.Status == AudioIntegrityStatus.Failed)
                    row.CopyAnalysisFrom(new AudioFileInfo
                    {
                        Status = AudioStatus.Corrupt, ErrorMessage = result.Details,
                        QualityEvidence = new QualityEvidence
                        {
                            RuleId = "integrity.failed", Summary = result.Details,
                            Limitations = new[] { "A failed integrity check prevents a complete source-quality assessment." },
                            NextSteps = new[] { "Inspect the integrity details and compare with a trusted backup." }
                        }
                    }, new[] { nameof(AudioFileInfo.Status), nameof(AudioFileInfo.ErrorMessage), nameof(AudioFileInfo.QualityEvidence) });
            }
            MessageBox.Show(this, $"Checked {rows.Length} files. Outcomes, checks performed, and limitations are available in the Integrity column.",
                "Integrity verification", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Integrity verification", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { progress.Close(); _verifyingIntegrity = false; }
    }
}
