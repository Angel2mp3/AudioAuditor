using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private bool _scanningAudioDefects;
    private (AudioFileInfo Row, double Seconds, int Generation)? _defectPlaybackRequest;

    private async void ScanAudioDefects_Click(object sender, RoutedEventArgs args)
    {
        if (_scanningAudioDefects) return;
        var rows = FileGrid.SelectedItems.OfType<AudioFileInfo>().Where(CanUseReportAudio).ToArray();
        if (rows.Length == 0) return;
        _scanningAudioDefects = true;
        foreach (var column in FileGrid.Columns.Where(c => Equals(c.Header, "Audio Defects"))) column.Visibility = Visibility.Visible;
        using var cancel = new CancellationTokenSource();
        var progress = new IntegrityProgressWindow { Owner = this, Title = "Scanning for suspected audio defects" };
        progress.CancelRequested += (_, _) => cancel.Cancel();
        progress.Show();
        try
        {
            foreach (var (row, index) in rows.Select((row, index) => (row, index)))
            {
                progress.SetProgress(index + 1, rows.Length, row.FileName);
                await ScanAudioDefectRow(row, ThemeManager.AudioDefectSensitivity, cancel.Token);
            }
        }
        catch (OperationCanceledException) { StatusText.Text = "Audio defect scanning canceled. Unfinished files were not marked as checked."; }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Audio defect scanning", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { progress.Close(); _scanningAudioDefects = false; RefreshFileMenuAvailability(); }
        if (rows.Length == 1 && !cancel.IsCancellationRequested) ShowAudioDefectReview(rows[0]);
    }

    private async Task ScanAudioDefectRow(AudioFileInfo row, AudioDefectSensitivity sensitivity, CancellationToken token)
    {
        if (!CanUseReportAudio(row)) throw new IOException("The source audio is unavailable or access is not authorized.");
        var input = row.CreateReportCopy();
        var result = await Task.Run(() => AudioDefectScanner.Scan(input, sensitivity, token), token);
        token.ThrowIfCancellationRequested();
        if (_mainWindowClosed) return;
        row.CopyAnalysisFrom(new AudioFileInfo { AudioDefects = result }, [nameof(AudioFileInfo.AudioDefects)]);
        if (string.IsNullOrEmpty(row.ImportedReportPath) && !row.IsCueVirtualTrack && AudioDefectScanner.IsCurrent(row))
            ScanCacheService.Set(row, AnalysisSettingsSnapshot.From(new ThemeManagerSettings()) with { AudioDefectSensitivity = sensitivity });
        UpdateAudioDefectMarkers();
    }

    private void ReviewAudioDefects_Click(object sender, RoutedEventArgs args)
    {
        if (FileGrid.SelectedItem is AudioFileInfo row) ShowAudioDefectReview(row);
    }

    private void ShowAudioDefectReview(AudioFileInfo row, AudioDefectFinding? selected = null)
    {
        var window = new AudioDefectReviewWindow(row,
            () => CanUseReportAudio(row) && (string.IsNullOrEmpty(row.ImportedReportPath)
                ? File.Exists(CueVirtualTracks.AudioPath(row)) : ReportImportService.CanReadAudio(row, _reportAudioAccess)),
            finding => ListenToAudioDefect(row, finding),
            (sensitivity, token) => ScanAudioDefectRow(row, sensitivity, token), selected) { Owner = this };
        window.Show();
    }

    internal static double AudioDefectListenPosition(AudioDefectFinding finding, double duration) =>
        Math.Clamp(finding.StartSeconds - 1, 0, Math.Max(0, duration));

    private void ListenToAudioDefect(AudioFileInfo row, AudioDefectFinding finding)
    {
        if (!CanUseReportAudio(row) || !AudioDefectScanner.IsCurrent(row))
        {
            StatusText.Text = "The source is unavailable or changed. Rescan it before listening to a saved finding.";
            return;
        }
        if (string.Equals(_player.CurrentFile, row.FilePath, StringComparison.OrdinalIgnoreCase) && _playbackLoadCts == null)
        {
            CommitPlayerSeek(AudioDefectListenPosition(finding, _player.TotalDuration.TotalSeconds));
            // TogglePlayback, not _player.Resume(): it also restarts the player timer, which drives
            // the time display, scrobbling, SMTC and the render loops parked while paused.
            if (_player.IsPaused) TogglePlayback();
            return;
        }
        _defectPlaybackRequest = (row, Math.Max(0, finding.StartSeconds - 1), Volatile.Read(ref _loadGeneration) + 1);
        PlayFile(row, isManualSkip: true);
    }

    private void AudioDefectPlaybackReady(AudioFileInfo row, int generation)
    {
        if (_mainWindowClosed || generation != Volatile.Read(ref _loadGeneration)
            || !string.Equals(_player.CurrentFile, row.FilePath, StringComparison.OrdinalIgnoreCase)) return;
        if (_defectPlaybackRequest is { } request)
        {
            _defectPlaybackRequest = null;
            if (request.Generation == generation && ReferenceEquals(request.Row, row) && AudioDefectScanner.IsCurrent(row))
                CommitPlayerSeek(Math.Clamp(request.Seconds, 0, Math.Max(0, _player.TotalDuration.TotalSeconds)));
        }
        UpdateAudioDefectMarkers();
    }

    private void AudioDefectMarkers_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateAudioDefectMarkers();

    private void UpdateAudioDefectMarkers()
    {
        if (AudioDefectMarkersCanvas == null) return;
        AudioDefectMarkersCanvas.Children.Clear();
        var row = FindPlayingFileCached();
        double duration = _player.TotalDuration.TotalSeconds, width = AudioDefectMarkersCanvas.ActualWidth;
        if (row?.AudioDefects == null || width <= 0 || duration <= 0 || !CanUseReportAudio(row) || !AudioDefectScanner.IsCurrent(row)) return;
        foreach (var group in AudioDefectMarkerLayout.Group(row.AudioDefects.Findings, duration, width))
        {
            var events = group.ToArray();
            var marker = new Button { Width = 9, Height = 9, Padding = new Thickness(0), BorderThickness = new Thickness(0),
                Background = Brushes.DarkOrange, Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = events.Length == 1 ? events[0].TimeDisplay + " — " + events[0].Label : $"{events.Length} suspected defects — open review",
                Content = "", Focusable = true };
            System.Windows.Automation.AutomationProperties.SetName(marker, marker.ToolTip.ToString());
            Canvas.SetLeft(marker, Math.Clamp(events[0].StartSeconds / duration * width - 4, 0, Math.Max(0, width - 9)));
            marker.Click += (_, _) =>
            {
                if (events.Length > 1) ShowAudioDefectReview(row, events[0]);
                else if (CanUseReportAudio(row) && AudioDefectScanner.IsCurrent(row)) CommitPlayerSeek(Math.Clamp(events[0].StartSeconds, 0, duration));
            };
            AudioDefectMarkersCanvas.Children.Add(marker);
        }
    }
}

internal static class AudioDefectMarkerLayout
{
    internal static IEnumerable<IGrouping<int, AudioDefectFinding>> Group(IEnumerable<AudioDefectFinding> findings, double duration, double width) =>
        duration <= 0 || width <= 0 ? [] : findings.OrderBy(f => f.StartSeconds)
            .GroupBy(f => (int)Math.Floor(Math.Clamp(f.StartSeconds / duration, 0, 1) * width / 10));
}
