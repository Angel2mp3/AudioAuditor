using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    internal Action<string, string>? ReportImportNotice { get; set; }
    internal Func<string, string, bool>? ReportNetworkAudioApproval { get; set; }
    internal Func<AudioFileInfo, ReportAudioAccess, bool> ReportAudioReadCheck { get; set; } = ReportImportService.CanReadAudio;
    private readonly ReportAudioAccess _reportAudioAccess = new();
    private AudioFileInfo[] _pendingRestoreReportRows = Array.Empty<AudioFileInfo>();
    private readonly Dictionary<MenuItem, bool> _reportDisabledMenuItems = new();

    private void ShowReportImportNotice(string title, string message)
    {
        if (ReportImportNotice != null) ReportImportNotice(title, message);
        else ErrorDialog.Show(title, message, this);
    }

    private async Task ImportReportPathsAsync(string[] paths, int generation, CancellationToken token)
    {
        var problems = new List<string>();
        var unavailable = new List<string>();
        int imported = 0;
        foreach (string path in paths)
        {
            if (generation != _analysisGeneration || _mainWindowClosed || token.IsCancellationRequested) return;
            ReportImportResult result;
            try { result = await Task.Run(() => ReportImportService.Read(path, token, _reportAudioAccess), token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (generation == _analysisGeneration && !_mainWindowClosed)
                    problems.Add($"{Path.GetFileName(path)}: {ex.Message}");
                continue;
            }
            foreach (string share in result.Rows.SelectMany(_reportAudioAccess.UnapprovedShares).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!ApproveReportNetworkAudio(path, share)) continue;
                await Task.Run(() =>
                {
                    foreach (var row in result.Rows)
                    {
                        token.ThrowIfCancellationRequested();
                        row.ImportedAudioUnavailable = !ReportImportService.CanReadAudio(row, _reportAudioAccess);
                    }
                }, token);
            }
            if (!await PublishReportRowsAsync(result.Rows, generation, token)) return;
            imported += result.Rows.Count;
            await SaveReportSnapshotAsync(path, result.Rows, problems, token);
            unavailable.AddRange(result.Rows.Where(r => r.ImportedAudioUnavailable)
                .Select(r => string.IsNullOrEmpty(r.FilePath) ? r.FileName + " (no audio path in report)" : r.FilePath));
            problems.AddRange(result.Warnings.Select(w => Path.GetFileName(path) + ": " + w));
        }
        if (generation != _analysisGeneration || _mainWindowClosed || token.IsCancellationRequested) return;
        UpdateStatusSummary();
        SaveSessionState();
        if (unavailable.Count == 0 && problems.Count == 0) return;
        string message = $"Imported {imported:N0} saved result rows.";
        if (unavailable.Count > 0)
        {
            var unique = unavailable.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            message += $"\n\nSource audio is missing or unreadable for {unavailable.Count:N0} rows. Their saved results remain available. Audio playback, analysis, and file changes require the source files.\n\n"
                + string.Join("\n", unique.Take(20));
            if (unique.Length > 20) message += $"\n… and {unique.Length - 20:N0} more paths.";
        }
        if (problems.Count > 0) message += "\n\n" + string.Join("\n\n", problems.Distinct().Take(20));
        ShowReportImportNotice("Report Import", message);
    }

    internal async Task<bool> PublishReportRowsAsync(IReadOnlyList<AudioFileInfo> rows, int generation, CancellationToken token)
    {
        var slice = Stopwatch.StartNew();
        for (int i = 0; i < rows.Count; i++)
        {
            if (generation != _analysisGeneration || _mainWindowClosed || token.IsCancellationRequested) return false;
            // Source additions must stay outside DeferRefresh on the grouped collection view.
            _files.Add(rows[i]);
            if ((i + 1) % 100 != 0 && slice.ElapsedMilliseconds < 8) continue;
            await Dispatcher.Yield(DispatcherPriority.Background);
            slice.Restart();
        }
        return generation == _analysisGeneration && !_mainWindowClosed && !token.IsCancellationRequested;
    }

    private async Task RestoreReportRowsAsync(AudioFileInfo[] rows)
    {
        int generation = _analysisGeneration;
        var token = _importCts.Token;
        _scanCompletionEpoch++;
        try
        {
            await Task.Run(() =>
            {
                foreach (var row in rows)
                {
                    token.ThrowIfCancellationRequested();
                    row.ImportedAudioUnavailable = !ReportImportService.CanReadAudio(row, _reportAudioAccess);
                }
            }, token);
            if (await PublishReportRowsAsync(rows, generation, token)) { UpdateStatusSummary(); SaveSessionState(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private bool CanUseReportAudio(AudioFileInfo file)
    {
        if (string.IsNullOrEmpty(file.ImportedReportPath)) return true;
        bool previouslyUnavailable = file.ImportedAudioUnavailable;
        file.ImportedAudioUnavailable = !ReportImportService.CanReadAudio(file, _reportAudioAccess);
        if (previouslyUnavailable != file.ImportedAudioUnavailable) file.NotifyAiEvidenceChanged();
        if (!file.ImportedAudioUnavailable) return true;
        StatusText.Text = "Source audio is unavailable. Saved report results remain available.";
        return false;
    }

    private async void ViewImportedReportDetails_Click(object sender, RoutedEventArgs e)
    {
        if (FileGrid.SelectedItem is AudioFileInfo file && !string.IsNullOrEmpty(file.ImportedReportPath)
            && await RefreshImportedReportAvailabilityAsync(file))
            CreateImportedReportDetailsWindow(file).ShowDialog();
    }

    internal async Task<bool> RefreshImportedReportAvailabilityAsync(AudioFileInfo file)
    {
        if (string.IsNullOrEmpty(file.ImportedReportPath)) return false;
        foreach (string share in _reportAudioAccess.UnapprovedShares(file))
            ApproveReportNetworkAudio(file.ImportedReportPath, share);
        string report = file.ImportedReportPath;
        var rows = _files.Where(row => row.ImportedReportPath == report).ToArray();
        int generation = _analysisGeneration;
        var token = _importCts.Token;
        try
        {
            var unavailable = await Task.Run(() =>
            {
                var result = new bool[rows.Length];
                for (int i = 0; i < rows.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    result[i] = !ReportAudioReadCheck(rows[i], _reportAudioAccess);
                }
                return result;
            }, token);
            if (generation != _analysisGeneration || _mainWindowClosed || token.IsCancellationRequested) return false;
            for (int i = 0; i < rows.Length; i++)
            {
                if (rows[i].ImportedAudioUnavailable == unavailable[i]) continue;
                rows[i].ImportedAudioUnavailable = unavailable[i];
                rows[i].NotifyAiEvidenceChanged();
            }
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
    }

    private bool ApproveReportNetworkAudio(string report, string share)
    {
        if (AudioAuditorSettings.OfflineMode) return false;
        bool approved = ReportNetworkAudioApproval?.Invoke(report, share)
            ?? MessageBox.Show(this, $"Allow {Path.GetFileName(report)} to access source audio on {share}?\n\nWindows may authenticate to this server. Permission lasts for this session and this report only.",
                "Network Audio in Report", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        if (approved) _reportAudioAccess.ApproveShare(report, share);
        return approved;
    }

    internal Window CreateImportedReportDetailsWindow(AudioFileInfo file)
    {
        string json = JsonSerializer.Serialize(file, new JsonSerializerOptions
        { WriteIndented = true, IgnoreReadOnlyProperties = true, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            Converters = { new JsonStringEnumConverter() } });
        string details = "Report: " + file.ImportedReportPath + "\nAudio: " + file.FilePath + "\n\n"
            + (file.ImportedReportFields is { Count: > 0 }
                ? string.Join("\n\n", file.ImportedReportFields.Select(f => f.Key + ": " + f.Value))
                : string.Join("\n\n", ExportService.GetReportFields(file).Select(f => f.Label + ": " + f.Value)));
        return new AiEvidenceWindow(this, file.FileName,
            file.ImportedAudioUnavailable ? "Saved report results. Source audio is unavailable." : "Saved report results.",
            null, details, json) { Title = "Imported Report Details - " + file.FileName };
    }

    private void RestoreReportMenuState()
    {
        foreach (var item in _reportDisabledMenuItems) item.Key.IsEnabled = item.Value;
        _reportDisabledMenuItems.Clear();
    }

    private void ApplyReportMenuAvailability(ContextMenu menu)
    {
        RefreshFileMenuAvailability();
    }

    private void ApplyPendingLocalAiMenuAvailability(ContextMenu menu)
    {
        RefreshFileMenuAvailability();
    }
}
