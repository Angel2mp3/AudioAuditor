using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private CancellationTokenSource _importCts = new();
    private readonly LoadedFilePathIndex _loadedFilePaths;
    private readonly HashSet<string> _sessionRootPathSet = new(StringComparer.OrdinalIgnoreCase);
    private Task _sessionSaveTask = Task.CompletedTask;
    private Task _extractionCleanupTask = Task.CompletedTask;
    private readonly List<FileDiscoveryResult> _ownedFileDiscoveries = new();
    internal Task SessionSaveCompletion => _sessionSaveTask;

    private void OwnExtractedFiles(FileDiscoveryResult discovered)
    {
        if (discovered.TemporaryDirectories.Count == 0) return;
        lock (_ownedFileDiscoveries) _ownedFileDiscoveries.Add(discovered);
    }

    private Task DiscardOwnedExtractedFilesAsync()
    {
        FileDiscoveryResult[] owned;
        lock (_ownedFileDiscoveries)
        {
            owned = _ownedFileDiscoveries.ToArray();
            _ownedFileDiscoveries.Clear();
        }
        _extractionCleanupTask = Task.Run(() =>
        {
            var remaining = new List<string>();
            foreach (var discovered in owned)
            {
                discovered.DiscardExtractedFiles();
                remaining.AddRange(discovered.TemporaryDirectories.Where(Directory.Exists));
            }
            // A cancelled scanner can still hold a file briefly. Keep ownership so close retries
            // after playback and analysis have stopped instead of losing the directory forever.
            if (remaining.Count > 0)
                lock (_ownedFileDiscoveries)
                    _ownedFileDiscoveries.Add(new FileDiscoveryResult(new(), new(), 0) { TemporaryDirectories = remaining });
        });
        return _extractionCleanupTask;
    }

    private Task PrepareAndAnalyzeAsync(string[] paths, bool showEmptyNotice = false)
        => PrepareAndAnalyzeSourcesAsync(paths, showEmptyNotice, savedAudio: null);

    private async Task PrepareAndAnalyzeSourcesAsync(string[] paths, bool showEmptyNotice, IReadOnlyList<string>? savedAudio)
    {
        int generation = _analysisGeneration;
        var token = _importCts.Token;
        if (_mainWindowClosed) return;
            _scanCompletionEpoch++;
        if (!_isAnalyzing) StatusText.Text = "Preparing files...";
        var progressWatch = Stopwatch.StartNew();
        FileDiscoveryResult? discovered = null;
        bool submitted = false;
        bool preparing = true;
        try
        {
            var reportPaths = paths.Any(ReportImportService.IsReportPath)
                ? await Task.Run(() => paths.Where(p => ReportImportService.IsReportPath(p) && !System.IO.Directory.Exists(p)).ToArray(), token)
                : Array.Empty<string>();
            if (generation != _analysisGeneration || _mainWindowClosed || token.IsCancellationRequested) return;
            if (reportPaths.Length > 0)
            {
                await ImportReportPathsAsync(reportPaths, generation, token);
                if (generation != _analysisGeneration || _mainWindowClosed || token.IsCancellationRequested) return;
                var reportSet = new HashSet<string>(reportPaths, StringComparer.OrdinalIgnoreCase);
                paths = paths.Where(p => !reportSet.Contains(p)).ToArray();
                if (paths.Length == 0 && savedAudio == null) return;
            }
            var playlistAccess = PlaylistAccess;
            void ReportProgress(int count)
            {
                if (progressWatch.ElapsedMilliseconds < 100) return;
                progressWatch.Restart();
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (preparing && generation == _analysisGeneration && !_mainWindowClosed && !_isAnalyzing)
                        StatusText.Text = $"Preparing files... {count:N0} supported files found";
                }, DispatcherPriority.Background);
            }
            void ReportError(string path, Exception error)
            {
                if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(error, "File discovery");
            }
            discovered = await Task.Run(() => savedAudio == null
                ? FileSourceExpander.DiscoverSources(paths, token, ReportProgress, ReportError, playlistAccess)
                : FileSourceExpander.DiscoverSessionSources(paths, savedAudio, token, ReportProgress, ReportError, playlistAccess), token);
            if (generation != _analysisGeneration || _mainWindowClosed || token.IsCancellationRequested) return;
            var slice = Stopwatch.StartNew();
            foreach (string root in discovered.Roots)
            {
                if (_sessionRootPathSet.Add(root)) _sessionRootPaths.Add(root);
                if (slice.ElapsedMilliseconds < 8) continue;
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (generation != _analysisGeneration || _mainWindowClosed || token.IsCancellationRequested) return;
                slice.Restart();
            }
            if (discovered.Files.Count > 0)
            {
                OwnExtractedFiles(discovered);
                submitted = true;
                RecordInterruptedScan();
                await AnalyzeManifestAsync(discovered.Files, generation);
                if (generation == _analysisGeneration && !_mainWindowClosed && !_isAnalyzing) UpdateStatusSummary();
            }
            else if (showEmptyNotice && discovered.SkippedSources == 0)
                ErrorDialog.Show("No Files Found", "No supported audio files found in the selected folders.", this);
            else if (!_isAnalyzing) StatusText.Text = "No supported audio files found.";
            if (generation == _analysisGeneration && !_mainWindowClosed && discovered.SkippedSources > 0)
                StatusText.Text += $"  |  {discovered.SkippedSources:N0} files or folders could not be read";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            preparing = false;
            if (!submitted || token.IsCancellationRequested)
            {
                if (discovered != null) await Task.Run(discovered.DiscardExtractedFiles);
            }
        }
    }
}
