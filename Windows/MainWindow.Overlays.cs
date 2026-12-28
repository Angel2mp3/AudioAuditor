using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using AudioQualityChecker.Services;

namespace AudioQualityChecker
{
    /// <summary>
    /// Modal/overlay UI for the main window: donation prompts (timed + 30-day), the one-hour feedback
    /// nudge, the reusable themed-notice toast, crash-recovery notice, restore-last-session prompt,
    /// the feature-configuration overlay, the COSMIC consent, batch and announcement overlays, and the footer
    /// support link. Pure UI/flow code split out of MainWindow.xaml.cs. The Update-available overlay
    /// intentionally stays in MainWindow.xaml.cs.
    /// </summary>
    public partial class MainWindow
    {
        static MainWindow()
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AUDIOAUDITOR_SETTINGS_DIR")))
                UsageDaysFile = AppPaths.AppDataPath("usage-days.txt");
        }

        // Overlay-owned state (used only by the methods in this partial).
        private DispatcherTimer? _feedbackUsageTimer;
        private DispatcherTimer? _donationTimer;
        private bool _donationScheduled;
        private DispatcherTimer? _themedNoticeTimer;
        private List<string>? _pendingRestoreRoots;
        private List<string>? _pendingRestoreFiles;
        private bool _cosmicPrivacyFromFeatureConfig;
        private TaskCompletionSource<bool>? _cosmicBatchTcs;

        // ═══════════════════════════════════════════
        //  Crash-recovery notice (startup)
        // ═══════════════════════════════════════════

        private void MaybeShowCrashRecoveryNotice()
        {
            try
            {
                if (SessionRestoreService.ConsumeRecoveryMarker(out _, out _))
                {
                    ShowThemedNotice(
                        "Recovered from a problem",
                        "AudioAuditor closed unexpectedly last time and has restarted. Scan results saved before the problem are kept.");
                }
            }
            catch { /* never block startup */ }
        }

        // ═══════════════════════════════════════════
        //  Donation Overlay
        // ═══════════════════════════════════════════

