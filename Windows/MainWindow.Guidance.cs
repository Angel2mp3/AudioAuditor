using System.Windows;
using System.Windows.Threading;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private bool _guidanceOpen;
    private bool _startupGuidancePending = true;

    private readonly Queue<Action> _startupActions = new();

    private void AfterStartupGuidance(Action action)
    {
        if (_mainWindowClosed) return;
        _startupActions.Enqueue(action);
        DrainStartupActions();
    }

    private void DrainStartupActions()
    {
        if (_mainWindowClosed) { _startupActions.Clear(); return; }
        if (_startupGuidancePending || _guidanceOpen || _fileShortcutOverlays.Any(overlay => overlay.IsVisible)) return;
        while (_startupActions.TryDequeue(out var action))
        {
            action();
            if (_fileShortcutOverlays.Any(overlay => overlay.IsVisible)) break;
        }
    }

    private void InitializeGuidance(string currentVersion)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_mainWindowClosed) return;
            if (_fileShortcutOverlays.Any(overlay => overlay.IsVisible))
            {
                var retry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
                retry.Tick += (_, _) =>
                {
                    if (!_mainWindowClosed && _fileShortcutOverlays.Any(overlay => overlay.IsVisible)) return;
                    retry.Stop();
                    if (!_mainWindowClosed) InitializeGuidance(currentVersion);
                };
                retry.Start();
                return;
            }
            try
            {
                var mode = GuidanceState.Select(ThemeManager.FirstLaunchComplete,
                    GuidanceState.ReadRevision("OnboardingRevisionSeen"), GuidanceState.ReadRevision("WhatsNewRevisionSeen"));
                // One announcement per launch: after the guide, the COSMIC notice waits for the next start.
                if (mode != GuidanceMode.None) PresentGuidance(mode, currentVersion);
                else MaybeShowCosmicNotice();
            }
            catch (Exception ex) { if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex); }
            finally
            {
                _startupGuidancePending = false;
                DrainStartupActions();
            }
        }, DispatcherPriority.ContextIdle);
    }

    internal void PresentGuidance(GuidanceMode mode, string? currentVersion = null)
    {
        if (_guidanceOpen || _mainWindowClosed) return;
        _guidanceOpen = true;
        try
        {
            var dialog = new OnboardingWindow(mode) { Owner = this };
            bool finished = dialog.ShowDialog() == true;
            if (finished)
                ThemeManager.FlagHiResUpsamplingAsFake = AudioAnalyzer.FlagHiResUpsamplingAsFake = dialog.FlagHiResUpsamplingAsFake;
            if (finished && mode == GuidanceMode.FirstRun)
            {
                // Persist this choice before changing the remaining in-memory draft.
                ThemeManager.IntegrityVerificationEnabled = dialog.ScanChoices["Integrity"];
                foreach (var pair in dialog.ScanChoices.Where(pair => pair.Key is not ("Integrity" or "MDCT" or "Experimental AI")))
                    ThemeManager.SetAnalysisColumnEnabled(pair.Key, pair.Value);
                ThemeManager.MdctAlignmentCheckEnabled = AudioAnalyzer.EnableMdctAlignmentCheck = dialog.ScanChoices["MDCT"];
                ThemeManager.ExperimentalAiDetection = AudioAnalyzer.EnableExperimentalAi = dialog.ScanChoices["Experimental AI"];
                ThemeManager.OfflineModeEnabled = dialog.Offline;
                ThemeManager.StatsCollectionEnabled = dialog.Stats;
                ThemeManager.CrashLoggingEnabled = dialog.CrashLogging;
                if (dialog.CheckForUpdates != ThemeManager.CheckForUpdates)
                {
                    // Also clears the automatic-install preference when checks are turned off.
                    UpdatePreferences.SetChecks(dialog.CheckForUpdates);
                    ThemeManager.CheckForUpdates = dialog.CheckForUpdates;
                    UpdatePolicyChanged();
                }
                ThemeManager.SyncHiddenColumnsWithAnalysisOptions();
                ApplyColumnVisibility();
                UpdateOfflineBadge();
            }
            ThemeManager.FirstLaunchComplete = true;
            ThemeManager.SetRegistryFlag("FirstLaunchComplete", true);
            ThemeManager.WelcomeVersionSeen = currentVersion ?? typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
            ThemeManager.SavePlayOptions();
            GuidanceState.MarkSeen(mode);
            if (finished && dialog.StartTour) new GuidanceTourWindow(this).ShowDialog();
            if (dialog.RequestedSettingsCategory is { } category)
                Dispatcher.InvokeAsync(() => OpenSettings(tabIndex: null, category: category), DispatcherPriority.Loaded);
        }
        catch (Exception ex)
        {
            if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex);
            MessageBox.Show(this, "The guide could not finish saving its state. " + ex.Message,
                "AudioAuditor setup", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _guidanceOpen = false; }
    }
}
