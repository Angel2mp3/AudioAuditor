using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Data;
using System.Windows.Threading;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private int _fileCollectionRevision;
    private int _scanCompletionEpoch;
    internal Dictionary<string, double> LastScanPhaseMilliseconds { get; } = new();

    private void RecordScanPhase(string phase, long started)
    {
        LastScanPhaseMilliseconds.TryGetValue(phase, out double previous);
        LastScanPhaseMilliseconds[phase] = previous + Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    private void RefreshScanFavoriteSort()
    {
        if (_filteredView is ListCollectionView view && view.CustomSort is SourceOrderComparer && FavoritesService.Count == 0)
            return;
        // A column the user sorted by stays sorted when the scan finishes.
        if (_filteredView is ListCollectionView { CustomSort: ColumnSortComparer }) return;
        var sort = _filteredView?.SortDescriptions;
        if (sort is { Count: 2 } && sort[0].PropertyName == nameof(AudioFileInfo.IsFavorite)
            && sort[0].Direction == ListSortDirection.Descending && sort[1].PropertyName == nameof(AudioFileInfo.FavoriteOrder)
            && sort[1].Direction == ListSortDirection.Ascending)
            return;
        RefreshFavoriteSort();
    }

    private sealed record ScanCompletionSnapshot(int Epoch, int Revision, string Summary, string[] SessionFiles,
        string[] Roots, List<AudioFileInfo>? RipLogFiles, bool SaveSession, AudioFileInfo[] ImportedRows);

    private bool CanCompleteScan(int generation, int epoch) => generation == _analysisGeneration
        && epoch == _scanCompletionEpoch && !_mainWindowClosed && !_isAnalyzing;

    private async Task<ScanCompletionSnapshot?> CaptureScanCompletionAsync(int generation)
    {
        long started = Stopwatch.GetTimestamp();
        int epoch = _scanCompletionEpoch;
        while (CanCompleteScan(generation, epoch))
        {
            int revision = _fileCollectionRevision;
            bool saveSession = ThemeManager.RestoreLastSessionEnabled;
            bool checkLogs = ThemeManager.RipLogCheckEnabled && RipLogCheckService.IsAvailable;
            int total = _files.Count;
            var paths = saveSession ? new List<string>(total) : null;
            var reports = saveSession ? new List<AudioFileInfo>() : null;
            var logs = checkLogs ? new List<AudioFileInfo>(total) : null;
            int valid = 0, fake = 0, unknown = 0, corrupt = 0, optimized = 0, mqa = 0, ai = 0;
            var slice = Stopwatch.StartNew();
            bool restart = false;
            for (int i = 0; i < total; i++)
            {
                var file = _files[i];
                switch (file.Status)
                {
                    case AudioStatus.Valid: valid++; break;
                    case AudioStatus.Fake: fake++; break;
                    case AudioStatus.Unknown: unknown++; break;
                    case AudioStatus.Corrupt: corrupt++; break;
                    case AudioStatus.Optimized: optimized++; break;
                }
                if (file.IsMqa) mqa++;
                if (file.IsAiPossibleOrYes) ai++;
                if (!string.IsNullOrEmpty(file.ImportedReportPath)) reports?.Add(file);
                else
                {
                    if (!file.IsCueVirtualTrack && !string.IsNullOrEmpty(file.FilePath)) paths?.Add(file.FilePath);
                    logs?.Add(file);
                }
                if (slice.Elapsed.TotalMilliseconds < 8 && (i + 1) % 512 != 0) continue;
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (!CanCompleteScan(generation, epoch)) return null;
                if (revision != _fileCollectionRevision) { restart = true; break; }
                slice.Restart();
            }
            if (restart || saveSession != ThemeManager.RestoreLastSessionEnabled
                || checkLogs != (ThemeManager.RipLogCheckEnabled && RipLogCheckService.IsAvailable)) continue;
            string optimizedPart = optimized > 0 ? $", {optimized} optimized" : "";
            string mqaPart = mqa > 0 ? $", {mqa} MQA" : "";
            string aiPart = ai > 0 ? $", {ai} AI" : "";
            string summary = $"{total} files — {valid} real, {fake} fake, {unknown} unknown, {corrupt} corrupted{optimizedPart}{mqaPart}{aiPart}";
            RecordScanPhase("completionSnapshot", started);
            return new(epoch, revision, summary, paths?.ToArray() ?? Array.Empty<string>(),
                saveSession ? _sessionRootPaths.ToArray() : Array.Empty<string>(), logs, saveSession,
                reports?.ToArray() ?? Array.Empty<AudioFileInfo>());
        }
        return null;
    }

    private void SaveScanCompletion(ScanCompletionSnapshot snapshot, int generation)
    {
        if (!CanCompleteScan(generation, snapshot.Epoch) || snapshot.Revision != _fileCollectionRevision) return;
        if (snapshot.SaveSession && ThemeManager.RestoreLastSessionEnabled)
        {
            _sessionSaveTask = SessionRestoreService.SaveAsync(snapshot.Roots, snapshot.SessionFiles, snapshot.ImportedRows);
            _sessionSaveTask.Observe("Save session");
        }
        if (snapshot.RipLogFiles != null) BackfillRipLogsAsync(snapshot.RipLogFiles).Observe(nameof(BackfillRipLogsAsync));
    }
}
