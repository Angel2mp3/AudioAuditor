using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using AudioQualityChecker.Services;

namespace AudioQualityChecker
{
    /// <summary>
    /// Keeps a long scan recoverable: results reach disk while the scan runs, the scanned roots
    /// are recorded until the scan finishes, and the scan pauses before the PC runs out of memory.
    /// </summary>
    public partial class MainWindow
    {
        // ── Scan cache checkpoints ──────────────────────────────────────
        // The cache used to be written only when a whole scan finished, so a crash at 90% of a
        // library lost every result. SaveToDisk writes only the rows changed since the last save.
        // A save re-reads the cache index, so it costs ~0.6 s at 50k entries and ~1 s at 100k
        // (measured). The interval stretches to 40x the last save so checkpoints stay a small
        // background cost on a big cache.
        private const long CacheCheckpointMinIntervalMs = 30_000;
        private long _cacheCheckpointIntervalMs = CacheCheckpointMinIntervalMs;
        private long _lastCacheCheckpointTick = Environment.TickCount64;
        private int _cacheCheckpointRunning;
        private int _forcedCheckpointPending;

        private void CheckpointScanCacheIfDue(bool force = false)
        {
            if (!ThemeManager.ScanCacheEnabled) return;
            long now = Environment.TickCount64;
            if (!force && now - Interlocked.Read(ref _lastCacheCheckpointTick) < Interlocked.Read(ref _cacheCheckpointIntervalMs)) return;
            if (!ScanCacheService.HasPendingChanges) return;
            // A running save may already have taken its snapshot. Publish the request before
            // competing for the writer so either this save or its successor covers it.
            if (force) Interlocked.Exchange(ref _forcedCheckpointPending, 1);
            if (Interlocked.CompareExchange(ref _cacheCheckpointRunning, 1, 0) != 0) return;
            Interlocked.Exchange(ref _forcedCheckpointPending, 0);
            Interlocked.Exchange(ref _lastCacheCheckpointTick, now);
            _ = Task.Run(() =>
            {
                try
                {
                    long started = Environment.TickCount64;
                    var error = ScanCacheService.SaveToDisk();
                    Interlocked.Exchange(ref _cacheCheckpointIntervalMs,
                        Math.Max(CacheCheckpointMinIntervalMs, (Environment.TickCount64 - started) * 40));
                    if (error != null) ReportScanCacheSaveFailure(error, "Scan cache checkpoint");
                }
                catch (Exception ex) { ReportScanCacheSaveFailure(ex, "Scan cache checkpoint"); }
                finally { Volatile.Write(ref _cacheCheckpointRunning, 0); }
                if (Interlocked.Exchange(ref _forcedCheckpointPending, 0) != 0)
                    CheckpointScanCacheIfDue(force: true);
            });
        }

        // The large-import notice promises results are saved as the scan goes. When a save fails
        // (full disk, permissions) the user hears about it once per scan rather than per file.
        // Unsaved results stay pending, so the next checkpoint retries them.
        private int _scanCacheSaveWarned;

        private void ResetScanCacheSaveWarning() => Interlocked.Exchange(ref _scanCacheSaveWarned, 0);

        private void ReportScanCacheSaveFailure(Exception error, string context)
        {
            if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(error, context);
            if (Interlocked.Exchange(ref _scanCacheSaveWarned, 1) != 0) return;
            Dispatcher.InvokeAsync(() =>
            {
                if (_mainWindowClosed) return;
                ShowThemedNotice("Scan results not saved",
                    "Recent scan results could not be written to disk. Check free disk space and folder permissions. "
                    + "The results stay in this session and saving will be retried.", autoDismissSeconds: 15);
            });
        }

        /// <summary>Bounded synchronous save for exit and crash paths, where the process may end next.</summary>
        internal static void FlushScanCacheBounded(TimeSpan limit)
        {
            if (!ThemeManager.ScanCacheEnabled || !ScanCacheService.HasPendingChanges) return;
            try
            {
                var save = Task.Run(ScanCacheService.SaveToDisk);
                if (save.Wait(limit) && save.Result is { } error && ThemeManager.CrashLoggingEnabled)
                    LocalCrashLogger.Write(error, "Scan cache flush");
            }
            catch (Exception ex) { if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex, "Scan cache flush"); }
        }

        // ── Interrupted-scan record ─────────────────────────────────────
        // Writes and clears are chained so a slow write can never land after the clear that
        // followed it and resurrect a finished scan.
        private Task _interruptedScanWrites = Task.CompletedTask;

        private void RecordInterruptedScan()
        {
            string[] roots = _sessionRootPaths.ToArray();
            if (roots.Length == 0) return;
            _interruptedScanWrites = _interruptedScanWrites.ContinueWith(
                _ => SessionRestoreService.SaveInterruptedScan(roots), TaskScheduler.Default);
        }

        private void ClearInterruptedScan()
        {
            _interruptedScanWrites = _interruptedScanWrites.ContinueWith(
                _ => SessionRestoreService.ClearInterruptedScan(), TaskScheduler.Default);
        }

