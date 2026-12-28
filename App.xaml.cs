using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using AudioQualityChecker.Services;

namespace AudioQualityChecker
{
    public partial class App : Application
    {
        private static Mutex? _singleInstanceMutex;
        private static bool _createdNewMutex;
        private bool _updateOnlyExit;

        /// <summary>
        /// File/folder paths captured from the command line at startup.
        /// MainWindow consumes these once it's loaded.
        /// </summary>
        public static IReadOnlyList<string> PendingStartupPaths { get; private set; } = Array.Empty<string>();

        // A stable, explicit AppUserModelID gives our Windows media (SMTC) session a consistent
        // identity, so AudioAuditor appears under a clean, unchanging name in Pano Scrobbler's
        // app list (and groups predictably on the taskbar) instead of a derived process id.
        [DllImport("shell32.dll", PreserveSig = false)]
        private static extern void SetCurrentProcessExplicitAppUserModelID(
            [MarshalAs(UnmanagedType.LPWStr)] string appID);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(uint processId);

        // SendMessageTimeout, not SendMessage: a plain SendMessage blocks until the target's message
        // loop gets round to us, so launching a file while the running instance is busy (mid-scan on
        // the UI thread) left the new process hung with no window and no feedback. ABORTIFHUNG bails
        // out immediately if Windows already considers the target unresponsive.
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd, int msg, IntPtr wParam, ref CopyDataStruct lParam,
            int flags, int timeoutMs, out IntPtr result);

        private const int SMTO_ABORTIFHUNG = 0x0002;
        private const int ERROR_TIMEOUT = 1460;
        private const int CopyDataTimeoutMs = 2000;

        [StructLayout(LayoutKind.Sequential)]
        private struct CopyDataStruct
        {
            public IntPtr dwData;
            public int cbData;
            public IntPtr lpData;
        }

        private const int SW_RESTORE = 9;
        private const int WM_COPYDATA = 0x004A;

        protected override void OnStartup(StartupEventArgs e)
        {
            if (e.Args is [UpdateInstallation.HelperSwitch, var updateJob])
            {
                _updateOnlyExit = true;
                int exit = Task.Run(() => UpdateInstallation.RunHelperAsync(updateJob)).GetAwaiter().GetResult();
                // WPF processes StartupUri after this callback, even with shutdown queued.
                Shutdown(exit); Environment.Exit(exit); return;
            }
            // Stable media-session identity (see P/Invoke note). Best-effort; never block startup.
            try { SetCurrentProcessExplicitAppUserModelID("AngelSoftware.AudioAuditor"); } catch { }

            // Capture file/folder args from "Open With" or drag-onto-exe launches
            var paths = (e.Args ?? Array.Empty<string>())
                .Where(a => !string.IsNullOrWhiteSpace(a) && !a.StartsWith("-"))
                .ToArray();

            // Did a fatal crash relaunch us? (marker arg is filtered out of `paths`
            // above because it starts with '-'.)
            bool isCrashRelaunch = (e.Args ?? Array.Empty<string>())
                .Any(a => string.Equals(a, RelaunchMarkerArg, StringComparison.OrdinalIgnoreCase));

            const string mutexName = "AudioAuditor_SingleInstance_F7A3B2";
            _singleInstanceMutex = new Mutex(true, mutexName, out bool createdNew);
            _createdNewMutex = createdNew;

            if (!createdNew && isCrashRelaunch)
            {
                // The crashing instance that spawned us may still be tearing down and
                // briefly holding the mutex. Wait for it to release (or be abandoned when
                // it dies) instead of exiting — otherwise the relaunch silently no-ops.
                try
                {
                    if (_singleInstanceMutex.WaitOne(TimeSpan.FromSeconds(5)))
                    {
                        createdNew = true;        // we now own it — act as the primary instance
                        _createdNewMutex = true;
                    }
                }
                catch (AbandonedMutexException)
                {
                    // Previous owner died without releasing — ownership transfers to us.
                    createdNew = true;
                    _createdNewMutex = true;
                }
            }

            if (!createdNew)
            {
                // Another instance is already running — forward any paths via WM_COPYDATA, then exit.
                bool delivered = ForwardPathsToExistingInstance(paths, out IntPtr target);
                if (delivered)
                    BringExistingInstanceToFront(target);
                else
                    MessageBox.Show(
                        "AudioAuditor is already running but did not respond, so the selected files were not opened. Wait a moment, then open them again.",
                        "AudioAuditor", MessageBoxButton.OK, MessageBoxImage.Warning);
                _singleInstanceMutex?.Dispose();
                _singleInstanceMutex = null;
                _updateOnlyExit = true;
                // WPF still processes StartupUri after this callback, even with shutdown queued, and
                // would build a MainWindow this process never initialized themes for.
                Shutdown(); Environment.Exit(delivered ? 0 : 1); return;
            }

            PendingStartupPaths = paths;

            // A scan or a spectrogram export that was killed mid-decode leaves its ffmpeg temp WAV
            // behind, and those are sized by track length — a batch export runs several at once, so
            // they add up fast. The CLI already sweeps at startup; the GUI never did. Placed after
            // the single-instance guard so only the primary instance sweeps.
            _ = Task.Run(FfmpegDecoder.CleanStaleTempFiles);

            if (!(e.Args ?? []).Contains(UpdateInstallation.SkipOnceSwitch) && UpdatePreferences.Read() is { AutomaticUpdates: true, Offline: false }
                && UpdateCoordinator.ReadStaged("gui", Environment.ProcessPath!) is { } staged
                && UpdateInstallation.TryStart(staged, true, e.Args ?? [], true))
            { _updateOnlyExit = true; Shutdown(); Environment.Exit(0); return; }
            base.OnStartup(e);
            ThemeManager.Initialize();
            ApplyGpuRenderMode();
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                new RoutedEventHandler(UiMotion.OnWindowLoaded));

