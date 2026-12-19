using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private readonly CancellationTokenSource _updateServiceCancellation = new();
    private DispatcherTimer? _advisoryPollTimer, _advisoryIdleTimer;
    private AvailableUpdate? _availableSignedUpdate;
    private SafetyAdvisory[] _activeAdvisories = [];
    private Border? _safetyBanner;
    private TextBlock? _safetyBannerText;
    private DateTime _nextSignedReleaseCheck;
    private bool _refreshingUpdates;

    private void InitializeSignedUpdates()
    {
        UpdatePreferences.Initialize();
        AfterStartupGuidance(() => RefreshSignedUpdatesAsync().Observe("Update services"));
        _advisoryPollTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(1) };
        _advisoryPollTimer.Tick += (_, _) => RefreshSignedUpdatesAsync().Observe("Update services");
        _advisoryPollTimer.Start();
        var result = UpdateInstallation.TakeResult("gui");
        if (result is { Applied: false }) AfterStartupGuidance(() => MessageBox.Show(this, result.Message, "AudioAuditor update", MessageBoxButton.OK, MessageBoxImage.Information));
    }

    internal void UpdatePolicyChanged()
    {
        if (!UpdatePreferences.Read().Advisories) PresentSafetyAdvisories([]);
        if (!ThemeManager.CheckForUpdates) UpdateBanner.Visibility = Visibility.Collapsed;
        _nextSignedReleaseCheck = DateTime.MinValue;
        if (!_mainWindowClosed) RefreshSignedUpdatesAsync().Observe("Update preferences");
    }

    private async Task RefreshSignedUpdatesAsync()
    {
        if (_refreshingUpdates || _mainWindowClosed || ThemeManager.OfflineModeEnabled) return;
        _refreshingUpdates = true;
        try
        {
            var ct = _updateServiceCancellation.Token;
            bool checkRelease = ThemeManager.CheckForUpdates && DateTime.UtcNow >= _nextSignedReleaseCheck;
            var advisoryTask = UpdateCoordinator.AdvisoriesAsync("gui", UpdateCoordinator.CurrentVersion, ct);
            var releaseTask = checkRelease ? UpdateCoordinator.FindAsync("gui", Environment.ProcessPath!, ct) : Task.FromResult<AvailableUpdate?>(null);
            if (checkRelease) _nextSignedReleaseCheck = DateTime.UtcNow.AddHours(6);
            var advisories = await advisoryTask;
            if (_mainWindowClosed || ct.IsCancellationRequested || ThemeManager.OfflineModeEnabled) return;
            PresentSafetyAdvisories(advisories);
            if (checkRelease)
            {
                _availableSignedUpdate = await releaseTask;
                if (_mainWindowClosed || ct.IsCancellationRequested || !ThemeManager.CheckForUpdates || ThemeManager.OfflineModeEnabled) return;
                if (UpdateMetadata.VersionOf(UpdateChecker.LatestVersion) > UpdateMetadata.VersionOf(UpdateCoordinator.CurrentVersion))
                    PresentUpdateAnnouncement(UpdateChecker.LatestAnnouncement, UpdateChecker.LatestVersion!, UpdateCoordinator.CurrentVersion,
                        _availableSignedUpdate != null && UpdateInstallation.CanRunHelper);
                if (UpdatePreferences.Read().AutomaticUpdates && _availableSignedUpdate is { } available && UpdateInstallation.CanRunHelper)
                {
                    var staged = await UpdateCoordinator.StageAsync(available, "gui", Environment.ProcessPath!, ct: ct);
                    if (staged != null && !_mainWindowClosed) UpdateBannerSummary.Text = "A verified update is ready. It will be installed the next time AudioAuditor starts.";
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally { _refreshingUpdates = false; }
    }

    internal void PresentSafetyAdvisories(SafetyAdvisory[] advisories)
    {
        if (!UpdatePreferences.Read().Advisories) advisories = [];
        _activeAdvisories = advisories;
        if (_safetyBanner == null)
        {
            var layout = new DockPanel { LastChildFill = true };
            var details = UserGuideUi.Button(this, "Read safety notice"); details.Margin = new Thickness(12, 0, 0, 0);
            details.Click += (_, _) => ShowSafetyAdvisories(); DockPanel.SetDock(details, Dock.Right); layout.Children.Add(details);
            _safetyBannerText = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            _safetyBannerText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary"); layout.Children.Add(_safetyBannerText);
            _safetyBanner = new Border { Child = layout, BorderThickness = new Thickness(4, 0, 0, 1), BorderBrush = Brushes.DarkOrange,
                Padding = new Thickness(14, 10, 14, 10) };
            _safetyBanner.SetResourceReference(BackgroundProperty, "GlassFloatingBg");
            System.Windows.Automation.AutomationProperties.SetName(_safetyBanner, "Security and safety advisories");
            DockPanel.SetDock(_safetyBanner, Dock.Top); MainContent.Children.Insert(0, _safetyBanner);
        }
        _safetyBanner.Visibility = advisories.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _safetyBannerText!.Text = advisories.Length == 0 ? "" : "Security and safety notice: " + advisories[0].Title
            + (advisories.Length > 1 ? $" (+{advisories.Length - 1} more)" : "");
        _advisoryIdleTimer?.Stop();
        if (!advisories.Any(advisory => !UpdatePreferences.HasSeen(advisory, "gui"))) return;
        _advisoryIdleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _advisoryIdleTimer.Tick += (_, _) =>
        {
            if (_mainWindowClosed || !UpdatePreferences.Read().Advisories || ThemeManager.OfflineModeEnabled) { _advisoryIdleTimer.Stop(); return; }
            if (_isAnalyzing || _player.IsPlaying || _guidanceOpen || _startupGuidancePending || OwnedWindows.Cast<Window>().Any(window => window.IsVisible)
                || _fileShortcutOverlays.Any(window => window.IsVisible)) return;
            _advisoryIdleTimer.Stop(); ShowSafetyAdvisories();
        };
        _advisoryIdleTimer.Start();
    }

    private void ShowSafetyAdvisories()
    {
        if (_activeAdvisories.Length == 0 || !UpdatePreferences.Read().Advisories) return;
        var notices = _activeAdvisories;
        new SafetyAdvisoryWindow(this, notices).ShowDialog();
        UpdatePreferences.MarkSeen(notices, "gui");
    }

    private async Task InstallSignedUpdateAsync()
    {
        if (ThemeManager.OfflineModeEnabled) return;
        BtnUpdateDownloadInstall.IsEnabled = false; BtnUpdateOpenBrowser.IsEnabled = false;
        UpdateProgressPanel.Visibility = Visibility.Visible; UpdateProgressText.Visibility = Visibility.Visible;
        try
        {
            var update = _availableSignedUpdate ?? await UpdateCoordinator.FindAsync("gui", Environment.ProcessPath!, _updateServiceCancellation.Token, manual: true);
            if (update == null || !UpdateInstallation.CanRunHelper)
            { BtnUpdateDownloadInstall.Visibility = Visibility.Collapsed; UpdateProgressText.Text = "Update from the release page."; return; }
            UpdateProgressText.Text = "Downloading and verifying the signed update...";
            var progress = new Progress<double>(value =>
            {
                UpdateProgressBar.Width = UpdateProgressPanel.ActualWidth * value;
                UpdateProgressText.Text = $"Downloading... {value * 100:0}%";
            });
            var staged = await UpdateCoordinator.StageAsync(update, "gui", Environment.ProcessPath!, progress, _updateServiceCancellation.Token, manual: true);
            if (staged == null) { UpdateProgressText.Text = "The update could not be downloaded and verified. Try the release page."; return; }
            if (UpdateInstallation.TryStart(staged, true, Environment.GetCommandLineArgs().Skip(1).ToArray(), true, manual: true))
            { Application.Current.Shutdown(); return; }
            UpdateProgressText.Text = "The update could not start. Try the release page.";
        }
        finally { BtnUpdateDownloadInstall.IsEnabled = true; BtnUpdateOpenBrowser.IsEnabled = true; }
    }

    private void CloseSignedUpdateServices()
    {
        _advisoryPollTimer?.Stop(); _advisoryIdleTimer?.Stop(); _updateServiceCancellation.Cancel();
    }
}