        /// <summary>Offers the unfinished scan once. Returns true when the user chose to resume it.</summary>
        private bool OfferInterruptedScanResume()
        {
            try
            {
                if (!SessionRestoreService.TryTakeInterruptedScan(out var roots) || _mainWindowClosed) return false;
                string what = DisplayText.Count(roots.Length, "folder or file", "folders or files");
                string cached = ThemeManager.ScanCacheEnabled ? " Files that were already checked load instantly." : "";
                if (!ErrorDialog.Confirm("Resume unfinished scan?",
                        $"Your last scan of {what} didn't finish. Resume it now?{cached}", this, "Resume", "Not now"))
                    return false;
                _startupSessionAllowed?.TrySetResult(false);
                ObserveUiTask(PrepareAndAnalyzeAsync(roots), "Resume interrupted scan");
                return true;
            }
            catch (Exception ex)
            {
                if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex);
                return false;
            }
        }

        // ── Time-left estimate ──────────────────────────────────────────
        private ScanEtaEstimator? _scanEta;
        private DispatcherTimer? _scanEtaTimer;

        /// <summary>
        /// Registers the batch with the estimator, then sizes each file and checks the cache index
        /// in the background, so the estimate knows a 70-minute FLAC from a cache hit before
        /// reaching it. Index-only: no cached row is decoded.
        /// </summary>
        private void StartScanEtaProfiling(ScanEtaEstimator eta, IReadOnlyList<string> paths, string? fingerprint, CancellationToken ct)
        {
            // Registration is synchronous so a file can never finish before it is known.
            foreach (string path in paths) eta.Add(path);
            bool cacheOn = ThemeManager.ScanCacheEnabled;
            _ = Task.Run(() =>
            {
                try
                {
                    if (cacheOn) ScanCacheService.EnsureLoaded();
                    foreach (string path in paths)
                    {
                        if (ct.IsCancellationRequested) return;
                        if (ScanCacheService.TryProfile(path, fingerprint, cacheOn, out long bytes, out bool cached))
                            eta.Profile(path, bytes, cached);
                    }
                }
                catch (Exception ex) { if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex, "Scan time estimate"); }
            }, ct);

            _scanEtaTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) =>
            {
                if (!_isAnalyzing || _scanEta is not { } live) { _scanEtaTimer!.Stop(); return; }
                AnalysisEtaText.Text = ScanEtaEstimator.Format(live.Remaining());
            }, Dispatcher);
            _scanEtaTimer.Start();
        }

        // A fresh scan with this many files the cache can't answer gets a heads-up notice.
        private const int LargeImportNoticeFiles = 20_000;

        // ── Low system memory ───────────────────────────────────────────
        // The GC reports the whole machine's memory load at each collection. Past its own
        // high-load threshold (about 90% of RAM) the PC starts paging, so the scan pauses instead
        // of dragging the system down. Resuming is the user's call; a grace period afterwards
        // stops it pausing again straight away.
        private const long LowMemoryCheckIntervalMs = 2_000;
        private const long LowMemoryResumeGraceMs = 60_000;
        private long _lowMemoryCheckTick;
        private long _lowMemoryGraceUntil;
        private int _lowMemoryPausePending;

        private void PauseIfSystemMemoryLow()
        {
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lowMemoryCheckTick) < LowMemoryCheckIntervalMs) return;
            Interlocked.Exchange(ref _lowMemoryCheckTick, now);
            if (now < Interlocked.Read(ref _lowMemoryGraceUntil) || !_analysisPauseEvent.IsSet) return;

            var info = GC.GetGCMemoryInfo();
            if (info.HighMemoryLoadThresholdBytes <= 0 || info.MemoryLoadBytes < info.HighMemoryLoadThresholdBytes) return;
            if (Interlocked.Exchange(ref _lowMemoryPausePending, 1) != 0) return;

            _ = Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    if (!_isAnalyzing || !_analysisPauseEvent.IsSet || _mainWindowClosed) return;
                    AnalysisPause_Click(AnalysisPauseButton, new RoutedEventArgs());
                    StatusText.Text = "Scan paused: your PC is low on memory.";
                    CheckpointScanCacheIfDue(force: true);
                    ShowThemedNotice("Scan paused: low memory",
                        "Your PC is almost out of memory, so the scan paused to keep it responsive. Close some apps, then press ▶ to continue. Results so far are saved.",
                        autoDismissSeconds: 20);
                }
                finally { Volatile.Write(ref _lowMemoryPausePending, 0); }
            }, DispatcherPriority.Normal);
        }

        /// <summary>Called when the user resumes, so a still-busy PC doesn't pause the scan again immediately.</summary>
        private void StartLowMemoryGrace() =>
            Interlocked.Exchange(ref _lowMemoryGraceUntil, Environment.TickCount64 + LowMemoryResumeGraceMs);
    }
}
