using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using Microsoft.Win32;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private void ResultsContent_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Keep the usual pane minima where space permits, without clipping playback controls
        // when progress banners or wrapped toolbars consume space in the minimum-size window.
        var grid = (Grid)sender;
        double minimum = Math.Min(200, Math.Max(0, (e.NewSize.Height - 5) / 2));
        grid.RowDefinitions[0].MinHeight = minimum;
        grid.RowDefinitions[2].MinHeight = minimum;
    }

    private void Player_PlaybackFailed(object? sender, NAudio.Wave.StoppedEventArgs e)
    {
        if (e.Exception != null && ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(e.Exception);
        Dispatcher.InvokeAsync(() =>
        {
            if (!_mainWindowClosed && !_player.IsPlaying && !_player.IsPaused)
                StatusText.Text = "Audio output stopped. Check the audio device and press Play to retry.";
        });
    }

    internal enum ExportScope { All, Filtered, Selected }
    private CancellationTokenSource? _reportExportCts;
    private int _issueFilter;
    private DispatcherTimer? _issueRefreshTimer;

    internal AudioFileInfo[] CaptureExportMembership(ExportScope scope)
    {
        if (scope == ExportScope.All) return _files.ToArray();
        var selected = scope == ExportScope.Selected
            ? FileGrid.SelectedItems.OfType<AudioFileInfo>().ToHashSet(ReferenceEqualityComparer.Instance) : null;
        return (_filteredView?.Cast<AudioFileInfo>() ?? Enumerable.Empty<AudioFileInfo>())
            .Where(row => selected == null || selected.Contains(row)).ToArray();
    }

    private void ExportScopes_Opened(object sender, RoutedEventArgs e)
    {
        if (e.Source != sender) return;
        void Set(MenuItem item, string label, int count)
        {
            item.Header = $"{label} ({count:N0})";
            item.IsEnabled = count > 0 && _reportExportCts == null;
        }
        Set(ExportAllMenu, "All Results", _files.Count);
        Set(ExportFilteredMenu, "Filtered Results", _filteredView?.Cast<object>().Count() ?? 0);
        Set(ExportSelectedMenu, "Selected Results", FileGrid.SelectedItems.Count);
    }

    private async void ExportFiltered_Click(object sender, RoutedEventArgs e) => await ExportResultsAsync(ExportScope.Filtered);
    private async void ExportSelected_Click(object sender, RoutedEventArgs e) => await ExportResultsAsync(ExportScope.Selected);
    private void CancelReportExport_Click(object sender, RoutedEventArgs e) => _reportExportCts?.Cancel();

    internal async Task<List<AudioFileInfo>> CaptureReportCopiesAsync(IReadOnlyList<AudioFileInfo> rows, CancellationToken ct)
    {
        var copies = new List<AudioFileInfo>(rows.Count);
        var slice = Stopwatch.StartNew();
        for (int i = 0; i < rows.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            copies.Add(rows[i].CreateReportCopy());
            if ((i + 1) % 100 != 0 && slice.Elapsed.TotalMilliseconds < 8) continue;
            await Dispatcher.Yield(DispatcherPriority.Background);
            slice.Restart();
        }
        return copies;
    }

    private async Task ExportResultsAsync(ExportScope scope)
    {
        if (_reportExportCts != null) return;
        // Membership and layout are captured before the save dialog; values are copied in slices.
        var rows = CaptureExportMembership(scope);
        if (rows.Length == 0) { StatusText.Text = "No results in this export scope."; return; }
        var columns = GetCurrentColumnLayout();
        string preferred = ThemeManager.ExportFormat;
        var dialog = new SaveFileDialog
        {
            Title = "Export Analysis Results",
            Filter = "CSV File (*.csv)|*.csv|Text Report (*.txt)|*.txt|PDF File (*.pdf)|*.pdf|Excel Workbook (*.xlsx)|*.xlsx|Word Document (*.docx)|*.docx",
            FilterIndex = preferred switch { "txt" => 2, "pdf" => 3, "xlsx" => 4, "docx" => 5, _ => 1 },
            DefaultExt = "." + (preferred is "txt" or "pdf" or "xlsx" or "docx" ? preferred : "csv"),
            FileName = $"AudioAuditor_Report_{DateTime.Now:yyyyMMdd_HHmmss}"
        };
        if (dialog.ShowDialog(this) != true) return;
        using var cts = new CancellationTokenSource();
        _reportExportCts = cts;
        ReportExportPanel.Visibility = Visibility.Visible;
        ReportExportText.Text = $"Capturing {rows.Length:N0} results...";
        try
        {
            var copies = await CaptureReportCopiesAsync(rows, cts.Token);
            ReportExportText.Text = $"Exporting {copies.Count:N0} results...";
            await Task.Run(() => ExportService.Export(copies, dialog.FileName, columns, null, cts.Token), cts.Token);
            if (!_mainWindowClosed) StatusText.Text = $"Exported {copies.Count:N0} results to {dialog.FileName}";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (!_mainWindowClosed) StatusText.Text = "Report export cancelled.";
        }
        catch (Exception ex)
        {
            if (!_mainWindowClosed) ErrorDialog.Show("Export Error", $"Could not export the report: {ex.Message}", this);
        }
        finally
        {
            _reportExportCts = null;
            ReportExportPanel.Visibility = Visibility.Collapsed;
        }
    }

    internal static string SelectedRowsText(IEnumerable<AudioFileInfo> displayedRows, IEnumerable<AudioFileInfo> selectedRows,
        Func<AudioFileInfo, string> value)
    {
        var selected = selectedRows.ToHashSet(ReferenceEqualityComparer.Instance);
        return string.Join(Environment.NewLine, displayedRows.Where(selected.Contains).Select(value));
    }

    private void CopySelectedRows(Func<AudioFileInfo, string> value)
    {
        string text = SelectedRowsText(_filteredView?.Cast<AudioFileInfo>() ?? Enumerable.Empty<AudioFileInfo>(),
            FileGrid.SelectedItems.OfType<AudioFileInfo>(), value);
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); }
        catch (ExternalException) { StatusText.Text = "The clipboard is busy. Try copying again."; }
    }

    internal static bool MatchesIssue(AudioFileInfo row, int issue) => issue switch
    {
        1 => row.HasClipping || row.HasScaledClipping,
        2 => row.IsAiPossibleOrYes,
        3 => row.AiEvidenceReport.Completeness is AiScanCompleteness.Partial or AiScanCompleteness.Failed
             || row.AiEvidenceReport.Evidence.Any(e => e.Outcome is AiEvidenceOutcome.NotRun or AiEvidenceOutcome.Unavailable),
        4 => !string.IsNullOrEmpty(row.ImportedReportPath) && row.ImportedAudioUnavailable,
        _ => true
    };

    private void IssueFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        _issueFilter = Math.Max(0, ((ComboBox)sender).SelectedIndex);
        UpdateFileFilter();
    }

    // Last filter verdict per row while an issue filter is active. A refresh rebuilds every
    // visible row, so it only runs when some row actually entered or left the filtered set;
    // refreshing on every notification rebuilt the grid several times a second during scans.
    private readonly Dictionary<AudioFileInfo, bool> _issueFilterVerdicts = new(ReferenceEqualityComparer.Instance);

    private void RecordIssueFilterVerdicts()
    {
        _issueFilterVerdicts.Clear();
        if (_issueFilter == 0) return;
        foreach (var row in _files) _issueFilterVerdicts[row] = SearchFilter(row);
    }

    private void WatchIssueChanges(object? sender, PropertyChangedEventArgs e)
    {
        if (_issueFilter == 0 || _mainWindowClosed || sender is not AudioFileInfo row) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => WatchIssueChanges(sender, e));
            return;
        }
        bool matches = SearchFilter(row);
        if (_issueFilterVerdicts.TryGetValue(row, out bool previous) && previous == matches) return;
        _issueFilterVerdicts[row] = matches;
        _issueRefreshTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background,
            (_, _) => { _issueRefreshTimer!.Stop(); if (!_mainWindowClosed) UpdateFileFilter(); }, Dispatcher);
        // Do not restart: continuously arriving provider results must not starve the refresh.
        _issueRefreshTimer.Start();
    }
}