        private void ScheduleDonationPopup()
        {
            if (ThemeManager.DonationDismissed || _donationScheduled) return;
            _donationScheduled = true;

            _donationTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(120) };
            _donationTimer.Tick += (s, e) =>
            {
                _donationTimer!.Stop();
                _donationTimer = null;
                // Don't interrupt an in-progress analysis
                if (_isAnalyzing)
                {
                    _donationScheduled = false; // allow re-schedule after next analysis
                    return;
                }
                if (!ThemeManager.DonationDismissed)
                    ShowDonationOverlay();
            };
            _donationTimer.Start();
        }

        // ─── 30-Day Usage Donation Popup ───

        private static readonly string UsageDaysFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AudioAuditor", "usage-days.txt");

        private void Check30DayDonationPopup()
        {
            if (ThemeManager.Donation30DayShown) return;
            if (ThemeManager.FirstScanDate == default) return;

            int usageDays = CountUsageDays();
            if (usageDays < 30) return;
            if (ThemeManager.TotalFilesScannedLifetime <= 0) return;

            ShowDonation30DayOverlay();
        }

        private static int CountUsageDays()
        {
            try
            {
                if (!File.Exists(UsageDaysFile)) return 0;
                var lines = File.ReadAllLines(UsageDaysFile);
                var dates = new HashSet<string>();
                foreach (var line in lines)
                {
                    var trimmed = line.Trim();
                    if (!string.IsNullOrEmpty(trimmed))
                        dates.Add(trimmed);
                }
                return dates.Count;
            }
            catch { return 0; }
        }

        private static void RecordUsageDay()
        {
            try
            {
                string today = DateTime.Now.ToString("yyyy-MM-dd");
                string dir = Path.GetDirectoryName(UsageDaysFile)!;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                var dates = new HashSet<string>();
                if (File.Exists(UsageDaysFile))
                {
                    foreach (var line in File.ReadAllLines(UsageDaysFile))
                    {
                        var trimmed = line.Trim();
                        if (!string.IsNullOrEmpty(trimmed)) dates.Add(trimmed);
                    }
                }
                dates.Add(today);
                File.WriteAllLines(UsageDaysFile, dates.OrderBy(d => d));
            }
            catch (Exception ex)
            {
                // usage-days.txt drives the 30-day prompt. If this write keeps failing the day
                // count never advances and the feature just never fires, with nothing to show why.
                if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex);
            }
        }

        private void ShowDonationOverlay()
        {
            DonationOverlay.Visibility = Visibility.Visible;
            MainContent.Effect = new System.Windows.Media.Effects.BlurEffect { Radius = 6 };
        }

        private void HideDonationOverlay()
        {
            DonationOverlay.Visibility = Visibility.Collapsed;
            MainContent.Effect = null;
            ThemeManager.DonationDismissed = true;
            ThemeManager.SetRegistryFlag("DonationDismissed", true);
            ThemeManager.SavePlayOptions();
        }

        private void ShowDonation30DayOverlay()
        {
            double hours = ThemeManager.TotalListeningSecondsLifetime / 3600.0;
            string stats = $"Scanned {ThemeManager.TotalFilesScannedLifetime:N0} files · {hours:F1} hours of listening";
            Donation30DayStatsText.Text = stats;
            Donation30DayOverlay.Visibility = Visibility.Visible;
        }

        private void HideDonation30DayOverlay()
        {
            Donation30DayOverlay.Visibility = Visibility.Collapsed;
            ThemeManager.Donation30DayShown = true;
            ThemeManager.SavePlayOptions();
        }

        private void StartFeedbackUsageTimer()
        {
            if (ThemeManager.FeedbackOneHourShown) return;
            _feedbackUsageTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            _feedbackUsageTimer.Tick += (_, _) =>
            {
                if (ThemeManager.FeedbackOneHourShown)
                {
                    _feedbackUsageTimer?.Stop();
                    return;
                }

                if (!IsVisible || WindowState == WindowState.Minimized)
                    return;

                ThemeManager.FeedbackActiveUsageSeconds = Math.Min(3600, ThemeManager.FeedbackActiveUsageSeconds + 60);
                // Every 5 minutes is enough for a one-hour counter; the exit flush saves the rest.
                if (ThemeManager.FeedbackActiveUsageSeconds % 300 < 60 || ThemeManager.FeedbackActiveUsageSeconds >= 3600)
                    ThemeManager.SavePlayOptions();
                else
                    ThemeManager.MarkPlayOptionsDirty();
                if (ThemeManager.FeedbackActiveUsageSeconds >= 3600)
                    ShowFeedbackOneHourOverlay();
            };
            _feedbackUsageTimer.Start();
        }

        private void ShowFeedbackOneHourOverlay()
        {
            if (ThemeManager.FeedbackOneHourShown) return;
            if (!IsVisible || WindowState == WindowState.Minimized) return;
            if (DonationOverlay.Visibility == Visibility.Visible || Donation30DayOverlay.Visibility == Visibility.Visible)
                return;

            FeedbackOneHourOverlay.Visibility = Visibility.Visible;
            _feedbackUsageTimer?.Stop();
        }

        private void HideFeedbackOneHourOverlay()
        {
            FeedbackOneHourOverlay.Visibility = Visibility.Collapsed;
            ThemeManager.FeedbackOneHourShown = true;
            ThemeManager.FeedbackActiveUsageSeconds = 3600;
            ThemeManager.SavePlayOptions();
            _feedbackUsageTimer?.Stop();
        }

        private static void OpenFeedbackLink(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch { }
        }

        private void FeedbackStar_Click(object sender, RoutedEventArgs e)
        {
            OpenFeedbackLink("https://github.com/Angel2mp3/AudioAuditor");
            HideFeedbackOneHourOverlay();
        }

        private void FeedbackDonate_Click(object sender, RoutedEventArgs e)
        {
            OpenFeedbackLink("https://ko-fi.com/angelsoftware");
            HideFeedbackOneHourOverlay();
        }

        private void FeedbackIssue_Click(object sender, RoutedEventArgs e)
        {
            OpenFeedbackLink("https://github.com/Angel2mp3/AudioAuditor/issues/new");
            HideFeedbackOneHourOverlay();
        }

        private void FeedbackEmail_Click(object sender, RoutedEventArgs e)
        {
            OpenFeedbackLink("https://audioauditor.org/#contact");
            HideFeedbackOneHourOverlay();
        }

        private void FeedbackClose_Click(object sender, RoutedEventArgs e) => HideFeedbackOneHourOverlay();

        private void FeedbackOneHourBackdrop_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
            HideFeedbackOneHourOverlay();

        private void Donation30DayDonate_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://ko-fi.com/angelsoftware") { UseShellExecute = true });
            }
            catch { }
            HideDonation30DayOverlay();
        }

        private void Donation30DayClose_Click(object sender, RoutedEventArgs e)
        {
            HideDonation30DayOverlay();
        }

        private void Donation30DayBackdrop_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            HideDonation30DayOverlay();
        }

        private void DonationDonate_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://ko-fi.com/angelsoftware") { UseShellExecute = true });
            }
            catch { }
            HideDonationOverlay();
        }

        private void DonationClose_Click(object sender, RoutedEventArgs e)
        {
            HideDonationOverlay();
        }

        private void DonationBackdrop_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            // Clicking outside the popup also dismisses it
            HideDonationOverlay();
        }

        // ═══════════════════════════════════════════
        //  Themed notice toast (reusable, non-modal)
        //  Used by Settings ("scan cache turned on too") and crash recovery
        //  ("AudioAuditor recovered from a problem"). Auto-dismisses; click to close.
        // ═══════════════════════════════════════════

        /// <summary>
        /// Shows a small, self-dismissing toast in the bottom-right corner. Safe to call
        /// from any thread and before the window is fully shown. Reuses the glass theme.
        /// </summary>
        public void ShowThemedNotice(string title, string body, int autoDismissSeconds = 8)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.InvokeAsync(() => ShowThemedNotice(title, body, autoDismissSeconds));
                return;
            }

            try
            {
                ThemedNoticeTitle.Text = title ?? "";
                ThemedNoticeBody.Text = body ?? "";
                ThemedNoticeBody.Visibility = string.IsNullOrEmpty(body)
                    ? Visibility.Collapsed : Visibility.Visible;
                ThemedNoticeToast.Visibility = Visibility.Visible;

                _themedNoticeTimer?.Stop();
                if (autoDismissSeconds > 0)
                {
                    _themedNoticeTimer ??= new DispatcherTimer();
                    _themedNoticeTimer.Interval = TimeSpan.FromSeconds(autoDismissSeconds);
                    _themedNoticeTimer.Tick -= ThemedNoticeTimer_Tick;
                    _themedNoticeTimer.Tick += ThemedNoticeTimer_Tick;
                    _themedNoticeTimer.Start();
                }
            }
            catch { /* a notice must never break the caller */ }
        }

        private void ThemedNoticeTimer_Tick(object? sender, EventArgs e) => HideThemedNotice();

        private void HideThemedNotice()
        {
            _themedNoticeTimer?.Stop();
            ThemedNoticeToast.Visibility = Visibility.Collapsed;
        }

        private void ThemedNoticeClose_Click(object sender, RoutedEventArgs e) => HideThemedNotice();

        // ═══════════════════════════════════════════
        //  Restore Last Session prompt (startup)
        // ═══════════════════════════════════════════

        private Task? _sessionOfferTask;
        private TaskCompletionSource<bool>? _startupSessionAllowed;

        private void BeginStartupSessionRead()
        {
            if (!ThemeManager.RestoreLastSessionEnabled || App.PendingStartupPaths.Count != 0 || _sessionOfferTask != null) return;
            // Reading can overlap window construction. Showing the offer must still wait for
            // startup guidance and the single consumer of the interrupted-scan record.
            _startupSessionAllowed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _sessionOfferTask = PrepareSessionOfferAsync();
        }

        private bool StartupLibraryIsEmpty() =>
            !_mainWindowClosed && _analysisGeneration == 0 && _scanCompletionEpoch == 0
            && !_isAnalyzing && _files.Count == 0;

        /// <summary>
        /// If the user enabled "restore last session" and a saved session exists, shows a
        /// themed prompt offering to reload it. Called once at startup after the window is up.
        /// </summary>
        private void MaybeOfferSessionRestore()
        {
            _startupSessionAllowed?.TrySetResult(true);
            if (_sessionOfferTask != null || !StartupLibraryIsEmpty()) return;
            _sessionOfferTask = PrepareSessionOfferAsync();
        }

        private async Task PrepareSessionOfferAsync()
        {
            try
            {
                if (!ThemeManager.RestoreLastSessionEnabled) return;
                // Don't fight the startup file-open path: if the user launched us with
                // explicit paths (Open With / drag-onto-exe), skip the restore prompt.
                if (App.PendingStartupPaths is { Count: > 0 }) return;
                long revision = SessionRestoreService.SaveRevision;
                await Task.Run(() => ReadSessionOfferAsync(revision));
            }
            catch (Exception ex)
            {
                if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex);
            }
        }

        private async Task ReadSessionOfferAsync(long revision)
        {
            try
            {
                var allowed = _startupSessionAllowed?.Task;
                if (allowed != null && File.Exists(SessionRestoreService.InterruptedScanPath)
                    && !await allowed.ConfigureAwait(false)) return;
                if (!SessionRestoreService.HasSavedSession()) return;
                if (AudioFileStamp.Capture(SessionRestoreService.SessionFilePath) is not { } stamp) return;

                var state = SessionRestoreService.Load();
                if (state == null) return;
                state.ValidateForRestore();
                if (allowed != null && !await allowed.ConfigureAwait(false)) return;

                await Dispatcher.InvokeAsync(() => AfterStartupGuidance(() =>
                {
                    // A save request invalidates the read even before its file replacement lands.
                    if (StartupLibraryIsEmpty() && ThemeManager.RestoreLastSessionEnabled
                        && App.PendingStartupPaths.Count == 0 && revision == SessionRestoreService.SaveRevision
                        && stamp.IsCurrent())
                        ShowSessionRestore(state);
                }), DispatcherPriority.Background);
            }
            catch (OperationCanceledException) when (Dispatcher.HasShutdownStarted) { }
        }

        private void ShowSessionRestore(SessionRestoreService.SessionState state)
        {
            try
            {

                _pendingRestoreRoots = state.Roots ?? new List<string>();
                _pendingRestoreFiles = state.Files ?? new List<string>();
                _pendingRestoreReportRows = state.ImportedRows ?? Array.Empty<AudioQualityChecker.Models.AudioFileInfo>();
                if (_pendingRestoreRoots.Count == 0 && _pendingRestoreFiles.Count == 0 && _pendingRestoreReportRows.Length == 0) return;

                // Describe by file count when we have it (most meaningful to the user),
                // otherwise by the number of added items (folders/files).
                int fileCount = _pendingRestoreFiles.Count + _pendingRestoreReportRows.Length;
                int itemCount = _pendingRestoreRoots.Count;
                string what = fileCount > 0
                    ? $"{fileCount} file{(fileCount == 1 ? "" : "s")}"
                    : $"{itemCount} item{(itemCount == 1 ? "" : "s")}";
                RestoreSessionDetail.Text =
                    $"You had {what} loaded last time. Reopen them now?";

                RestoreSessionOverlay.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                // Never let the restore offer break startup — but swallowing a Load() failure
                // means the prompt simply never appears, which reads as the feature being broken.
                if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex);
            }
        }

        private void HideRestoreSessionOverlay()
        {
            RestoreSessionOverlay.Visibility = Visibility.Collapsed;
        }

        private void RestoreSessionRestore_Click(object sender, RoutedEventArgs e)
        {
            HideRestoreSessionOverlay();
            var roots = _pendingRestoreRoots?.ToArray() ?? Array.Empty<string>();
            var savedAudio = _pendingRestoreFiles ?? new List<string>();
            _pendingRestoreRoots = null;
            _pendingRestoreFiles = null;
            var reportRows = _pendingRestoreReportRows;
            _pendingRestoreReportRows = Array.Empty<AudioQualityChecker.Models.AudioFileInfo>();
            if (reportRows.Length > 0)
                ObserveUiTask(RestoreReportRowsAsync(reportRows), "Restore report results");
            if (roots.Length > 0 || savedAudio.Count > 0)
                ObserveUiTask(PrepareAndAnalyzeSourcesAsync(roots, showEmptyNotice: false, savedAudio), "Restore session audio");
        }

        private void RestoreSessionDismiss_Click(object sender, RoutedEventArgs e)
        {
            _pendingRestoreReportRows = Array.Empty<AudioQualityChecker.Models.AudioFileInfo>();
            _pendingRestoreRoots = null;
            _pendingRestoreFiles = null;
            HideRestoreSessionOverlay();
        }

        private void RestoreSessionBackdrop_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            _pendingRestoreReportRows = Array.Empty<AudioQualityChecker.Models.AudioFileInfo>();
            _pendingRestoreRoots = null;
            _pendingRestoreFiles = null;
            HideRestoreSessionOverlay();
        }

        // ═══════════════════════════════════════════
        //  Feature Configuration Overlay
        // ═══════════════════════════════════════════

        private void ShowFeatureConfigOverlay()
        {
            // Load saved toggle states into checkboxes
            FcChkSilence.IsChecked = ThemeManager.SilenceDetectionEnabled;
            FcChkFakeStereo.IsChecked = ThemeManager.FakeStereoDetectionEnabled;
            FcChkDR.IsChecked = ThemeManager.DynamicRangeEnabled;
            FcChkTruePeak.IsChecked = ThemeManager.TruePeakEnabled;
            FcChkLufs.IsChecked = ThemeManager.LufsEnabled;
            FcChkClipping.IsChecked = ThemeManager.ClippingDetectionEnabled;
            FcChkMqa.IsChecked = ThemeManager.MqaDetectionEnabled;
            FcChkBpm.IsChecked = ThemeManager.BpmDetectionEnabled;
            FcChkRipLog.IsChecked = ThemeManager.RipLogCheckEnabled;
            FcChkDefaultAi.IsChecked = ThemeManager.DefaultAiDetectionEnabled;
            FcChkExperimentalAi.IsChecked = ThemeManager.ExperimentalAiDetection;
            FcChkCosmic.IsChecked = ThemeManager.CosmicAiDetection;

            FeatureConfigOverlay.Visibility = Visibility.Visible;
            MainContent.Effect = new System.Windows.Media.Effects.BlurEffect { Radius = 6 };
        }

        private void HideFeatureConfigOverlay()
        {
            FeatureConfigOverlay.Visibility = Visibility.Collapsed;
            MainContent.Effect = null;
        }

        private void FeatureConfigSave_Click(object sender, RoutedEventArgs e)
        {
            // Persist core feature toggles
            ThemeManager.SilenceDetectionEnabled = FcChkSilence.IsChecked == true;
            AudioAnalyzer.EnableSilenceDetection = ThemeManager.SilenceDetectionEnabled;

            ThemeManager.FakeStereoDetectionEnabled = FcChkFakeStereo.IsChecked == true;
            AudioAnalyzer.EnableFakeStereoDetection = ThemeManager.FakeStereoDetectionEnabled;

            ThemeManager.DynamicRangeEnabled = FcChkDR.IsChecked == true;
            AudioAnalyzer.EnableDynamicRange = ThemeManager.DynamicRangeEnabled;

            ThemeManager.TruePeakEnabled = FcChkTruePeak.IsChecked == true;
            AudioAnalyzer.EnableTruePeak = ThemeManager.TruePeakEnabled;

            ThemeManager.LufsEnabled = FcChkLufs.IsChecked == true;
            AudioAnalyzer.EnableLufs = ThemeManager.LufsEnabled;

            ThemeManager.ClippingDetectionEnabled = FcChkClipping.IsChecked == true;
            AudioAnalyzer.EnableClippingDetection = ThemeManager.ClippingDetectionEnabled;

            ThemeManager.MqaDetectionEnabled = FcChkMqa.IsChecked == true;
            AudioAnalyzer.EnableMqaDetection = ThemeManager.MqaDetectionEnabled;

            ThemeManager.BpmDetectionEnabled = FcChkBpm.IsChecked == true;
            AudioAnalyzer.EnableBpmDetection = ThemeManager.BpmDetectionEnabled;

            // AI detection choices
            ThemeManager.DefaultAiDetectionEnabled = FcChkDefaultAi.IsChecked == true;
            AudioAnalyzer.EnableDefaultAiDetection = ThemeManager.DefaultAiDetectionEnabled;

            ThemeManager.ExperimentalAiDetection = FcChkExperimentalAi.IsChecked == true;
            AudioAnalyzer.EnableExperimentalAi = ThemeManager.ExperimentalAiDetection;

            // Persist CD Rip Checker (scan-time log check) opt-in
            ThemeManager.RipLogCheckEnabled = FcChkRipLog.IsChecked == true;

            bool wantsCosmic = FcChkCosmic.IsChecked == true;

            // Mark this version as configured
            string currentVersion = System.Reflection.Assembly.GetExecutingAssembly()
                .GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.0.0";
            ThemeManager.FeatureConfigVersion = currentVersion;
            ThemeManager.SyncHiddenColumnsWithAnalysisOptions();
            ThemeManager.SavePlayOptions();

            // Show/hide columns based on user choices
            ApplyColumnVisibility();

            HideFeatureConfigOverlay();

            // If COSMIC was just enabled and its upload explanation not yet accepted, show it first
            if (wantsCosmic && !ThemeManager.CosmicPrivacyAccepted)
            {
                ShowCosmicPrivacyOverlay();
                return;
            }

            ThemeManager.CosmicAiDetection = wantsCosmic;
            ThemeManager.SavePlayOptions();
        }

        private void FeatureConfigBackdrop_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            // Clicking outside does nothing — user must press Save
        }

        private void FcChkCosmic_Checked(object sender, RoutedEventArgs e)
        {
            // Checking COSMIC on the feature config screen shows its upload explanation first, if
            // it hasn't been accepted. Declining unchecks the box.
            if (!ThemeManager.CosmicPrivacyAccepted)
            {
                _cosmicPrivacyFromFeatureConfig = true;
                ShowCosmicPrivacyOverlay();
            }
        }

        // ═══════════════════════════════════════════
        //  COSMIC upload consent
        // ═══════════════════════════════════════════

        private void ShowCosmicPrivacyOverlay()
        {
            CosmicPrivacyOverlay.Visibility = Visibility.Visible;
            MainContent.Effect = new System.Windows.Media.Effects.BlurEffect { Radius = 6 };
        }

        private void HideCosmicPrivacyOverlay()
        {
            CosmicPrivacyOverlay.Visibility = Visibility.Collapsed;
            // Only clear blur if feature config overlay is NOT still showing
            if (FeatureConfigOverlay.Visibility != Visibility.Visible)
                MainContent.Effect = null;
        }

        private void CosmicPrivacyAccept_Click(object sender, RoutedEventArgs e)
        {
            ThemeManager.CosmicPrivacyAccepted = true;
            ThemeManager.CosmicAiDetection = true;
            ThemeManager.SavePlayOptions();
            HideCosmicPrivacyOverlay();
            _cosmicPrivacyFromFeatureConfig = false;

            if (!HasCosmicApiKey())
                ShowThemedNotice("COSMIC is on", "Add your COSMIC API key in Settings > Analysis > AI Detection to start checking files.");
        }

        private void CosmicPrivacyDecline_Click(object sender, RoutedEventArgs e)
        {
            ThemeManager.CosmicAiDetection = false;
            ThemeManager.SavePlayOptions();
            HideCosmicPrivacyOverlay();
            if (_cosmicPrivacyFromFeatureConfig)
            {
                FcChkCosmic.IsChecked = false;
                _cosmicPrivacyFromFeatureConfig = false;
            }
        }

        private void CosmicPrivacyBackdrop_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
            => CosmicPrivacyDecline_Click(sender, e);

        private static bool HasCosmicApiKey() =>
            !string.IsNullOrWhiteSpace(CredentialStore.Load().GetValueOrDefault(CosmicDetectionService.CredentialKey, ""));

        private void CosmicLink_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
        {
            OpenFeedbackLink(e.Uri.AbsoluteUri);
            e.Handled = true;
        }

        // ═══════════════════════════════════════════
        //  COSMIC batch confirmation
        // ═══════════════════════════════════════════

        /// <summary>
        /// Asks before a scan sends files to COSMIC, since each new submission spends a check or a
        /// credit. True means check them.
        /// </summary>
        private Task<bool> ShowCosmicBatchOverlayAsync(int fileCount)
        {
            // AnalyzeAndAddFiles is fire-and-forget from most call sites, so a second scan can
            // reach this while the first overlay is still up. Resolve the outgoing one as "skip" so
            // that batch still scans, just without COSMIC, instead of hanging forever.
            _cosmicBatchTcs?.TrySetResult(false);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _cosmicBatchTcs = tcs;
            CosmicBatchMessage.Text = fileCount == 1
                ? "1 file will be uploaded to COSMIC. This submission uses one check from your plan or one credit, including repeat recordings."
                : $"{fileCount:N0} files will be uploaded to COSMIC. Each submission uses one check from your plan or one credit, including repeat recordings.";
            CosmicBatchDontAsk.IsChecked = false;
            CosmicBatchOverlay.Visibility = Visibility.Visible;
            return tcs.Task;
        }

        private void HideCosmicBatchOverlay(bool result)
        {
            CosmicBatchOverlay.Visibility = Visibility.Collapsed;
            if (result && CosmicBatchDontAsk.IsChecked == true)
            {
                ThemeManager.CosmicSkipBatchConfirm = true;
                ThemeManager.SavePlayOptions();
            }
            var tcs = _cosmicBatchTcs;
            _cosmicBatchTcs = null;
            tcs?.TrySetResult(result);
        }

        private void CosmicBatchOk_Click(object sender, RoutedEventArgs e) => HideCosmicBatchOverlay(true);

        private void CosmicBatchSkip_Click(object sender, RoutedEventArgs e) => HideCosmicBatchOverlay(false);

        private void CosmicBatchBackdrop_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
            => HideCosmicBatchOverlay(false);

        // ═══════════════════════════════════════════
        //  Slow scan: skip the slower checks for one scan
        // ═══════════════════════════════════════════

        private TaskCompletionSource<bool>? _slowScanTcs;

        /// <summary>
        /// Asks whether to leave out the slower checks for a scan expected to run long. True means
        /// skip them for this scan; false means scan with everything.
        /// </summary>
        private Task<bool> ShowSlowScanOverlayAsync(int fileCount, ScanEstimate full, ScanEstimate reduced,
            IReadOnlyList<CheckCost> skippable)
        {
            // AnalyzeAndAddFiles is fire-and-forget from most call sites, so a second scan can reach this
            // while the first prompt is still up. Resolve the outgoing one as "scan with everything"
            // so that batch still starts instead of waiting forever.
            _slowScanTcs?.TrySetResult(false);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _slowScanTcs = tcs;
            string files = fileCount == 1 ? "1 file" : $"{fileCount:N0} files";
            SlowScanMessage.Text = $"{files} with your current checks should take {AnalysisCostTable.Describe(full.Duration)}. " +
                $"Without the slower checks it should take {AnalysisCostTable.Describe(reduced.Duration)}."
                + (full.IncludesUnmeasured ? " Local AI models add time that depends on what is installed." : "");
            SlowScanChecks.Text = "Slower checks that would be skipped: " + string.Join(", ",
                skippable.Select(check => $"{check.Label} ({AnalysisCostTable.TierLabel(check.Tier).ToLowerInvariant()})")) + ".";
            SlowScanDontAsk.IsChecked = false;
            SlowScanOverlay.Visibility = Visibility.Visible;
            return tcs.Task;
        }

        private void HideSlowScanOverlay(bool skipSlowChecks, bool rememberChoice)
        {
            SlowScanOverlay.Visibility = Visibility.Collapsed;
            if (rememberChoice && SlowScanDontAsk.IsChecked == true)
            {
                ThemeManager.SlowScanPromptEnabled = false;
                ThemeManager.SavePlayOptions();
            }
            var tcs = _slowScanTcs;
            _slowScanTcs = null;
            tcs?.TrySetResult(skipSlowChecks);
        }

        private void SlowScanSkip_Click(object sender, RoutedEventArgs e) => HideSlowScanOverlay(true, true);

        private void SlowScanFull_Click(object sender, RoutedEventArgs e) => HideSlowScanOverlay(false, true);

        private void SlowScanBackdrop_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
            => HideSlowScanOverlay(false, false);

        // ═══════════════════════════════════════════
        //  COSMIC announcement
        // ═══════════════════════════════════════════

        private static bool _cosmicSetupReminderShown;

        internal static bool ClaimCosmicSetupReminder(DateTime utcNow)
        {
            if (_cosmicSetupReminderShown || utcNow - ThemeManager.CosmicSetupReminderLastShownUtc < TimeSpan.FromHours(4))
                return false;
            _cosmicSetupReminderShown = true;
            ThemeManager.CosmicSetupReminderLastShownUtc = utcNow;
            ThemeManager.SavePlayOptions();
            return true;
        }

        private void MaybeShowCosmicSetupReminder()
        {
            if (!ClaimCosmicSetupReminder(DateTime.UtcNow)) return;
            ShowThemedNotice("COSMIC needs an API key",
                "COSMIC is on but has no API key, so this scan skips it. Add your key in Settings > Analysis > AI Detection.");
        }

        /// <summary>Shows the announcement once without stacking overlays.</summary>
        private void MaybeShowCosmicNotice()
        {
            if (ThemeManager.CosmicNoticeDismissed || !string.IsNullOrWhiteSpace(ThemeManager.CosmicNoticeShownVersion)) return;
            string version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version is { } v
                ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.0.0";
            if (_guidanceOpen || _fileShortcutOverlays.Any(overlay => overlay.IsVisible)) return;

            ThemeManager.CosmicNoticeShownVersion = version;
            ThemeManager.SavePlayOptions();
            ShowCosmicNotice();
        }

        /// <summary>Opens the announcement on demand (Settings' "About COSMIC").</summary>
        public void ShowCosmicNotice()
        {
            if (string.IsNullOrWhiteSpace(ThemeManager.CosmicNoticeShownVersion))
            {
                ThemeManager.CosmicNoticeShownVersion = typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
                ThemeManager.SavePlayOptions();
            }
            CosmicNoticeDontShow.IsChecked = ThemeManager.CosmicNoticeDismissed;
            CosmicNoticeDontShow.Visibility = Visibility.Collapsed;
            CosmicNoticeOverlay.Visibility = Visibility.Visible;
        }

        private void HideCosmicNotice()
        {
            CosmicNoticeOverlay.Visibility = Visibility.Collapsed;
            bool dismissed = CosmicNoticeDontShow.IsChecked == true;
            if (dismissed != ThemeManager.CosmicNoticeDismissed)
            {
                ThemeManager.CosmicNoticeDismissed = dismissed;
                ThemeManager.SavePlayOptions();
            }
        }

        private void CosmicNoticeVisit_Click(object sender, RoutedEventArgs e)
        {
            OpenFeedbackLink(CosmicDetectionService.SiteUrl);
            HideCosmicNotice();
        }

        private void CosmicNoticeSetUp_Click(object sender, RoutedEventArgs e)
        {
            HideCosmicNotice();
            OpenSettingsAtAiDetection();
        }

        private void CosmicNoticeClose_Click(object sender, RoutedEventArgs e) => HideCosmicNotice();

        private void CosmicNoticeBackdrop_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
            => HideCosmicNotice();

        // ═══════════════════════════════════════════
        //  Footer Support Link
        // ═══════════════════════════════════════════

        private void InitializeFooterSupport()
        {
            if (ThemeManager.FooterSupportDismissed)
                FooterSupportText.Visibility = Visibility.Collapsed;
        }

        private void FooterSupport_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://ko-fi.com/angelsoftware") { UseShellExecute = true });
            }
            catch { }
        }

        private void FooterSupport_Dismiss(object sender, RoutedEventArgs e)
        {
            FooterSupportText.Visibility = Visibility.Collapsed;
            ThemeManager.FooterSupportDismissed = true;
            ThemeManager.SetRegistryFlag("FooterSupportDismissed", true);
            ThemeManager.SavePlayOptions();
        }
    }
}