            // Crash logging — active by default; user can opt out via the first-run
            // prompt (shown by MainWindow) or in Settings. Logs are local-only and
            // path-sanitized (see LocalCrashLogger). Hook all three crash channels so
            // UI-thread and background-task failures are captured, not just AppDomain.
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            {
                if (ThemeManager.CrashLoggingEnabled && args.ExceptionObject is Exception ex)
                    LocalCrashLogger.Write(ex, "AppDomain (fatal)");
                // This channel is always terminal; leave a breadcrumb so the next launch
                // can show a subtle "recovered from a problem" notice.
                if (args.ExceptionObject is Exception fatal)
                    TrySnapshotAndMarkCrash(fatal);
            };

            DispatcherUnhandledException += (_, args) =>
            {
                if (ThemeManager.CrashLoggingEnabled)
                    LocalCrashLogger.Write(args.Exception, "UI thread (Dispatcher)");

                // Try to recover in place: many UI-thread faults (a binding/render glitch,
                // a click handler that threw) don't corrupt app state. Swallowing them keeps
                // the app alive. A crash-loop guard prevents masking a truly broken state —
                // if we recover too many times in a short window, we stop recovering and let
                // it fail fast (and relaunch) instead. Exceptions that mean the process is
                // already hosed (e.g. out of memory) are never recovered in place.
                if (IsRecoverable(args.Exception) && ShouldAttemptInPlaceRecovery())
                {
                    NoteRecovery();
                    ShowRecoveryNotice();
                    args.Handled = true; // recovered — keep running
                    return;
                }

                // Recovery budget exhausted → treat as fatal: snapshot + relaunch clean.
                TrySnapshotAndMarkCrash(args.Exception);
                RelaunchAfterFatal();
                // Leave Handled = false so the process still terminates.
            };

            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                if (ThemeManager.CrashLoggingEnabled)
                    LocalCrashLogger.Write(args.Exception, "Background task (unobserved)");
                // Unobserved task exceptions are non-fatal by default in modern .NET;
                // observing them keeps the process alive without further action.
                args.SetObserved();
            };
        }

        /// <summary>
        /// Applies the user's GPU acceleration choice process-wide. Must run once at
        /// startup; WPF reads ProcessRenderMode when the first window's render target is
        /// created. ForceSoftware pins the CPU rasterizer (for broken/blacklisted GPU
        /// drivers); Auto leaves WPF on its hardware-accelerated Default — there is no
        /// per-process way to *force* the GPU beyond not disabling it.
        /// </summary>
        private static void ApplyGpuRenderMode()
        {
            try
            {
                RenderOptions.ProcessRenderMode = ThemeManager.GpuRenderMode == GpuRenderMode.ForceSoftware
                    ? RenderMode.SoftwareOnly
                    : RenderMode.Default;
            }
            catch { /* never let a rendering preference block startup */ }
        }

        // ── In-place UI-thread crash recovery + crash-loop guard ─────────────

        // If more than this many UI-thread faults are recovered within the window below,
        // stop recovering — repeated faults usually mean genuinely broken state.
        private const int RecoveryBudget = 3;
        private static readonly TimeSpan RecoveryWindow = TimeSpan.FromSeconds(20);
        private static readonly System.Collections.Generic.Queue<DateTime> _recentRecoveries = new();
        private static bool _recoveryNoticeShownThisRun;

        /// <summary>
        /// Some exceptions mean the process is already in an unrecoverable state — swallowing
        /// them just hides corruption. Let those fall through to the fatal relaunch path.
        /// </summary>
        private static bool IsRecoverable(Exception? ex)
        {
            return ex is not (OutOfMemoryException
                              or StackOverflowException   // (not catchable here, but explicit)
                              or AccessViolationException
                              or System.Runtime.InteropServices.SEHException);
        }

        private static bool ShouldAttemptInPlaceRecovery()
        {
            // Prune entries older than the window, then check if we're still under budget.
            var now = DateTime.UtcNow;
            while (_recentRecoveries.Count > 0 && now - _recentRecoveries.Peek() > RecoveryWindow)
                _recentRecoveries.Dequeue();
            return _recentRecoveries.Count < RecoveryBudget;
        }

        private static void NoteRecovery() => _recentRecoveries.Enqueue(DateTime.UtcNow);

        private static void ShowRecoveryNotice()
        {
            try
            {
                if (_recoveryNoticeShownThisRun) return;
                _recoveryNoticeShownThisRun = true;
                if (Current?.MainWindow is MainWindow mw)
                {
                    mw.ShowThemedNotice(
                        "Recovered from a problem",
                        "AudioAuditor hit an unexpected error but kept running. If anything looks off, restarting is the safest fix.");
                }
            }
            catch { /* a notice must never escalate a crash */ }
        }

        /// <summary>Saves a session snapshot and drops a recovery breadcrumb for next launch.</summary>
        private static void TrySnapshotAndMarkCrash(Exception ex)
        {
            try
            {
                if (Current?.MainWindow is MainWindow mw)
                    mw.SaveSessionState(crashSnapshot: true);
            }
            // LocalCrashLogger.Write never throws internally, so it is safe even on this path.
            // Losing the snapshot silently means the post-crash restore offer has nothing to show.
            catch (Exception snapEx) { if (Services.ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(snapEx); }
            // Bounded: the failure may have happened while the cache held its own locks.
            AudioQualityChecker.MainWindow.FlushScanCacheBounded(TimeSpan.FromSeconds(3));
            try { SessionRestoreService.WriteRecoveryMarker(ex?.GetType().Name ?? "crash"); }
            catch (Exception markerEx) { if (Services.ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(markerEx); }
        }

        /// <summary>
        /// Relaunches the app once after a fatal crash, passing a marker arg and guarding
        /// against a relaunch loop (don't relaunch if we ourselves were just relaunched).
        /// </summary>
        private static void RelaunchAfterFatal()
        {
            if (Closing) return;
            try
            {
                bool wasRelaunched = (Environment.GetCommandLineArgs() ?? Array.Empty<string>())
                    .Any(a => string.Equals(a, RelaunchMarkerArg, StringComparison.OrdinalIgnoreCase));
                if (wasRelaunched) return; // already a relaunch — don't loop

                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exePath)) return;

                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = RelaunchMarkerArg,
                    UseShellExecute = true,
                });
            }
            catch { /* best effort — never throw from a crash path */ }
        }

        /// <summary>Set once the main window has closed: a late error must not start the app again.</summary>
        internal static bool Closing { get; set; }

        // Command-line marker telling a relaunched instance it came from a crash.
        public const string RelaunchMarkerArg = "--recovered-from-crash";

        // Long enough for a running instance that is still starting, or briefly busy, to answer.
        private static readonly TimeSpan ForwardBudget = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan ForwardRetryDelay = TimeSpan.FromMilliseconds(250);

        private static bool ForwardPathsToExistingInstance(string[] paths, out IntPtr target)
        {
            target = IntPtr.Zero;
            if (paths == null || paths.Length == 0)
            {
                target = FindExistingMainWindows().FirstOrDefault(IsWindowVisible);
                return true;
            }
            try
            {
                return SingleInstanceForwarding.Deliver(paths, FindExistingMainWindows, SendPaths,
                    ForwardBudget, ForwardRetryDelay, out target);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ExternalException)
            {
                return false;
            }
        }

        private static ForwardResult SendPaths(IntPtr hwnd, string[] paths)
        {
            var (payload, byteCount) = CopyDataPayload.Pack(paths);
            IntPtr buffer = Marshal.StringToHGlobalUni(payload);
            try
            {
                var cds = new CopyDataStruct
                {
                    dwData = (IntPtr)AudioQualityChecker.MainWindow.OpenPathsCopyDataId,
                    cbData = byteCount, // UTF-16 bytes including terminator
                    lpData = buffer
                };
                // This launch holds the user's foreground permission; pass it on so the running
                // window can bring itself forward when it shows the opened files.
                if (GetWindowThreadProcessId(hwnd, out uint processId) != 0) AllowSetForegroundWindow(processId);
                IntPtr sent = SendMessageTimeout(hwnd, WM_COPYDATA, SingleInstanceForwarding.RequestId, ref cds,
                    SMTO_ABORTIFHUNG, CopyDataTimeoutMs, out IntPtr result);
                if (sent == IntPtr.Zero)
                    return Marshal.GetLastWin32Error() == ERROR_TIMEOUT ? ForwardResult.Pending : ForwardResult.NotDelivered;
                return result == SingleInstanceForwarding.Acknowledged
                    ? ForwardResult.Acknowledged : ForwardResult.ProcessedWithoutAcknowledgment;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>
        /// Top-level main windows of other running instances, including one hidden in the tray.
        /// Process.MainWindowHandle is zero for a hidden window, which used to drop the paths.
        /// </summary>
        private static IReadOnlyList<IntPtr> FindExistingMainWindows()
        {
            // GetProcessesByName hands back live Process objects that each hold an OS handle;
            // without disposal every "Open With" launch leaks one per running instance.
            using var current = System.Diagnostics.Process.GetCurrentProcess();
            var others = new HashSet<uint>();
            foreach (var proc in System.Diagnostics.Process.GetProcessesByName(current.ProcessName))
            {
                if (proc.Id != current.Id) others.Add((uint)proc.Id);
                proc.Dispose();
            }
            var found = new List<IntPtr>();
            if (others.Count == 0) return found;
            var title = new System.Text.StringBuilder(64);
            EnumWindows((hwnd, _) =>
            {
                if (GetWindowThreadProcessId(hwnd, out uint processId) == 0 || !others.Contains(processId)) return true;
                title.Clear();
                GetWindowText(hwnd, title, title.Capacity);
                // MainWindow is the only window titled exactly this, and the only one that accepts paths.
                if (title.ToString() == "AudioAuditor") found.Add(hwnd);
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static void BringExistingInstanceToFront(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd)) return;
            if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
            SetForegroundWindow(hwnd);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_updateOnlyExit)
            {
                if (_createdNewMutex && _singleInstanceMutex != null) { _singleInstanceMutex.ReleaseMutex(); _singleInstanceMutex.Dispose(); }
                base.OnExit(e); return;
            }
            // Slider drags queue a debounced settings write; flush it so quitting mid-drag (or
            // right after releasing) still persists the final value.
            try { Services.ThemeManager.FlushPendingPlayOptions(); }
            catch (Exception ex) { if (Services.ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex); }

            // Stats are accumulated in memory and written periodically rather than on every
            // recorded event, so anything since the last flush would be lost without this.
            try { Services.LocalStatsCollector.Flush(); }
            catch (Exception ex) { if (Services.ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex); }

            if (_createdNewMutex && _singleInstanceMutex != null)
            {
                _singleInstanceMutex.ReleaseMutex();
                _singleInstanceMutex.Dispose();
            }
            base.OnExit(e);
        }
    }
}
