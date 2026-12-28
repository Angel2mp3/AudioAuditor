using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using AudioQualityChecker.Services.Scrobbling;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace AudioQualityChecker
{
    public partial class SettingsWindow : Window
    {
        private bool _initializing = true;
        private string? _lastFmToken; // stored between auth steps
        private bool _apiKeysVisible = false; // hidden by default
        private string _realApiKey = "";
        private string _realApiSecret = "";
        private string _realLibreApiKey = "";
        private string _realLibreApiSecret = "";
        private bool _libreFmKeysVisible = false;
        private string? _libreFmToken;
        private bool _listenBrainzTokenVisible = false;
        private string _realListenBrainzUsername = "";
        private string _realListenBrainzToken = "";
        private bool _malojaKeyVisible = false;
        private string _realMalojaKey = "";
        private bool _suppressScrobbleTextEvents;
        private bool _discordIdVisible = false;
        private string _realDiscordAppId = "";
        private bool _acoustIdKeyVisible = false;
        private string _realAcoustIdKey = "";
        private DispatcherTimer? _crossfadePreviewTimer;
        private string? _customFontPath; // full path backing whatever custom-font display name sits in AppFontCombo
        private CustomThemeDefinition _customThemeEditorBase = CustomThemeDefinition.CreateDefault();

        /// <summary>When true, MainWindow should show the COSMIC upload explanation after Settings closes.</summary>
        public bool RequestPrivacyOnClose { get; private set; }

        /// <summary>When true, MainWindow should show the COSMIC announcement after Settings closes.</summary>
        public bool RequestCosmicNoticeOnClose { get; private set; }

        /// <summary>When true, MainWindow should show the AI config overlay after Settings closes.</summary>
        public bool RequestAiConfigOnClose { get; private set; }

        private bool _credentialErrorShown;

        private void CredentialSaveFailed(CredentialStore.Recovery? offer)
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.InvokeAsync(() =>
            {
                if (!IsVisible || _credentialErrorShown) return;
                _credentialErrorShown = true;
                if (offer != null)
                {
                    if (!ErrorDialog.Confirm("Recover credentials", CredentialStore.RecoveryPrompt, this)) return;
                    if (CredentialStore.TryRecover(offer))
                    {
                        ErrorDialog.Show("Credentials reset", "The encrypted backup was saved. Enter your credentials again.", this);
                        _credentialErrorShown = false;
                        return;
                    }
                }
                ErrorDialog.Show("Credentials could not be saved", CredentialStore.SaveError, this);
            });
        }

        public SettingsWindow()
        {
            InitializeComponent();
            WindowWorkArea.Attach(this, margin: 8);
            // 740 DIPs is taller than the work area on a small or high-DPI-scaled screen, and the
            // window doesn't resize. Every tab scrolls, so shrinking it to fit loses nothing.
            // Uses the primary work area; per-monitor bounds are needed if opened on a smaller second screen.
            Height = Math.Min(Height, SystemParameters.WorkArea.Height - 16);
            Width = Math.Min(Width, SystemParameters.WorkArea.Width - 16);
            AddHandler(System.Windows.Controls.Primitives.Thumb.DragCompletedEvent,
                new System.Windows.Controls.Primitives.DragCompletedEventHandler((_, _) =>
                { if (Owner is MainWindow main) main.FlushNpVisualPreviews(); }), true);
            WireCustomThemeEditorEvents();
            Loaded += (_, _) =>
            {
                CredentialStore.SaveFailed -= CredentialSaveFailed;
                CredentialStore.SaveFailed += CredentialSaveFailed;
            };
            Closed += (_, _) => CredentialStore.SaveFailed -= CredentialSaveFailed;
            Closed += (_, _) =>
            {
                if (Owner is MainWindow main) main.FlushNpVisualPreviews();
                ThemeManager.FlushPendingPlayOptions();
                _crossfadePreviewTimer?.Stop();
                _crossfadePreviewTimer = null;
            };

            // Populate theme combo
            foreach (var theme in ThemeManager.GetAvailableThemeNames())
                ThemeCombo.Items.Add(theme);
            ThemeCombo.SelectedItem = ThemeManager.CurrentTheme;

            // Populate font combo — built-in names, plus the current custom font's file name if set.
            // Filtered to what's actually installed: WPF silently falls back for a missing family,
            // so an unfiltered entry (e.g. Segoe UI Variable on Windows 10) would do nothing when picked.
            AppFontCombo.Items.Add(Path.IsPathRooted(ThemeManager.AppFontFamily) ? "Segoe UI" : ThemeManager.AppFontFamily);
            AppFontCombo.DropDownOpened += AppFontPicker_Opened;
            bool isCustomFont = Path.IsPathRooted(ThemeManager.AppFontFamily) && File.Exists(ThemeManager.AppFontFamily);
            if (isCustomFont)
            {
                _customFontPath = ThemeManager.AppFontFamily;
                AppFontCombo.Items.Add(Path.GetFileName(ThemeManager.AppFontFamily));
            }
            AppFontCombo.SelectedItem = isCustomFont
                ? Path.GetFileName(ThemeManager.AppFontFamily)
                : (AppFontCombo.Items.Contains(ThemeManager.AppFontFamily) ? ThemeManager.AppFontFamily : "Segoe UI");

            // Populate playbar theme combo
            foreach (var pt in ThemeManager.AvailablePlaybarThemes)
                PlaybarCombo.Items.Add(pt);
            PlaybarCombo.SelectedItem = ThemeManager.IsPlaybarFollowingTheme
                ? "Follow Theme"
                : ThemeManager.CurrentPlaybarTheme;

            foreach (PlaybarAnimationStyle style in Enum.GetValues(typeof(PlaybarAnimationStyle)))
            {
                MainPlaybarAnimationCombo.Items.Add(style);
                NpPlaybarAnimationCombo.Items.Add(style);
            }
            MainPlaybarAnimationCombo.SelectedItem = ThemeManager.MainPlaybarAnimationStyle;
            NpPlaybarAnimationCombo.SelectedItem = ThemeManager.NpPlaybarAnimationStyle;
            // "Color Drift" is intentionally NOT a mode — it's controlled by the ChkNpColorDriftGlow
            // toggle below, which can layer the drift glow under any effect.
            foreach (var mode in new[] { "Off", "Stars", "Rain", "Snow", "Leaves", "Underwater" })
                NpBackgroundAnimationCombo.Items.Add(mode);
            NpBackgroundAnimationCombo.SelectedItem =
                ThemeManager.NormalizeNpBackgroundAnimationMode(ThemeManager.NpBackgroundAnimationMode);
            ChkNpColorDriftGlow.IsChecked = ThemeManager.NpColorDriftBackgroundEnabled;
            ChkNpBackgroundUseAlbumColors.IsChecked = ThemeManager.NpBackgroundUseAlbumColors;
            ChkNpBackgroundCycle.IsChecked = ThemeManager.NpBackgroundCycleEnabled;
            NpBackgroundCycleSpeedSlider.Value = Math.Clamp(ThemeManager.NpBackgroundCycleSpeed, 0.25, 3.0);
            NpBackgroundCycleSpeedLabel.Text = $"{NpBackgroundCycleSpeedSlider.Value:0.0}x";
            ChkNpBackgroundCycleOnSongChange.IsChecked = ThemeManager.NpBackgroundCycleOnSongChange;
            NpStarDensitySlider.Value = ThemeManager.ClampNpStarDensity(ThemeManager.NpStarDensity);
            NpStarDensityLabel.Text = $"{NpStarDensitySlider.Value:0.0}x";
            ChkNpShootingStars.IsChecked = ThemeManager.NpShootingStarsEnabled;
            NpShootingStarDensitySlider.Value = ThemeManager.ClampNpShootingStarDensity(ThemeManager.NpShootingStarDensity);
            NpShootingStarDensityLabel.Text = $"{NpShootingStarDensitySlider.Value:0.0}x";
            NpRainIntensitySlider.Value = ThemeManager.ClampNpRainIntensity(ThemeManager.NpRainIntensity);
            NpRainIntensityLabel.Text = $"{NpRainIntensitySlider.Value:0.0}x";
            ChkNpRainLightning.IsChecked = ThemeManager.NpRainLightningEnabled;
            NpRainLightningSlider.Value = ThemeManager.ClampNpRainLightningAmount(ThemeManager.NpRainLightningAmount);
            NpRainLightningLabel.Text = $"{NpRainLightningSlider.Value:0.0}x";
            NpSnowDensitySlider.Value = ThemeManager.ClampNpSnowDensity(ThemeManager.NpSnowDensity);
            NpSnowDensityLabel.Text = $"{NpSnowDensitySlider.Value:0.0}x";
            NpSnowflakeSlider.Value = ThemeManager.ClampNpSnowflakeAmount(ThemeManager.NpSnowflakeAmount);
            NpSnowflakeLabel.Text = $"{NpSnowflakeSlider.Value:0.0}x";
            NpUnderwaterBubbleSlider.Value = ThemeManager.ClampNpUnderwaterBubbleDensity(ThemeManager.NpUnderwaterBubbleDensity);
            NpUnderwaterBubbleLabel.Text = $"{NpUnderwaterBubbleSlider.Value:0.0}x";
            NpUnderwaterCausticSlider.Value = ThemeManager.ClampNpUnderwaterCausticIntensity(ThemeManager.NpUnderwaterCausticIntensity);
            NpUnderwaterCausticLabel.Text = $"{NpUnderwaterCausticSlider.Value:0.0}x";
            ChkNpUnderwaterFish.IsChecked = ThemeManager.NpUnderwaterFishEnabled;
            ChkNpUnderwaterSeaweed.IsChecked = ThemeManager.NpUnderwaterSeaweedEnabled;
            NpAnimationSpeedSlider.Value =
                ThemeManager.ClampNpBackgroundAnimationSpeed(ThemeManager.NpBackgroundAnimationSpeed);
            NpAnimationSpeedLabel.Text = $"{NpAnimationSpeedSlider.Value:0.0}x";
            NpUpdateBgEffectRowsVisibility();

            // Populate visualizer theme combo
            foreach (var vt in ThemeManager.GetAvailableVisualizerThemeNames())
                VisualizerThemeCombo.Items.Add(vt);
            VisualizerThemeCombo.SelectedItem = ThemeManager.IsVisualizerFollowingPlaybar
                ? "Follow Playbar"
                : ThemeManager.CurrentVisualizerTheme;
            LoadCustomThemeEditor(ThemeManager.GetThemeDefinition(ThemeManager.CurrentTheme)
                ?? (CustomThemeDefinition.CreateDefault() with
                {
                    Name = $"{ThemeManager.CurrentTheme} Custom",
                    BaseTheme = ThemeManager.CurrentTheme
                }));

            // Set play option checkboxes from saved state
            ChkAutoPlay.IsChecked = ThemeManager.AutoPlayNext;
            ChkNormalization.IsChecked = ThemeManager.AudioNormalization;
            ChkCrossfade.IsChecked = ThemeManager.Crossfade;
            CrossfadeSlider.Value = ThemeManager.CrossfadeDuration;
            CrossfadeDurationLabel.Text = $"{ThemeManager.CrossfadeDuration}s";
            CrossfadeDurationBox.Text = ThemeManager.CrossfadeDuration.ToString();
            ChkCrossfadeOnManualSkip.IsChecked = ThemeManager.CrossfadeOnManualSkip;
            foreach (ComboBoxItem item in CrossfadeCurveCombo.Items)
                if (item.Tag?.ToString() == ThemeManager.CrossfadeCurve.ToString())
                    { CrossfadeCurveCombo.SelectedItem = item; break; }
            if (CrossfadeCurveCombo.SelectedItem == null) CrossfadeCurveCombo.SelectedIndex = 0;
            ChkGapless.IsChecked = ThemeManager.GaplessEnabled;
            ChkSpatialAudio.IsChecked = ThemeManager.SpatialAudioEnabled;
            SpatialStrengthCombo.SelectedIndex = Math.Clamp(ThemeManager.SpatialAudioStrength, 0, 2);
            // Rainbow mode is now driven by the "Rainbow Bars" playbar style

            // Visualizer cycle settings
            CycleSpeedSlider.Value = ThemeManager.VisualizerCycleSpeed;
            CycleSpeedLabel.Text = $"{ThemeManager.VisualizerCycleSpeed}s";
            LoadCycleStyleChecks();

            // Populate all 6 music service combos
            var serviceCombos = new[] { ServiceCombo0, ServiceCombo1, ServiceCombo2, ServiceCombo3, ServiceCombo4, ServiceCombo5 };
            for (int i = 0; i < 6; i++)
            {
                foreach (var svc in ThemeManager.AvailableMusicServices)
                    serviceCombos[i].Items.Add(svc);
                serviceCombos[i].SelectedItem = ThemeManager.MusicServiceSlots[i];
            }

            // Initialize service visibility checkboxes
            var visibleChecks = new[] { ChkServiceVisible0, ChkServiceVisible1, ChkServiceVisible2, ChkServiceVisible3, ChkServiceVisible4, ChkServiceVisible5 };
            for (int i = 0; i < 6; i++)
                visibleChecks[i].IsChecked = ThemeManager.MusicServiceSlotVisible[i];

            // Initialize main toolbar visibility checkboxes
            ChkShowWrappedButton.IsChecked = ThemeManager.ShowWrappedButton;
            ChkShowRefreshButton.IsChecked = ThemeManager.ShowRefreshButton;
            ChkShowMiniPlayerButton.IsChecked = ThemeManager.ShowMiniPlayerButton;
            ChkShowMusicServiceButtons.IsChecked = ThemeManager.ShowMusicServiceButtons;

            // Populate custom URL/icon fields
            var urlBoxes = new[] { CustomUrlBox0, CustomUrlBox1, CustomUrlBox2, CustomUrlBox3, CustomUrlBox4, CustomUrlBox5 };
            var iconBoxes = new[] { CustomIconBox0, CustomIconBox1, CustomIconBox2, CustomIconBox3, CustomIconBox4, CustomIconBox5 };
            for (int i = 0; i < 6; i++)
            {
                urlBoxes[i].Text = ThemeManager.CustomServiceUrls[i];
                iconBoxes[i].Text = ThemeManager.CustomServiceIcons[i];
            }

            // Show/hide custom panels
            UpdateCustomPanelVisibility();

            // Connection mode
            ChkOfflineMode.IsChecked = ThemeManager.OfflineModeEnabled;

            // Streaming region settings
            ComboStreamingRegion.SelectedItem = ThemeManager.StreamingRegion;

            // Discord RPC
            ChkDiscordRpc.IsChecked = ThemeManager.DiscordRpcEnabled;
            _realDiscordAppId = ThemeManager.DiscordRpcClientId;
            DiscordAppIdBox.Text = ThemeManager.DiscordRpcClientId;
            ChkDiscordShowElapsed.IsChecked = ThemeManager.DiscordRpcShowElapsed;

            // Discord display mode combo
            DiscordDisplayModeCombo.Items.Add("Track Details (Title + Artist)");
            DiscordDisplayModeCombo.Items.Add("File Name Only");
            DiscordDisplayModeCombo.SelectedIndex = ThemeManager.DiscordRpcDisplayMode switch
            {
                "FileName" => 1,
                _ => 0 // TrackDetails
            };

            // Hide Discord App ID by default
            ApplyDiscordIdVisibility();
            UpdateDiscordStatus();

            // Last.fm
            _realApiKey = ThemeManager.LastFmApiKey;
            _realApiSecret = ThemeManager.LastFmApiSecret;
            LastFmApiKeyBox.Text = ThemeManager.LastFmApiKey;
            LastFmApiSecretBox.Text = ThemeManager.LastFmApiSecret;
            UpdateLastFmStatus();

            // Libre.fm
            _realLibreApiKey = ThemeManager.LibreFmApiKey;
            _realLibreApiSecret = ThemeManager.LibreFmApiSecret;
            LibreFmApiKeyBox.Text = ThemeManager.LibreFmApiKey;
            LibreFmApiSecretBox.Text = ThemeManager.LibreFmApiSecret;
            ChkLibreFmEnabled.IsChecked = ThemeManager.LibreFmEnabled;
            UpdateLibreFmStatus();

            // ListenBrainz
            _realListenBrainzUsername = ThemeManager.ListenBrainzUsername;
            _realListenBrainzToken = ThemeManager.ListenBrainzUserToken;
            ListenBrainzUsernameBox.Text = ThemeManager.ListenBrainzUsername;
            ListenBrainzTokenBox.Text = ThemeManager.ListenBrainzUserToken;
            ChkListenBrainzEnabled.IsChecked = ThemeManager.ListenBrainzEnabled;
            UpdateListenBrainzStatus();

            // Maloja
            _realMalojaKey = ThemeManager.MalojaApiKey;
            MalojaServerBox.Text = ThemeManager.MalojaServerUrl;
            MalojaUsernameBox.Text = ThemeManager.MalojaUsername;
            MalojaKeyBox.Text = ThemeManager.MalojaApiKey;
            ChkMalojaEnabled.IsChecked = ThemeManager.MalojaEnabled;
            UpdateMalojaStatus();

            // Scrobble thresholds
            _suppressScrobbleTextEvents = true;
            ScrobbleAtPercentBox.Text = ThemeManager.ScrobbleAtPercent.ToString();
            ScrobbleAtSecondsBox.Text = ThemeManager.ScrobbleAtSeconds.ToString();
            MinScrobbleTrackSecondsBox.Text = ThemeManager.MinScrobbleTrackSeconds.ToString();
            ChkPauseScrobbling.IsChecked = ThemeManager.PauseScrobbling;
            ChkSystemMediaControls.IsChecked = ThemeManager.SystemMediaControlsEnabled;
            _suppressScrobbleTextEvents = false;

            // Hide API keys by default (use dot masking)
            ApplyApiKeyVisibility();
            ApplyLibreFmVisibility();
            ApplyListenBrainzVisibility();
            ApplyMalojaVisibility();

            // AcoustID
            _realAcoustIdKey = ThemeManager.AcoustIdApiKey;
            AcoustIdKeyBox.Text = ThemeManager.AcoustIdApiKey;
            ApplyAcoustIdKeyVisibility();

            // Export format
            var formats = new[] { "CSV (.csv)", "Text (.txt)", "PDF (.pdf)", "Excel (.xlsx)", "Word (.docx)" };
            foreach (var fmt in formats)
                ExportFormatCombo.Items.Add(fmt);
            string saved = ThemeManager.ExportFormat;
            ExportFormatCombo.SelectedIndex = saved switch
            {
                "csv" => 0,
                "txt" => 1,
                "pdf" => 2,
                "xlsx" => 3,
                "docx" => 4,
                _ => 0
            };

            // Performance / concurrency
            // Populate the combo list first; preset selection is resolved in a second pass
            // so that Auto (raw field == 0) wins over a numerically-matching preset.
            for (int ci = 0; ci < ThemeManager.ConcurrencyPresets.Length; ci++)
            {
                var (label, value) = ThemeManager.ConcurrencyPresets[ci];
                string display = value == 0
                    ? $"{label} — {ThemeManager.DefaultConcurrency} threads"
                    : label;
                ConcurrencyCombo.Items.Add(display);
            }
            int selectedConcurrencyIdx;
            if (ThemeManager.IsConcurrencyAuto)
            {
                selectedConcurrencyIdx = 0; // Auto preset is always index 0
            }
            else
            {
                int savedValue = ThemeManager.MaxConcurrency;
                int matchIdx = -1;
                for (int ci = 0; ci < ThemeManager.ConcurrencyPresets.Length; ci++)
                {
                    var (_, value) = ThemeManager.ConcurrencyPresets[ci];
                    if (value > 0 && value == savedValue) { matchIdx = ci; break; }
                }
                if (matchIdx >= 0)
                {
                    selectedConcurrencyIdx = matchIdx;
                }
                else
                {
                    selectedConcurrencyIdx = ThemeManager.ConcurrencyPresets.Length - 1; // Custom
                    CustomCpuPanel.Visibility = Visibility.Visible;
                    CustomCpuBox.Text = savedValue.ToString();
                }
            }
            ConcurrencyCombo.SelectedIndex = selectedConcurrencyIdx;
            ConcurrencyInfoText.Text = $"Your system has {Environment.ProcessorCount} logical processors. " +
                $"Presets scale dynamically to your hardware. Lower values reduce CPU spikes.";

            // Memory limit — same Auto-wins-over-numeric-match policy as concurrency above
            for (int mi = 0; mi < ThemeManager.MemoryPresets.Length; mi++)
            {
                var (label, valueMB) = ThemeManager.MemoryPresets[mi];
                string display = valueMB == 0
                    ? $"{label} — {ThemeManager.DefaultMemoryMB:N0} MB"
                    : label;
                MemoryLimitCombo.Items.Add(display);
            }
            int selectedMemoryIdx;
            if (ThemeManager.IsMemoryAuto)
            {
                selectedMemoryIdx = 0;
            }
            else
            {
                int savedValueMB = ThemeManager.MaxMemoryMB;
                int matchIdx = -1;
                for (int mi = 0; mi < ThemeManager.MemoryPresets.Length; mi++)
                {
                    var (_, valueMB) = ThemeManager.MemoryPresets[mi];
                    if (valueMB > 0 && valueMB == savedValueMB) { matchIdx = mi; break; }
                }
                if (matchIdx >= 0)
                {
                    selectedMemoryIdx = matchIdx;
                }
                else
                {
                    selectedMemoryIdx = ThemeManager.MemoryPresets.Length - 1; // Custom
                    CustomMemPanel.Visibility = Visibility.Visible;
                    CustomMemBox.Text = savedValueMB.ToString();
                }
            }
            MemoryLimitCombo.SelectedIndex = selectedMemoryIdx;
            MemoryInfoText.Text = $"Your system has {ThemeManager.TotalSystemMemoryMB:N0} MB total RAM. " +
                "Analysis requests a short memory cleanup at this threshold. Working set may exceed it.";

            // AI detection
            ChkDefaultAi.IsChecked = ThemeManager.DefaultAiDetectionEnabled;
            AiModeCombo.SelectedIndex = ThemeManager.DefaultAiDetectionMode switch
            {
                AiDetectionMode.Fast => 0,
                AiDetectionMode.Thorough => 2,
                _ => 1
            };
            AiDetectorPackStatusText.Text = "Checking local detector pack availability…";
            ChkOpenAiBatch.IsChecked = ThemeManager.OpenAiProvenanceBatchEnabled;
            ChkResembleWatermark.IsChecked = ThemeManager.ResembleWatermarkEnabled;
            var credentials = CredentialStore.Load();
            ResembleApiKeyBox.Password = credentials.GetValueOrDefault(ResembleWatermarkVerifier.CredentialKey, "");
            OpenAiApiKeyBox.Password = credentials.GetValueOrDefault(OpenAiProvenanceVerifier.CredentialKey, "");
            ChkExperimentalAi.IsChecked = ThemeManager.ExperimentalAiDetection;

            ChkSlowScanPrompt.IsChecked = ThemeManager.SlowScanPromptEnabled;
            CheckSpeedList.Text = string.Join("\n", new[] { CostTier.Quick, CostTier.Moderate, CostTier.Slow, CostTier.VerySlow, CostTier.Varies }
                .Select(tier => (tier, labels: AnalysisCostTable.All.Where(check => check.Tier == tier).Select(check => check.Label).ToArray()))
                .Where(group => group.labels.Length > 0)
                .Select(group => $"{AnalysisCostTable.TierLabel(group.tier)}: {string.Join(", ", group.labels)}"));

            // COSMIC AI detection
            ChkCosmicAi.IsChecked = ThemeManager.CosmicAiDetection;
            ChkCosmicAskEachScan.IsChecked = !ThemeManager.CosmicSkipBatchConfirm;
            CosmicApiKeyBox.Password = credentials.GetValueOrDefault(CosmicDetectionService.CredentialKey, "");
            UpdateCosmicKeyStatus();

            // Visualizer full-volume
            ChkVisualizerFullVolume.IsChecked = ThemeManager.VisualizerFullVolume;

            // Preload next track
            ChkPreloadNextTrack.IsChecked = ThemeManager.PreloadNextTrackEnabled;

            // ColorMatch scope
            ChkNpColorMatchBackgrounds.IsChecked = ThemeManager.NpColorMatchTargets.HasFlag(ColorMatchTarget.Backgrounds);
            ChkNpColorMatchButtons.IsChecked = ThemeManager.NpColorMatchTargets.HasFlag(ColorMatchTarget.ButtonsAndIcons);
            ChkNpColorMatchText.IsChecked = ThemeManager.NpColorMatchTargets.HasFlag(ColorMatchTarget.Text);
            ChkMainColorMatchBackgrounds.IsChecked = ThemeManager.MainColorMatchTargets.HasFlag(ColorMatchTarget.Backgrounds);
            ChkMainColorMatchButtons.IsChecked = ThemeManager.MainColorMatchTargets.HasFlag(ColorMatchTarget.ButtonsAndIcons);
            ChkMainColorMatchText.IsChecked = ThemeManager.MainColorMatchTargets.HasFlag(ColorMatchTarget.Text);
            ChkQueueColorMatch.IsChecked = ThemeManager.QueueColorMatchEnabled;
            ChkSettingsColorMatch.IsChecked = ThemeManager.SettingsColorMatchEnabled;

            // NP color cache
            ChkNpRememberManualColors.IsChecked = ThemeManager.NpRememberManualColorPicks;
            ChkNpAlbumBackdrop.IsChecked = ThemeManager.NpAlbumBackdropEnabled;
            UpdateNpColorCacheStatus();

            // NP "look up this song" services (independent of main-window slots)
            InitNpSearchServiceControls();

            // Reduce Motion (inverse of the legacy AnimationsEnabled flag)
            ChkReduceMotion.IsChecked = ThemeManager.ReduceMotion;
            ChkSmoothTransitions.IsChecked = ThemeManager.SmoothTransitionsEnabled;

            // Battery Saver + GPU acceleration
            InitPerformanceControls();

            // Scan cache
            ChkScanCache.IsChecked = ThemeManager.ScanCacheEnabled;
            ChkFocusNewFiles.IsChecked = ThemeManager.FocusNewlyAddedFilesEnabled;
            ChkRestoreLastSession.IsChecked = ThemeManager.RestoreLastSessionEnabled;
            UpdateCacheStatus();

            // Local stats collection
            ChkStatsCollection.IsChecked = ThemeManager.StatsCollectionEnabled;

            // Crash logging
            ChkCrashLogging.IsChecked = ThemeManager.CrashLoggingEnabled;
            UpdateCrashLogStatus();

            // Close to tray
            ChkCloseToTray.IsChecked = ThemeManager.CloseToTray;

            // Auto-update check
            ChkCheckForUpdates.IsChecked = ThemeManager.CheckForUpdates;

            // Analysis options
            ChkSilenceMinGap.IsChecked = ThemeManager.SilenceMinGapEnabled;
            TxtSilenceMinGapSec.Text = ThemeManager.SilenceMinGapSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            ChkSilenceSkipEdges.IsChecked = ThemeManager.SilenceSkipEdgesEnabled;
            TxtSilenceSkipEdgeSec.Text = ThemeManager.SilenceSkipEdgeSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            ChkAlwaysFullAnalysis.IsChecked = ThemeManager.AlwaysFullAnalysis;

            // Rename pattern
            switch (ThemeManager.RenamePatternIndex)
            {
                case 0: RbRenameFake.IsChecked = true; break;
                case 1: RbRenameStatusActual.IsChecked = true; break;
                case 2: RbRenameStatusBoth.IsChecked = true; break;
            }

            // Default folders
            TxtDefaultCopy.Text = ThemeManager.DefaultCopyFolder;
            TxtDefaultMove.Text = ThemeManager.DefaultMoveFolder;
            TxtDefaultPlaylist.Text = ThemeManager.DefaultPlaylistFolder;

            // Spectrogram rendering
            ChkSpectHiFi.IsChecked = ThemeManager.SpectrogramHiFiMode;
            SpectrogramLookOptions.FillColormaps(SpectColormapCombo, ThemeManager.SpectrogramColormap);
            SpectrogramLookOptions.FillWindows(SpectWindowCombo, ThemeManager.SpectrogramWindowFunction);

            // Version info
            string currentVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?";
            CurrentVersionText.Text = currentVersion;
            if (!string.IsNullOrEmpty(UpdateChecker.LatestVersion))
                LatestVersionText.Text = UpdateChecker.LatestVersion;
            else
                LatestVersionText.Text = "checking...";
            LoadLatestVersionAsync(currentVersion).Observe(nameof(LoadLatestVersionAsync));

            // Column visibility checkboxes — checked = visible/enabled
            ThemeManager.SyncHiddenColumnsWithAnalysisOptions();
            var hidden = ThemeManager.GetHiddenColumnSet();
            bool Visible(string header) => !hidden.Contains(ThemeManager.NormalizeColumnHeader(header));

            ColFavoriteCb.IsChecked = ThemeManager.ShowFavoritesColumn;
            ColStatusCb.IsChecked = Visible("Status");
            ColTitleCb.IsChecked = Visible("Title");
            ColArtistCb.IsChecked = Visible("Artist");
            ColFilenameCb.IsChecked = Visible("Filename");
            ColPathCb.IsChecked = Visible("Path");
            ColSampleRateCb.IsChecked = Visible("Sample Rate");
            ColBitsCb.IsChecked = Visible("Bits");
            ColChCb.IsChecked = Visible("Ch");
            ColDurationCb.IsChecked = Visible("Duration");
            ColSizeCb.IsChecked = Visible("Size");
            ColBitrateCb.IsChecked = Visible("Bitrate");
            ColActualBRCb.IsChecked = Visible("Detected BR");
            ColFormatCb.IsChecked = Visible("Format");
            ColMaxFreqCb.IsChecked = Visible("Max Freq");
            ColClippingCb.IsChecked = Visible("Clipping");
            ColBpmCb.IsChecked = Visible("BPM");
            ColReplayGainCb.IsChecked = Visible("Replay Gain");
            ColDRCb.IsChecked = Visible("DR");
            ColMqaCb.IsChecked = Visible("MQA");
            ColResolutionCb.IsChecked = Visible("Resolution");
            ColHdcdCb.IsChecked = Visible("HDCD");
            Col8DCb.IsChecked = Visible("8D");
            ColTrueHdCb.IsChecked = Visible("TrueHD");
            ConfigureImmersiveSettings();
            ColAiCb.IsChecked = Visible("AI");
            ColStereoCb.IsChecked = Visible("Fake Stereo");
            ColSilenceCb.IsChecked = Visible("Silence");
            ColDateModifiedCb.IsChecked = Visible("Date Modified");
            ColDateCreatedCb.IsChecked = Visible("Date Created");
            ColTruePeakCb.IsChecked = Visible("True Peak");
            ColLufsCb.IsChecked = Visible("LUFS");
            ColLraCb.IsChecked = Visible("LRA");
            ColPlrCb.IsChecked = Visible("PLR");
            ColRipLogCb.IsChecked = Visible("Rip Log");

            // Hz cutoff allow (F13)
            ChkFreqCutoffAllow.IsChecked = ThemeManager.FrequencyCutoffAllowEnabled;
            ChkFlagHiResUpsampling.IsChecked = ThemeManager.FlagHiResUpsamplingAsFake;
            ChkMdctAlignment.IsChecked = ThemeManager.MdctAlignmentCheckEnabled;
            TxtFreqCutoffHz.Text = ThemeManager.FrequencyCutoffAllowHz.ToString();

            // Restore last active tab
            BuildSettingsCategories();
            Loaded += (_, _) => RequestDetectorPackStatus();

            _initializing = false;

            UpdateSpectrogramCacheStatus();
            UpdateFavoritesStatus();
        }

        /// <summary>
        /// Tints this window with the Now Playing ColorMatch palette instead of the app theme.
        /// Called by MainWindow right after construction when Settings is opened while the NP
        /// screen is showing with ColorMatch on, so Settings visually matches that screen.
        /// The brushes are written into this window's own resource scope, overriding the
        /// app-level theme tokens the controls bind to via DynamicResource.
        /// </summary>
        public void ApplyColorMatchTint(IReadOnlyDictionary<string, Brush> brushes)
        {
            if (brushes == null) return;
            foreach (var kvp in brushes)
            {
                // The NP scoped palette makes floating-surface *fills* slightly translucent
                // (nice for popups layered over the Now Playing screen). But this Settings
                // window is a top-level AllowsTransparency window whose root Border IS that
                // fill — a translucent fill there shows the desktop through the window. Force
                // background fills fully opaque here while leaving borders, and the source
                // palette the NP popups share, untouched.
                Resources[kvp.Key] = kvp.Key.EndsWith("Bg", StringComparison.Ordinal)
                    ? MakeOpaque(kvp.Value)
                    : kvp.Value;
            }
        }

        /// <summary>Returns a fully-opaque copy of a translucent solid brush; passes anything else through.</summary>
        private static Brush MakeOpaque(Brush brush)
        {
            if (brush is SolidColorBrush scb && scb.Color.A < 255)
            {
                var c = scb.Color;
                var opaque = new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B));
                opaque.Freeze();
                return opaque;
            }
            return brush;
        }

        private void UpdateCustomPanelVisibility()
        {
            var combos = new[] { ServiceCombo0, ServiceCombo1, ServiceCombo2, ServiceCombo3, ServiceCombo4, ServiceCombo5 };
            var panels = new[] { CustomPanel0, CustomPanel1, CustomPanel2, CustomPanel3, CustomPanel4, CustomPanel5 };
            for (int i = 0; i < 6; i++)
            {
                panels[i].Visibility = (combos[i].SelectedItem as string) == "Custom..."
                    ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        // Drag the window from anywhere on its surface, except when the click lands on an
        // interactive control (so buttons, tabs, sliders, combo boxes, text fields, list items
        // still work normally). Large containers (TabControl body, ScrollViewers, panels) are NOT
        // treated as interactive, so their empty areas remain draggable.
        private void Window_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            if (IsInteractiveOriginalSource(e.OriginalSource as DependencyObject)) return;
            this.SafeDragMove();
        }

        private static bool IsInteractiveOriginalSource(DependencyObject? src)
        {
            while (src != null)
            {
                switch (src)
                {
                    case System.Windows.Controls.Primitives.ButtonBase:       // Button, CheckBox, RadioButton, RepeatButton, ToggleButton
                    case System.Windows.Controls.Primitives.RangeBase:        // Slider, ScrollBar, ProgressBar
                    case System.Windows.Controls.Primitives.TextBoxBase:      // TextBox, RichTextBox
                    case System.Windows.Controls.PasswordBox:
                    case System.Windows.Controls.ComboBox:
                    case System.Windows.Controls.ListBox:
                    case System.Windows.Controls.ListBoxItem:
                    case System.Windows.Controls.TabItem:
                    case System.Windows.Controls.Primitives.Thumb:
                    case System.Windows.Documents.Hyperlink:
                        return true;
                }
                src = UiTree.GetParent(src);
            }
            return false;
        }

        private void AppFontCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing || _fontPickerSyncing) return;
            if (AppFontCombo.SelectedItem is not string selected) return;
            bool isCustomEntry = _customFontPath != null && selected == Path.GetFileName(_customFontPath);
            try { ThemeManager.ApplyFont(isCustomEntry ? _customFontPath! : selected); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.IO.FileFormatException)
            {
                _fontPickerSyncing = true;
                try
                {
                    string previous = ThemeManager.AppFontFamily;
                    _customFontPath = Path.IsPathRooted(previous) ? previous : null;
                    AppFontCombo.SelectedItem = AppFontCombo.Items.Cast<string>()
                        .FirstOrDefault(name => name == previous || name == Path.GetFileName(previous));
                }
                finally { _fontPickerSyncing = false; }
                ErrorDialog.ShowWarning("Unable to change font", "The selected font could not be loaded. Choose an installed font or a valid TTF or OTF file.", this);
            }
        }

        private void BrowseCustomFont_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Filter = "Font files (*.ttf;*.otf)|*.ttf;*.otf",
                Title = "Choose a font file"
            };
            if (dlg.ShowDialog(this) != true) return;

            _customFontPath = dlg.FileName;
            string displayName = Path.GetFileName(dlg.FileName);
            if (!AppFontCombo.Items.Contains(displayName))
                AppFontCombo.Items.Add(displayName);
            AppFontCombo.SelectedItem = displayName; // triggers AppFontCombo_SelectionChanged -> ApplyFont
        }

        private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            if (ThemeCombo.SelectedItem is string theme)
            {
                SeasonalTheme.ClearAutoApplied();
                UiMotion.CrossfadeThemeChange(() => ThemeManager.ApplyTheme(theme));
                LoadCustomThemeEditor(ThemeManager.GetThemeDefinition(theme)
                    ?? (CreateThemeFromEditor() with { Name = $"{theme} Custom", BaseTheme = theme }));
            }
        }

        private void RefreshThemeCombos(string selectedTheme)
        {
            var wasInitializing = _initializing;
            _initializing = true;

            ThemeCombo.Items.Clear();
            foreach (var theme in ThemeManager.GetAvailableThemeNames())
                ThemeCombo.Items.Add(theme);
            ThemeCombo.SelectedItem = ThemeCombo.Items.Contains(selectedTheme) ? selectedTheme : "Blurple";

            VisualizerThemeCombo.Items.Clear();
            foreach (var theme in ThemeManager.GetAvailableVisualizerThemeNames())
                VisualizerThemeCombo.Items.Add(theme);
            VisualizerThemeCombo.SelectedItem = ThemeManager.IsVisualizerFollowingPlaybar
                ? "Follow Playbar"
                : ThemeManager.CurrentVisualizerTheme;

            _initializing = wasInitializing;
        }

        private void PlaybarCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            if (PlaybarCombo.SelectedItem is string playbarTheme)
            {
                ThemeManager.SetPlaybarTheme(playbarTheme);
                ThemeManager.SavePlayOptions();
            }
        }

        private void MainPlaybarAnimationCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            if (MainPlaybarAnimationCombo.SelectedItem is PlaybarAnimationStyle style)
            {
                ThemeManager.MainPlaybarAnimationStyle = style;
                ThemeManager.SavePlayOptions();
            }
        }

        private void NpPlaybarAnimationCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            if (NpPlaybarAnimationCombo.SelectedItem is PlaybarAnimationStyle style)
            {
                ThemeManager.NpPlaybarAnimationStyle = style;
                ThemeManager.SavePlayOptions();
            }
        }

        private void VisualizerThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            if (VisualizerThemeCombo.SelectedItem is string vizTheme)
            {
                ThemeManager.SetVisualizerTheme(vizTheme);
            }
        }

        private void PlayOption_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;

            ThemeManager.AutoPlayNext = ChkAutoPlay.IsChecked == true;
            ThemeManager.AudioNormalization = ChkNormalization.IsChecked == true;
            ThemeManager.Crossfade = ChkCrossfade.IsChecked == true;
            ThemeManager.GaplessEnabled = ChkGapless.IsChecked == true;

            // Mutual exclusivity: enabling one disables the other
            if (sender == ChkGapless && ThemeManager.GaplessEnabled && ThemeManager.Crossfade)
            {
                ThemeManager.Crossfade = false;
                ChkCrossfade.IsChecked = false;
            }
            else if (sender == ChkCrossfade && ThemeManager.Crossfade && ThemeManager.GaplessEnabled)
            {
                ThemeManager.GaplessEnabled = false;
                ChkGapless.IsChecked = false;
            }

            ThemeManager.SpatialAudioEnabled = ChkSpatialAudio.IsChecked == true;
            ThemeManager.CheckForUpdates = ChkCheckForUpdates.IsChecked == true;
            ThemeManager.SavePlayOptions();
        }

        private void SpatialStrength_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing || SpatialStrengthCombo.SelectedIndex < 0) return;
            ThemeManager.SpatialAudioStrength = SpatialStrengthCombo.SelectedIndex;
            ThemeManager.SavePlayOptions();
            (Application.Current.MainWindow as MainWindow)?.ApplySpatialAudioSettings();
        }

        private void CrossfadeSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_initializing) return;
            int val = (int)Math.Round(CrossfadeSlider.Value);
            CrossfadeDurationLabel.Text = $"{val}s";
            CrossfadeDurationBox.Text = val.ToString();
            ThemeManager.CrossfadeDuration = val;
            ThemeManager.SavePlayOptionsDebounced();
        }

        private void CrossfadeDurationBox_LostFocus(object sender, RoutedEventArgs e) =>
            ApplyCrossfadeDurationBox();

        private void CrossfadeDurationBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            ApplyCrossfadeDurationBox();
            Keyboard.ClearFocus();
            e.Handled = true;
        }

        private void ApplyCrossfadeDurationBox()
        {
            if (_initializing) return;

            if (!int.TryParse(CrossfadeDurationBox.Text, out var val))
                val = ThemeManager.CrossfadeDuration;

            val = Math.Clamp(val, 1, 30);
            CrossfadeSlider.Value = val;
            CrossfadeDurationBox.Text = val.ToString();
            CrossfadeDurationLabel.Text = $"{val}s";
            ThemeManager.CrossfadeDuration = val;
            ThemeManager.SavePlayOptions();
        }

        private void CrossfadeCurve_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            if (CrossfadeCurveCombo.SelectedItem is ComboBoxItem item
                && Enum.TryParse<CrossfadeType>(item.Tag?.ToString(), out var curve))
            {
                ThemeManager.CrossfadeCurve = curve;
                ThemeManager.SavePlayOptions();
                DrawCrossfadePreview();
            }
        }

        private void CrossfadeManualSkip_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.CrossfadeOnManualSkip = ChkCrossfadeOnManualSkip.IsChecked == true;
            ThemeManager.SavePlayOptions();
        }

        // ═══════════════════════════════════════════
        //  Crossfade Curve Preview
        // ═══════════════════════════════════════════

        private void CrossfadeCurveCanvas_Loaded(object sender, RoutedEventArgs e) => DrawCrossfadePreview();

        private void DrawCrossfadePreview()
        {
            if (_initializing) return;

            double w = CrossfadeCurveCanvas.ActualWidth;
            double h = CrossfadeCurveCanvas.ActualHeight;
            if (w <= 0 || h <= 0) return;

            const int steps = 60;
            var fadeOutPoints = new PointCollection(steps);
            var fadeInPoints = new PointCollection(steps);
            var curve = ThemeManager.CrossfadeCurve;

            for (int i = 0; i < steps; i++)
            {
                float t = i / (float)(steps - 1);
                float outAmp = AudioPlayer.CrossfadeCurveFadeOut(t, curve);
                float inAmp = AudioPlayer.CrossfadeCurveFadeIn(t, curve);

                double x = w * t;
                fadeOutPoints.Add(new Point(x, h * (1.0 - outAmp)));
                fadeInPoints.Add(new Point(x, h * (1.0 - inAmp)));
            }

            CrossfadeFadeOutLine.Points = fadeOutPoints;
            CrossfadeFadeInLine.Points = fadeInPoints;
        }

        private void AnimateCrossfade_Click(object sender, RoutedEventArgs e)
        {
            if (_crossfadePreviewTimer != null)
            {
                _crossfadePreviewTimer.Stop();
                _crossfadePreviewTimer = null;
                CrossfadePlayhead.Visibility = Visibility.Collapsed;
                BtnAnimateCrossfade.Content = "Animate Preview";
                return;
            }

            DrawCrossfadePreview();
            BtnAnimateCrossfade.Content = "Stop Animation";
            CrossfadePlayhead.Visibility = Visibility.Visible;
            int previewStep = 0;
            const int totalSteps = 60;
            var curve = ThemeManager.CrossfadeCurve;

            _crossfadePreviewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            _crossfadePreviewTimer.Tick += (_, _) =>
            {
                if (previewStep >= totalSteps)
                {
                    _crossfadePreviewTimer?.Stop();
                    _crossfadePreviewTimer = null;
                    CrossfadePlayhead.Visibility = Visibility.Collapsed;
                    BtnAnimateCrossfade.Content = "Animate Preview";
                    return;
                }

                float t = previewStep / (float)(totalSteps - 1);
                float outAmp = AudioPlayer.CrossfadeCurveFadeOut(t, curve);
                float inAmp = AudioPlayer.CrossfadeCurveFadeIn(t, curve);

                double w = CrossfadeCurveCanvas.ActualWidth;
                double h = CrossfadeCurveCanvas.ActualHeight;
                if (w > 0 && h > 0)
                {
                    double x = w * t;
                    double yOut = h * (1.0 - outAmp);
                    double yIn = h * (1.0 - inAmp);
                    Canvas.SetLeft(CrossfadePlayhead, x - 4);
                    Canvas.SetTop(CrossfadePlayhead, (yOut + yIn) / 2 - 4);
                }
                previewStep++;
            };
            _crossfadePreviewTimer.Start();
        }

        private void CycleSpeedSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_initializing) return;
            int val = (int)CycleSpeedSlider.Value;
            CycleSpeedLabel.Text = $"{val}s";
            ThemeManager.VisualizerCycleSpeed = val;
            ThemeManager.SavePlayOptionsDebounced();
        }

        private void CycleStyleCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            SaveCycleStyleChecks();
        }

        private void LoadCycleStyleChecks()
        {
            var list = ThemeManager.VisualizerCycleList;
            if (string.IsNullOrWhiteSpace(list))
            {
                // All checked by default
                ChkCycleBars.IsChecked = true;
                ChkCycleMirror.IsChecked = true;
                ChkCycleParticles.IsChecked = true;
                ChkCycleCircles.IsChecked = true;
                ChkCycleScope.IsChecked = true;
                ChkCycleVU.IsChecked = true;
                return;
            }

            var indices = new HashSet<int>();
            foreach (var part in list.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(part.Trim(), out int idx))
                    indices.Add(idx);
            }

            ChkCycleBars.IsChecked = indices.Contains(0);
            ChkCycleMirror.IsChecked = indices.Contains(1);
            ChkCycleParticles.IsChecked = indices.Contains(2);
            ChkCycleCircles.IsChecked = indices.Contains(3);
            ChkCycleScope.IsChecked = indices.Contains(4);
            ChkCycleVU.IsChecked = indices.Contains(5);
        }

        private void SaveCycleStyleChecks()
        {
            var selected = new List<int>();
            if (ChkCycleBars.IsChecked == true) selected.Add(0);
            if (ChkCycleMirror.IsChecked == true) selected.Add(1);
            if (ChkCycleParticles.IsChecked == true) selected.Add(2);
            if (ChkCycleCircles.IsChecked == true) selected.Add(3);
            if (ChkCycleScope.IsChecked == true) selected.Add(4);
            if (ChkCycleVU.IsChecked == true) selected.Add(5);

            ThemeManager.VisualizerCycleList = string.Join(",", selected);
            ThemeManager.SavePlayOptions();
        }

        private void ServiceCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;

            var combos = new[] { ServiceCombo0, ServiceCombo1, ServiceCombo2, ServiceCombo3, ServiceCombo4, ServiceCombo5 };
            for (int i = 0; i < 6; i++)
            {
                if (combos[i].SelectedItem is string svc)
                    ThemeManager.MusicServiceSlots[i] = svc;
            }

            UpdateCustomPanelVisibility();
            ThemeManager.SavePlayOptions();
        }

        private void ServiceVisible_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            var checks = new[] { ChkServiceVisible0, ChkServiceVisible1, ChkServiceVisible2, ChkServiceVisible3, ChkServiceVisible4, ChkServiceVisible5 };
            for (int i = 0; i < 6; i++)
                ThemeManager.MusicServiceSlotVisible[i] = checks[i].IsChecked == true;
            ThemeManager.SavePlayOptions();
        }

        private void ShowWrappedButton_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.ShowWrappedButton = ChkShowWrappedButton.IsChecked == true;
            ThemeManager.SavePlayOptions();
            (Owner as MainWindow)?.ApplyToolbarButtonVisibility();
        }

        private void ShowRefreshButton_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.ShowRefreshButton = ChkShowRefreshButton.IsChecked == true;
            ThemeManager.SavePlayOptions();
            (Owner as MainWindow)?.ApplyToolbarButtonVisibility();
        }

        private void ShowMiniPlayerButton_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.ShowMiniPlayerButton = ChkShowMiniPlayerButton.IsChecked == true;
            ThemeManager.SavePlayOptions();
            (Owner as MainWindow)?.ApplyToolbarButtonVisibility();
        }

        private void ShowMusicServiceButtons_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.ShowMusicServiceButtons = ChkShowMusicServiceButtons.IsChecked == true;
            ThemeManager.SavePlayOptions();
            (Owner as MainWindow)?.ApplyToolbarButtonVisibility();
        }

        private void CustomUrl_Changed(object sender, TextChangedEventArgs e)
        {
            if (_initializing) return;

            if (sender is TextBox tb && tb.Tag is string tagStr && int.TryParse(tagStr, out int idx) && idx >= 0 && idx < 6)
            {
                ThemeManager.CustomServiceUrls[idx] = tb.Text;
                ThemeManager.SavePlayOptions();
            }
        }

        private void OfflineMode_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            bool wantsOffline = ChkOfflineMode.IsChecked == true;
            if (wantsOffline == ThemeManager.OfflineModeEnabled) return;

            string msg = wantsOffline
                ? "Offline mode disables internet-dependent features such as lyrics fetching, update checks, COSMIC and other online AI checks, Last.fm scrobbling, lyric translation, and Discord Rich Presence album art.\n\nNearly all other features — including local audio analysis, BPM detection, spectrogram generation, playback, metadata editing, and file management — work completely offline without any connection.\n\nEnable offline mode?"
                : "Online mode allows AudioAuditor to use internet-connected features including lyrics lookup, update checks, AI detection, Last.fm scrobbling, lyric translation, and Discord Rich Presence album art.\n\nEnable online mode?";
            string title = wantsOffline ? "Enable Offline Mode" : "Enable Online Mode";

            if (ErrorDialog.Confirm(title, msg, this))
            {
                ThemeManager.OfflineModeEnabled = wantsOffline;
                ThemeManager.SavePlayOptions();
                // Notify main window to update the badge
                if (Owner is MainWindow mw)
                    mw.Dispatcher.InvokeAsync(() => mw.UpdateOfflineBadge());
            }
            else
            {
                ChkOfflineMode.IsChecked = ThemeManager.OfflineModeEnabled; // revert
            }
        }

        private void StreamingRegion_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            if (ComboStreamingRegion.SelectedItem is string region)
                ThemeManager.StreamingRegion = region;
            ThemeManager.SavePlayOptions();
        }

        private void BrowseIcon_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string tagStr) return;
            if (!int.TryParse(tagStr, out int idx) || idx < 0 || idx >= 6) return;

            var dialog = new OpenFileDialog
            {
                Title = "Select Icon Image",
                Filter = "Image Files|*.png;*.jpg;*.jpeg;*.ico;*.bmp|All Files|*.*"
            };

            if (dialog.ShowDialog() == true)
            {
                var iconBoxes = new[] { CustomIconBox0, CustomIconBox1, CustomIconBox2, CustomIconBox3, CustomIconBox4, CustomIconBox5 };
                iconBoxes[idx].Text = dialog.FileName;
                ThemeManager.CustomServiceIcons[idx] = dialog.FileName;
                ThemeManager.SavePlayOptions();
            }
        }

        private bool _syncingLoudnessColumns;

        /// <summary>
        /// LRA is measured by the LUFS check and PLR needs both LUFS and True Peak, so a column
        /// without its checks would stay "-". Showing one turns its checks on; turning a check off
        /// hides what depends on it.
        /// </summary>
        private void SyncLoudnessColumnDependencies(object sender)
        {
            _syncingLoudnessColumns = true;
            try
            {
                if (sender == ColLraCb && ColLraCb.IsChecked == true) ColLufsCb.IsChecked = true;
                if (sender == ColPlrCb && ColPlrCb.IsChecked == true) ColLufsCb.IsChecked = ColTruePeakCb.IsChecked = true;
                if (sender == ColLufsCb && ColLufsCb.IsChecked != true) ColLraCb.IsChecked = ColPlrCb.IsChecked = false;
                if (sender == ColTruePeakCb && ColTruePeakCb.IsChecked != true) ColPlrCb.IsChecked = false;
            }
            finally { _syncingLoudnessColumns = false; }
        }

        private void ColumnVisibility_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing || _syncingLoudnessColumns) return;
            SyncLoudnessColumnDependencies(sender);

            // Track analysis features that flip OFF→ON so we can backfill just that column for
            // already-loaded rows (instead of forcing the user to clear + re-add everything).
            var newlyEnabled = new List<string>();
            void SetFeature(string header, bool nowEnabled)
            {
                bool wasEnabled = ThemeManager.IsAnalysisColumnEnabled(header);
                ThemeManager.SetAnalysisColumnEnabled(header, nowEnabled);
                if (header == "8D" && nowEnabled && !wasEnabled) RevealSurroundForEightD();
                if (nowEnabled && !wasEnabled) newlyEnabled.Add(header);
            }

            SetFeature("Clipping", ColClippingCb.IsChecked == true);
            SetFeature("BPM", ColBpmCb.IsChecked == true);
            SetFeature("DR", ColDRCb.IsChecked == true);
            SetFeature("MQA", ColMqaCb.IsChecked == true);
            SetFeature("Resolution", ColResolutionCb.IsChecked == true);
            SetFeature("HDCD", ColHdcdCb.IsChecked == true);
            SetFeature("8D", Col8DCb.IsChecked == true);
            SetFeature("AI", ColAiCb.IsChecked == true);
            SetFeature("Fake Stereo", ColStereoCb.IsChecked == true);
            SetFeature("Silence", ColSilenceCb.IsChecked == true);
            SetFeature("True Peak", ColTruePeakCb.IsChecked == true);
            SetFeature("LUFS", ColLufsCb.IsChecked == true);
            SetFeature("Rip Log", ColRipLogCb.IsChecked == true);
            ChkDefaultAi.IsChecked = ThemeManager.DefaultAiDetectionEnabled;

            // Build comma-separated list of hidden column headers
            var hidden = new List<string>();
            void Check(CheckBox cb, string header)
            {
                if (cb.IsChecked != true)
                    hidden.Add(ThemeManager.NormalizeColumnHeader(header));
            }

            // Flagless default-hidden columns (★, Date Created) are driven by explicit, persisted
            // preferences so they survive every default re-application (theme/playbar changes,
            // the usable-set fallback, version migrations). Check() keeps the raw string
            // consistent; SetColumnUserShown() is what actually makes the choice stick.
            ThemeManager.SetColumnUserShown("★", ColFavoriteCb.IsChecked == true);
            ThemeManager.SetColumnUserShown("Date Created", ColDateCreatedCb.IsChecked == true);
            ThemeManager.SetColumnUserShown("LRA", ColLraCb.IsChecked == true);
            ThemeManager.SetColumnUserShown("PLR", ColPlrCb.IsChecked == true);
            Check(ColFavoriteCb, "★");
            Check(ColStatusCb, "Status");
            Check(ColTitleCb, "Title");
            Check(ColArtistCb, "Artist");
            Check(ColFilenameCb, "Filename");
            Check(ColPathCb, "Path");
            Check(ColSampleRateCb, "Sample Rate");
            Check(ColBitsCb, "Bits");
            Check(ColChCb, "Ch");
            Check(ColDurationCb, "Duration");
            Check(ColSizeCb, "Size");
            Check(ColBitrateCb, "Bitrate");
            Check(ColActualBRCb, "Detected BR");
            Check(ColFormatCb, "Format");
            Check(ColMaxFreqCb, "Max Freq");
            Check(ColClippingCb, "Clipping");
            Check(ColBpmCb, "BPM");
            Check(ColReplayGainCb, "Replay Gain");
            Check(ColDRCb, "DR");
            Check(ColMqaCb, "MQA");
            Check(ColResolutionCb, "Resolution");
            Check(ColHdcdCb, "HDCD");
            Check(Col8DCb, "8D");
            Check(ColTrueHdCb, "TrueHD");
            Check(ColAiCb, "AI");
            Check(ColStereoCb, "Fake Stereo");
            Check(ColSilenceCb, "Silence");
            Check(ColDateModifiedCb, "Date Modified");
            Check(ColDateCreatedCb, "Date Created");
            Check(ColTruePeakCb, "True Peak");
            Check(ColLufsCb, "LUFS");
            Check(ColLraCb, "LRA");
            Check(ColPlrCb, "PLR");
            Check(ColRipLogCb, "Rip Log");

            ThemeManager.HiddenColumns = string.Join(",", hidden);
            ThemeManager.SyncHiddenColumnsWithAnalysisOptions();
            ThemeManager.SavePlayOptions();

            // Apply to MainWindow immediately if it's open
            if (Owner is MainWindow mw)
            {
                mw.ApplyColumnVisibility();
                // Backfill just the newly-enabled analysis column(s) for already-loaded rows.
                if (newlyEnabled.Count > 0)
                    mw.RefreshColumnsForFeatures(newlyEnabled);
            }
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            // Auto-hide API keys when closing
            _apiKeysVisible = false;
            _libreFmKeysVisible = false;
            _listenBrainzTokenVisible = false;
            _malojaKeyVisible = false;
            _discordIdVisible = false;
            ApplyApiKeyVisibility();
            ApplyLibreFmVisibility();
            ApplyListenBrainzVisibility();
            ApplyMalojaVisibility();
            ApplyDiscordIdVisibility();
            Close();
        }

        private void SettingsTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            if (e.Source is not System.Windows.Controls.TabControl tc) return;
            if (tc.SelectedItem is not TabItem selected) return;
            if (ReferenceEquals(tc, SettingsTabControl))
                UiMotion.FadeIn(selected.Content as UIElement, fromY: 4, ms: 140);
            EnsureShortcutRowsIfSelected();
            RequestDetectorPackStatus();
            ThemeManager.LastSettingsCategory = selected.Tag as string ?? "appearance";
            int legacy = Array.IndexOf(LegacyCategoryIds, ThemeManager.LastSettingsCategory);
            if (legacy >= 0) ThemeManager.LastSettingsTab = legacy;
            ThemeManager.SavePlayOptions();
        }

        // ── Settings search: jump to any setting by name across all tabs ──
        //
        // The index is built from the LOGICAL tree, not the visual one. A WPF TabControl realizes
        // only the selected tab, so a visual-tree walk finds zero children for every other tab —
        // which is why search used to only ever match settings on whichever tab happened to be open.
        // Logical children exist regardless of realization, so this reaches all seven tabs and the
        // contents of collapsed Expanders too.
        internal sealed class SettingsSearchHit
        {
            public TabItem Tab = null!;
            // The result rows bind to these two, and WPF only binds to properties.
            public string TabName { get; init; } = "";
            public string Label { get; init; } = "";
            public FrameworkElement Target = null!;
            /// <summary>Collapsed Expander the target lives in, expanded on jump so it's visible.</summary>
            public Expander? Owner;
            public string? ShortcutActionId;
            // Read out by screen readers.
            public override string ToString() => $"{Label}, {TabName}";
        }

        private readonly List<SettingsSearchHit> _settingsSearchIndex = new();

        /// <summary>Test hook: builds the index and hands it back, no UI interaction needed.</summary>
        internal IReadOnlyList<SettingsSearchHit> BuildSearchIndexForTest()
        {
            BuildSettingsSearchIndex();
            return _settingsSearchIndex;
        }
        // Section headers and one-line labels are useful results; the long explanatory paragraphs
        // under a setting are not — they'd bury the actual settings in the result list.
        private const int MaxSearchLabelLength = 60;
        private const int MaxSearchResults = 12;

        private void BuildSettingsSearchIndex()
        {
            _settingsSearchIndex.Clear();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in SettingsTabControl.Items)
            {
                if (item is not TabItem tab) continue;
                string tabName = tab.Header as string ?? "";
                IndexSettingsSearchTree(tab, tabName, tab.Content, null, seen);
                if (tab.Tag is "shortcuts")
                    foreach (var action in FileActionShortcuts.Actions)
                        _settingsSearchIndex.Add(new SettingsSearchHit { Tab = tab, TabName = tabName, Label = action.Label + " shortcut", Target = tab,
                            ShortcutActionId = action.Id });
            }
        }

        private void IndexSettingsSearchTree(TabItem tab, string tabName, object? node, Expander? owner,
                                             HashSet<string> seen)
        {
            if (node is not DependencyObject dep) return;

            if (node is Expander expander)
            {
                if (expander.Header is string header)
                    AddSearchHit(tab, tabName, header, expander, owner, seen);
                owner = expander;
            }

            switch (node)
            {
                case TextBlock tb when !string.IsNullOrWhiteSpace(tb.Text):
                    AddSearchHit(tab, tabName, tb.Text, ResolveLabelTarget(tb), owner, seen);
                    break;
                case CheckBox cb when cb.Content is string cbText:
                    AddSearchHit(tab, tabName, cbText, cb, owner, seen);
                    break;
                case RadioButton rb when rb.Content is string rbText:
                    AddSearchHit(tab, tabName, rbText, rb, owner, seen);
                    break;
                case Button btn when btn.Content is string btnText:
                    AddSearchHit(tab, tabName, btnText, btn, owner, seen);
                    break;
            }

            foreach (var child in LogicalTreeHelper.GetChildren(dep))
                IndexSettingsSearchTree(tab, tabName, child, owner, seen);
        }

        /// <summary>
        /// A label in column 0 of a Grid names the control sitting beside it, so jumping should
        /// land on (and flash) that control rather than the text.
        /// </summary>
        private static FrameworkElement ResolveLabelTarget(TextBlock tb)
        {
            if (tb.Parent is not Grid grid || Grid.GetColumn(tb) != 0) return tb;
            int row = Grid.GetRow(tb);
            foreach (var sib in grid.Children.OfType<FrameworkElement>())
            {
                if (sib != tb && Grid.GetRow(sib) == row && Grid.GetColumn(sib) > 0)
                    return sib;
            }
            return tb;
        }

        private void AddSearchHit(TabItem tab, string tabName, string label, FrameworkElement target,
                                  Expander? owner, HashSet<string> seen)
        {
            label = label.Trim();
            if (label.Length == 0 || label.Length > MaxSearchLabelLength) return;
            if (!seen.Add(tabName + "\0" + label)) return;

            _settingsSearchIndex.Add(new SettingsSearchHit
            {
                Tab = tab,
                TabName = tabName,
                Label = label,
                Target = target,
                Owner = owner,
            });
        }

        private void SettingsSearchBox_FocusChanged(object sender, KeyboardFocusChangedEventArgs e)
        {
            UpdateSearchPlaceholder();
        }

        /// <summary>Placeholder clears the moment the box is focused, not only once text is typed.</summary>
        private void UpdateSearchPlaceholder()
        {
            bool show = string.IsNullOrEmpty(SettingsSearchBox.Text)
                        && !SettingsSearchBox.IsKeyboardFocusWithin;
            SettingsSearchPlaceholder.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SettingsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateSearchPlaceholder();

            var query = SettingsSearchBox.Text?.Trim() ?? "";
            if (query.Length == 0)
            {
                CloseSearchResults();
                return;
            }

            if (_settingsSearchIndex.Count == 0) BuildSettingsSearchIndex();

            // Starts-with beats contains, so typing "cross" surfaces "Crossfade duration" ahead of
            // "Enable crossfade". OrderBy is stable, so declaration order breaks ties.
            var matches = _settingsSearchIndex
                .Select(h => (Hit: h, Index: h.Label.IndexOf(query, StringComparison.OrdinalIgnoreCase)))
                .Where(m => m.Index >= 0)
                .OrderBy(m => m.Index == 0 ? 0 : 1)
                .ThenBy(m => m.Index)
                .Take(MaxSearchResults)
                .Select(m => m.Hit)
                .ToList();

            SettingsSearchResults.ItemsSource = matches;
            if (matches.Count == 0)
            {
                CloseSearchResults();
                return;
            }

            SettingsSearchResults.SelectedIndex = 0;
            SettingsSearchPopup.IsOpen = true;
        }

        private void SettingsSearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.Down:
                    MoveSearchSelection(1);
                    e.Handled = true;
                    break;
                case Key.Up:
                    MoveSearchSelection(-1);
                    e.Handled = true;
                    break;
                case Key.Enter:
                    if (SettingsSearchPopup.IsOpen && SettingsSearchResults.SelectedItem is SettingsSearchHit hit)
                    {
                        JumpToSearchHit(hit);
                        e.Handled = true;
                    }
                    break;
                case Key.Escape:
                    if (SettingsSearchPopup.IsOpen) CloseSearchResults();
                    else SettingsSearchBox.Clear();
                    e.Handled = true;
                    break;
            }
        }

        private void MoveSearchSelection(int delta)
        {
            int count = SettingsSearchResults.Items.Count;
            if (!SettingsSearchPopup.IsOpen || count == 0) return;
            int next = (SettingsSearchResults.SelectedIndex + delta + count) % count;
            SettingsSearchResults.SelectedIndex = next;
            SettingsSearchResults.ScrollIntoView(SettingsSearchResults.SelectedItem);
        }

        private void SettingsSearchResults_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (SettingsSearchResults.SelectedItem is SettingsSearchHit hit)
                JumpToSearchHit(hit);
        }

        private void CloseSearchResults()
        {
            SettingsSearchPopup.IsOpen = false;
            SettingsSearchResults.ItemsSource = null;
        }

        private void JumpToSearchHit(SettingsSearchHit hit)
        {
            CloseSearchResults();
            SettingsTabControl.SelectedItem = hit.Tab;
            if (hit.Owner != null) hit.Owner.IsExpanded = true;
            for (DependencyObject? parent = hit.Target; parent != null; parent = LogicalTreeHelper.GetParent(parent))
                if (parent is Expander ancestor) ancestor.IsExpanded = true;

            // The tab's content is only realized once the switch (and the expand) have laid out, so
            // BringIntoView has to wait for that pass — otherwise it scrolls an unmeasured element.
            var target = hit.Target;
            if (hit.ShortcutActionId is string shortcutId)
            {
                EnsureShortcutRows();
                target = _shortcutChangeButtons[shortcutId];
            }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                target.BringIntoView();
                target.Focus();
                if (!ThemeManager.AnimationsEnabled) return;
                var flash = new DoubleAnimation(1.0, 0.25, TimeSpan.FromMilliseconds(150))
                {
                    AutoReverse = true,
                    RepeatBehavior = new RepeatBehavior(3),
                    FillBehavior = FillBehavior.Stop
                };
                target.BeginAnimation(OpacityProperty, flash);
            }), DispatcherPriority.ContextIdle);
        }

        private async Task LoadLatestVersionAsync(string currentVersion)
        {
            try
            {
                if (string.IsNullOrEmpty(UpdateChecker.LatestVersion))
                    await UpdateChecker.CheckForUpdateAsync(currentVersion);

                Dispatcher.Invoke(() =>
                {
                    if (!string.IsNullOrEmpty(UpdateChecker.LatestVersion))
                        LatestVersionText.Text = UpdateChecker.LatestVersion;
                    else
                        LatestVersionText.Text = "unable to check";
                });
            }
            catch
            {
                Dispatcher.Invoke(() => LatestVersionText.Text = "unable to check");
            }
        }

        private void AiCapabilities_Click(object sender, RoutedEventArgs e)
        {
            var capabilities = new AiCapabilityWindow(this);
            double opacity = Opacity;
            bool hitTest = IsHitTestVisible;
            bool taskbar = ShowInTaskbar;
            var focused = Keyboard.FocusedElement;
            try
            {
                // Hide() ends Settings' ShowDialog session and runs its caller's close actions.
                Opacity = 0;
                IsHitTestVisible = false;
                ShowInTaskbar = false;
                capabilities.ShowDialog();
            }
            finally
            {
                Opacity = opacity;
                IsHitTestVisible = hitTest;
                ShowInTaskbar = taskbar;
                if (IsVisible)
                {
                    Activate();
                    focused?.Focus();
                }
            }
        }

        private void DefaultAi_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;

            bool enabled = ChkDefaultAi.IsChecked == true;
            ThemeManager.SetAnalysisColumnEnabled("AI", enabled);

            if (ColAiCb.IsChecked != enabled)
            {
                ColAiCb.IsChecked = enabled;
                return;
            }

            ThemeManager.SyncHiddenColumnsWithAnalysisOptions();
            ThemeManager.SavePlayOptions();
            if (Owner is MainWindow mw)
                mw.ApplyColumnVisibility();
        }

        private void ExperimentalAi_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.ExperimentalAiDetection = ChkExperimentalAi.IsChecked == true;
            AudioAnalyzer.EnableExperimentalAi = ThemeManager.ExperimentalAiDetection;
            ThemeManager.SavePlayOptions();
        }

        private void AiMode_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.DefaultAiDetectionMode = AiModeCombo.SelectedIndex switch
            {
                0 => AiDetectionMode.Fast,
                2 => AiDetectionMode.Thorough,
                _ => AiDetectionMode.Standard
            };
            AudioAnalyzer.DefaultAiDetectionMode = ThemeManager.DefaultAiDetectionMode;
            ThemeManager.SavePlayOptions();
        }

        private void OpenAiBatch_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            bool enabled = ChkOpenAiBatch.IsChecked == true;
            if (enabled && !ThemeManager.OpenAiProvenancePrivacyAccepted)
            {
                var answer = MessageBox.Show(this,
                    "OpenAI verification uploads each supported file, or up to three representative excerpts, to OpenAI. Provenance checks are not eligible for Zero Data Retention. Enable automatic verification during scans?",
                    "Enable OpenAI provenance verification", MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes)
                {
                    ChkOpenAiBatch.IsChecked = false;
                    return;
                }
                ThemeManager.OpenAiProvenancePrivacyAccepted = true;
            }
            ThemeManager.OpenAiProvenanceBatchEnabled = enabled;
            ThemeManager.SavePlayOptions();
        }

        private void ResembleWatermark_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            bool enabled = ChkResembleWatermark.IsChecked == true;
            // Its own consent: the staging step has to be stated rather than implied by having
            // agreed to OpenAI's upload earlier.
            if (enabled && (!ThemeManager.ResembleUploadPrivacyAccepted
                || ThemeManager.ResembleUploadPrivacyVersion != ResembleWatermarkVerifier.CurrentConsentVersion))
            {
                var answer = MessageBox.Show(this,
                    "Each check uploads the full audio file directly to Resemble using your own API key. This route runs Detect plus Watermark analysis and can charge your account for both. AudioAuditor requests zero-retention mode: Resemble deletes submitted media after analysis, while detection results remain. Cancellation stops waiting but may not stop processing or charges. Enable automatic verification during scans?",
                    "Enable Resemble watermark verification", MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes)
                {
                    ChkResembleWatermark.IsChecked = false;
                    return;
                }
                ThemeManager.ResembleUploadPrivacyAccepted = true;
                ThemeManager.ResembleUploadPrivacyVersion = ResembleWatermarkVerifier.CurrentConsentVersion;
            }
            ThemeManager.ResembleWatermarkEnabled = enabled;
            ThemeManager.SavePlayOptions();
        }

        private void OpenAiApiKey_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            CredentialStore.Save(new[]
            {
                new KeyValuePair<string, string>(OpenAiProvenanceVerifier.CredentialKey,
                    OpenAiApiKeyBox.Password.Trim())
            });
        }

        private void OpenAiApiKeyClear_Click(object sender, RoutedEventArgs e) =>
            OpenAiApiKeyBox.Password = "";

        private void ResembleApiKey_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            CredentialStore.Save(new[]
            {
                new KeyValuePair<string, string>(ResembleWatermarkVerifier.CredentialKey,
                    ResembleApiKeyBox.Password.Trim())
            });
        }

        private void ResembleApiKeyClear_Click(object sender, RoutedEventArgs e) =>
            ResembleApiKeyBox.Password = "";

        private void OfficialVerifierLink_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: string url })
            {
                try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    ErrorDialog.ShowWarning("Unable to open link",
                        "The link could not be opened in your browser. Please check your default browser settings.", this);
                }
            }
        }

        private void CosmicAi_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;

            bool wantsCosmic = ChkCosmicAi.IsChecked == true;

            // Turning COSMIC on for the first time: close Settings and show what it receives and
            // keeps on MainWindow. Accepting there is what turns it on.
            if (wantsCosmic && !ThemeManager.CosmicPrivacyAccepted)
            {
                ChkCosmicAi.IsChecked = false;
                RequestPrivacyOnClose = true;
                Close();
                return;
            }

            ThemeManager.CosmicAiDetection = wantsCosmic;
            ThemeManager.SavePlayOptions();
            UpdateCosmicKeyStatus();
        }

        private void CosmicPrivacyIcon_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            RequestPrivacyOnClose = true;
            Close();
        }

        private void AboutCosmic_Click(object sender, RoutedEventArgs e)
        {
            RequestCosmicNoticeOnClose = true;
            Close();
        }

        private void CosmicApiKey_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            CredentialStore.Save(new[]
            {
                new KeyValuePair<string, string>(CosmicDetectionService.CredentialKey,
                    CosmicApiKeyBox.Password.Trim())
            });
            UpdateCosmicKeyStatus();
        }

        private void CosmicApiKeyClear_Click(object sender, RoutedEventArgs e) =>
            CosmicApiKeyBox.Password = "";

        private void SlowScanPrompt_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.SlowScanPromptEnabled = ChkSlowScanPrompt.IsChecked == true;
            ThemeManager.SavePlayOptions();
        }

        private void CosmicAskEachScan_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.CosmicSkipBatchConfirm = ChkCosmicAskEachScan.IsChecked != true;
            ThemeManager.SavePlayOptions();
        }

        // A light format check only: whether the key works is known after the first upload.
        private void UpdateCosmicKeyStatus()
        {
            string key = CosmicApiKeyBox.Password.Trim();
            CosmicKeyStatusText.Text =
                !ThemeManager.CosmicAiDetection ? ""
                : key.Length == 0 ? "Add your API key to start checking files with COSMIC."
                : !key.StartsWith("csk_", StringComparison.Ordinal) ? "COSMIC API keys start with csk_. Check that the whole key was pasted."
                : ThemeManager.OfflineModeEnabled ? "Offline Mode is on, so COSMIC is skipped."
                : "Ready. COSMIC runs during your next scan.";
        }

        private void VisualizerFullVolume_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.VisualizerFullVolume = ChkVisualizerFullVolume.IsChecked == true;
            ThemeManager.SavePlayOptions();
        }

        private void PreloadNextTrack_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.PreloadNextTrackEnabled = ChkPreloadNextTrack.IsChecked == true;
            ThemeManager.SavePlayOptions();
        }

        private void SelectNpBackground_Click(object sender, RoutedEventArgs e)
        {
            string? path = PickAndCopyBackgroundImage("np");
            if (path == null) return;
            ThemeManager.NpCustomBackgroundImagePath = path;
            ThemeManager.NpBackgroundMode = "CustomImage";
            ThemeManager.SavePlayOptions();
            if (Owner is MainWindow mw)
                mw.NpRefreshBackdropFromSettings();
        }

        private void ResetNpBackground_Click(object sender, RoutedEventArgs e)
        {
            ThemeManager.NpCustomBackgroundImagePath = "";
            ThemeManager.NpBackgroundMode = "AlbumArt";
            ThemeManager.SavePlayOptions();
            if (Owner is MainWindow mw)
                mw.NpRefreshBackdropFromSettings();
        }

        private void SelectMainBackground_Click(object sender, RoutedEventArgs e)
        {
            string? path = PickAndCopyBackgroundImage("main");
            if (path == null) return;
            ThemeManager.MainBackgroundImagePath = path;
            ThemeManager.SavePlayOptions();
            if (Owner is MainWindow mw)
                mw.ApplyMainCustomBackground();
        }

        private void ResetMainBackground_Click(object sender, RoutedEventArgs e)
        {
            ThemeManager.MainBackgroundImagePath = "";
            ThemeManager.SavePlayOptions();
            if (Owner is MainWindow mw)
                mw.ApplyMainCustomBackground();
        }

        private string? PickAndCopyBackgroundImage(string prefix)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Choose background image",
                Filter = "Image files|*.png;*.jpg;*.jpeg;*.webp;*.bmp|All files|*.*"
            };
            if (dlg.ShowDialog(this) != true)
                return null;

            string ext = Path.GetExtension(dlg.FileName);
            if (string.IsNullOrWhiteSpace(ext))
                ext = ".png";
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "AudioAuditor",
                "backgrounds");
            Directory.CreateDirectory(dir);
            string dest = Path.Combine(dir, $"{prefix}-{Guid.NewGuid():N}{ext.ToLowerInvariant()}");
            File.Copy(dlg.FileName, dest, overwrite: false);
            return dest;
        }


        // ═══════════════════════════════════════════
        //  Scan Cache
        // ═══════════════════════════════════════════

        private void SmoothTransitions_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.SmoothTransitionsEnabled = ChkSmoothTransitions.IsChecked == true;
            ThemeManager.SavePlayOptions();
        }

        private void ReduceMotion_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.ReduceMotion = ChkReduceMotion.IsChecked == true;
            ThemeManager.SavePlayOptions();
            if (Owner is MainWindow mw)
                mw.ApplyPerformancePolicy();
        }

        private void ScanCache_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.ScanCacheEnabled = ChkScanCache.IsChecked == true;
            ThemeManager.SavePlayOptions();
            UpdateCacheStatus();
        }

        private void FocusNewFiles_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.FocusNewlyAddedFilesEnabled = ChkFocusNewFiles.IsChecked == true;
            ThemeManager.SavePlayOptions();
        }

        private void RestoreLastSession_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            bool nowOn = ChkRestoreLastSession.IsChecked == true;
            ThemeManager.RestoreLastSessionEnabled = nowOn;

            // When the user turns this on, scan cache is what makes the restored list
            // reopen instantly (cached results, no re-analysis). Auto-enable it and tell
            // the user once — this matches the design discussion: the two settings can
            // coexist, but restore implicitly requires the cache.
            bool autoEnabledCache = false;
            if (nowOn && !ThemeManager.ScanCacheEnabled)
            {
                ThemeManager.ScanCacheEnabled = true;
                ChkScanCache.IsChecked = true;
                autoEnabledCache = true;
            }

            ThemeManager.SavePlayOptions();
            UpdateCacheStatus();

            if (autoEnabledCache && !ThemeManager.RestoreSessionCacheNoticeShown)
            {
                if (Owner is MainWindow mw)
                {
                    mw.ShowThemedNotice(
                        "Scan cache turned on too",
                        "Restore last session works alongside the scan cache so your restored files load instantly without re-analysis. You can turn either off any time.");
                }
                ThemeManager.RestoreSessionCacheNoticeShown = true;
                ThemeManager.SavePlayOptions();
            }
        }

        private void UpdateNpColorCacheStatus()
        {
            try
            {
                var path = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "AudioAuditor", "np_color_cache.json");
                if (File.Exists(path))
                {
                    var fi = new FileInfo(path);
                    NpColorCacheStatusText.Text = $"Persisted cache: {fi.Length / 1024.0:F1} KB on disk";
                }
                else
                    NpColorCacheStatusText.Text = "No persisted cache file";
            }
            catch { }
        }

        private void StatsCollection_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.StatsCollectionEnabled = ChkStatsCollection.IsChecked == true;
            ThemeManager.SavePlayOptions();
        }

        private void ViewWrapped_Click(object sender, RoutedEventArgs e)
        {
            // Wrapped is now an in-app overlay on the main window. Close Settings and show it there.
            var main = Owner as MainWindow;
            Close();
            main?.ShowWrappedOverlay();
        }

        private void CrashLogging_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.CrashLoggingEnabled = ChkCrashLogging.IsChecked == true;
            ThemeManager.SavePlayOptions();
        }

        private void ViewCrashLogs_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                LocalCrashLogger.EnsureDirectory();
                System.Diagnostics.Process.Start("explorer.exe", LocalCrashLogger.GetLogDirectory());
            }
            catch { }
        }

        private void ClearCrashLogs_Click(object sender, RoutedEventArgs e)
        {
            LocalCrashLogger.ClearAllLogs();
            UpdateCrashLogStatus();
        }

        private void UpdateCrashLogStatus()
        {
            var (count, totalBytes) = LocalCrashLogger.GetLogStats();
            if (count == 0)
                CrashLogStatusText.Text = "No crash logs";
            else
            {
                string size = totalBytes < 1024 * 1024
                    ? $"{totalBytes / 1024.0:F1} KB"
                    : $"{totalBytes / (1024.0 * 1024.0):F1} MB";
                CrashLogStatusText.Text = $"{count} log{(count == 1 ? "" : "s")} ({size})";
            }
        }

        private void CloseToTray_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.CloseToTray = ChkCloseToTray.IsChecked == true;
            ThemeManager.SavePlayOptions();
        }

        private async void ClearCache_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as UIElement;
            if (button != null) button.IsEnabled = false;
            try
            {
                // Clearing compacts the database file, which can take a moment on a large cache.
                if (!await Task.Run(ScanCacheService.TryClear))
                {
                    ErrorDialog.Show("Clear Cache", "The shared scan cache could not be cleared.", this);
                    return;
                }
                UpdateCacheStatus();
            }
            finally { if (button != null) button.IsEnabled = true; }
        }

        // ═══════════════════════════════════════════
        //  Analysis options (silence thresholds, always full scan)
        // ═══════════════════════════════════════════

        private void SilenceOption_Changed(object sender, RoutedEventArgs e) => SyncAnalysisSettings();
        private void SilenceOption_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e) => SyncAnalysisSettings();

        private void SyncAnalysisSettings()
        {
            if (_initializing) return;

            ThemeManager.SilenceMinGapEnabled = ChkSilenceMinGap.IsChecked == true;
            // NumberStyles.Float, NOT .Any: .Any allows thousands separators, and the invariant
            // group separator is ',' — so a comma-decimal locale user typing "0,5" silently got 5.0
            // (and "1,5" got 15) with no error, straight into the analyzer.
            if (double.TryParse(TxtSilenceMinGapSec.Text,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var gapSec) && gapSec > 0)
            {
                ThemeManager.SilenceMinGapSeconds = gapSec;
                AudioAnalyzer.SilenceMinGapSeconds = gapSec;
            }

            ThemeManager.SilenceSkipEdgesEnabled = ChkSilenceSkipEdges.IsChecked == true;
            if (double.TryParse(TxtSilenceSkipEdgeSec.Text,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var edgeSec) && edgeSec > 0)
            {
                ThemeManager.SilenceSkipEdgeSeconds = edgeSec;
                AudioAnalyzer.SilenceSkipEdgeSeconds = edgeSec;
            }

            AudioAnalyzer.SilenceMinGapEnabled = ThemeManager.SilenceMinGapEnabled;
            AudioAnalyzer.SilenceSkipEdgesEnabled = ThemeManager.SilenceSkipEdgesEnabled;

            ThemeManager.AlwaysFullAnalysis = ChkAlwaysFullAnalysis.IsChecked == true;
            AudioAnalyzer.AlwaysFullAnalysis = ThemeManager.AlwaysFullAnalysis;

            ThemeManager.SavePlayOptions();
        }

        // ═══════════════════════════════════════════
        //  Spectrogram rendering
        // ═══════════════════════════════════════════

        private void SpectOption_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.SpectrogramHiFiMode = ChkSpectHiFi.IsChecked == true;
            ThemeManager.SavePlayOptions();
            (Owner as MainWindow)?.ApplySpectrogramLook();
            SpectrogramViewWindow.RefreshOpenViewers();
        }

        private void SpectCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.SpectrogramColormap = SpectrogramLookOptions.Selected(SpectColormapCombo, ThemeManager.SpectrogramColormap);
            ThemeManager.SpectrogramWindowFunction = SpectrogramLookOptions.Selected(SpectWindowCombo, ThemeManager.SpectrogramWindowFunction);
            ThemeManager.SavePlayOptions();
            (Owner as MainWindow)?.ApplySpectrogramLook();
            SpectrogramViewWindow.RefreshOpenViewers();
        }

        private int _cacheStatusVersion;

        /// <summary>
        /// Loading the cache and measuring it wait on the database, which a save in progress holds
        /// for seconds on a large library, so both run off the UI thread. Only the latest request
        /// updates the text.
        /// </summary>
        private async void UpdateCacheStatus()
        {
            int version = ++_cacheStatusVersion;
            bool enabled = ThemeManager.ScanCacheEnabled;
            var (count, sizeBytes) = await Task.Run(() =>
            {
                if (enabled) ScanCacheService.EnsureLoaded();
                return (enabled ? ScanCacheService.EntryCount : 0, ScanCacheService.GetCacheSizeBytes());
            });
            if (version != _cacheStatusVersion) return;
            string sizeStr = sizeBytes < 1024 ? $"{sizeBytes} B"
                : sizeBytes < 1024 * 1024 ? $"{sizeBytes / 1024.0:F1} KB"
                : $"{sizeBytes / (1024.0 * 1024.0):F1} MB";
            if (enabled)
                CacheStatusText.Text = count > 0 ? $"{count:N0} files cached ({sizeStr})"
                    // Audio fingerprints from duplicate matching share the file.
                    : sizeBytes > 0 ? $"No scan results ({sizeStr} of audio fingerprints)"
                    : "Cache is empty";
            else
                CacheStatusText.Text = sizeBytes > 0 ? sizeStr + " on disk" : "No cache file";
        }

        private void UpdateFavoritesStatus()
        {
            int count = FavoritesService.Count;
            long sizeBytes = FavoritesService.GetFileSizeBytes();
            string sizeStr = sizeBytes < 1024 ? $"{sizeBytes} B"
                : sizeBytes < 1024 * 1024 ? $"{sizeBytes / 1024.0:F1} KB"
                : $"{sizeBytes / (1024.0 * 1024.0):F1} MB";
            FavoritesStatusText.Text = count > 0
                ? $"{count:N0} {(count == 1 ? "file" : "files")} ({sizeStr})"
                : "No favorites saved";
        }

        // ═══════════════════════════════════════════
        //  Discord Rich Presence
        // ═══════════════════════════════════════════

        private void DiscordCreateApp_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://discord.com/developers/applications") { UseShellExecute = true });
            }
            catch { }
        }

        private void DiscordDownloadLogo_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // icon.png is embedded as a WPF Resource, extract it from the assembly
                string downloadsFolder = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                string destPath = System.IO.Path.Combine(downloadsFolder, "audioauditor.png");

                var resourceUri = new Uri("pack://application:,,,/Resources/icon.png", UriKind.Absolute);
                var streamInfo = System.Windows.Application.GetResourceStream(resourceUri);
                if (streamInfo == null)
                {
                    ErrorDialog.ShowWarning("Logo Not Found",
                        "Could not find the AudioAuditor logo in Resources.", this);
                    return;
                }

                using (var source = streamInfo.Stream)
                using (var dest = new System.IO.FileStream(destPath, System.IO.FileMode.Create))
                {
                    source.CopyTo(dest);
                }

                ErrorDialog.ShowInfo("Logo Downloaded",
                    $"Logo saved to:\n{destPath}\n\nUpload this as a Rich Presence asset named \"audioauditor\" on the Discord Developer Portal.", this);
            }
            catch (Exception ex)
            {
                ErrorDialog.Show("Error", $"Failed to save logo: {ex.Message}", this);
            }
        }

        private void DiscordAppId_Changed(object sender, TextChangedEventArgs e)
        {
            if (_initializing) return;
            if (_discordIdVisible)
            {
                _realDiscordAppId = DiscordAppIdBox.Text.Trim();
                ThemeManager.DiscordRpcClientId = _realDiscordAppId;
                ThemeManager.SavePlayOptions();
                UpdateDiscordStatus();
            }
        }

        private void DiscordRpc_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.DiscordRpcEnabled = ChkDiscordRpc.IsChecked == true;
            ThemeManager.SavePlayOptions();
            UpdateDiscordStatus();
        }

        private void DiscordDisplayMode_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.DiscordRpcDisplayMode = DiscordDisplayModeCombo.SelectedIndex switch
            {
                1 => "FileName",
                _ => "TrackDetails"
            };
            ThemeManager.SavePlayOptions();
        }

        private void DiscordShowElapsed_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.DiscordRpcShowElapsed = ChkDiscordShowElapsed.IsChecked == true;
            ThemeManager.SavePlayOptions();
        }

        private void ToggleDiscordIdVisibility_Click(object sender, RoutedEventArgs e)
        {
            if (_discordIdVisible)
            {
                _realDiscordAppId = DiscordAppIdBox.Text.Trim();
                ThemeManager.DiscordRpcClientId = _realDiscordAppId;
                ThemeManager.SavePlayOptions();
            }
            _discordIdVisible = !_discordIdVisible;
            ApplyDiscordIdVisibility();
        }

        private void ApplyDiscordIdVisibility()
        {
            // Restore, never clear: the constructor calls this while still populating controls,
            // and clearing the guard here leaves every later assignment un-guarded.
            var wasInitializing = _initializing;
            _initializing = true;
            if (_discordIdVisible)
            {
                DiscordAppIdBox.Text = _realDiscordAppId;
                DiscordAppIdBox.IsReadOnly = false;
                DiscordEyeSlash.Visibility = Visibility.Collapsed;
            }
            else
            {
                string dots = _realDiscordAppId.Length > 0 ? new string('●', Math.Max(_realDiscordAppId.Length, 20)) : "";
                DiscordAppIdBox.Text = dots;
                DiscordAppIdBox.IsReadOnly = true;
                DiscordEyeSlash.Visibility = Visibility.Visible;
            }
            _initializing = wasInitializing;
        }

        private void UpdateDiscordStatus()
        {
            if (string.IsNullOrWhiteSpace(ThemeManager.DiscordRpcClientId))
                DiscordStatusText.Text = "Enter your Discord Application ID to enable Rich Presence.";
            else if (ThemeManager.DiscordRpcEnabled)
                DiscordStatusText.Text = "✓ Configured";
            else
                DiscordStatusText.Text = "Ready — enable the checkbox above to connect.";
        }

        // Scrobbling (Last.fm + Libre.fm + ListenBrainz + Thresholds + API key visibility) - see SettingsWindow.Scrobbling.cs
        // ═══════════════════════════════════════════
        //  Export Format
        // ═══════════════════════════════════════════

        private void ExportFormatCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.ExportFormat = ExportFormatCombo.SelectedIndex switch
            {
                0 => "csv",
                1 => "txt",
                2 => "pdf",
                3 => "xlsx",
                4 => "docx",
                _ => "csv"
            };
            ThemeManager.SavePlayOptions();
        }

        // ═══════════════════════════════════════════
        //  Performance
        // ═══════════════════════════════════════════

        private void ConcurrencyCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            int idx = ConcurrencyCombo.SelectedIndex;
            if (idx >= 0 && idx < ThemeManager.ConcurrencyPresets.Length)
            {
                var (_, value) = ThemeManager.ConcurrencyPresets[idx];
                if (value == -1)
                {
                    // Custom: show input, default to current value
                    CustomCpuPanel.Visibility = Visibility.Visible;
                    if (string.IsNullOrEmpty(CustomCpuBox.Text))
                        CustomCpuBox.Text = ThemeManager.MaxConcurrency.ToString();
                }
                else
                {
                    CustomCpuPanel.Visibility = Visibility.Collapsed;
                    ThemeManager.MaxConcurrency = value;
                    ThemeManager.SavePlayOptions();
                }
            }
        }

        private void CustomCpu_Changed(object sender, TextChangedEventArgs e)
        {
            if (_initializing) return;
            if (int.TryParse(CustomCpuBox.Text, out int val) && val >= 1 && val <= Environment.ProcessorCount)
            {
                ThemeManager.MaxConcurrency = val;
                ThemeManager.SavePlayOptions();
            }
        }

        private void MemoryLimitCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            int idx = MemoryLimitCombo.SelectedIndex;
            if (idx >= 0 && idx < ThemeManager.MemoryPresets.Length)
            {
                var (_, valueMB) = ThemeManager.MemoryPresets[idx];
                if (valueMB == -1)
                {
                    // Custom: show input, default to current value
                    CustomMemPanel.Visibility = Visibility.Visible;
                    if (string.IsNullOrEmpty(CustomMemBox.Text))
                        CustomMemBox.Text = ThemeManager.MaxMemoryMB.ToString();
                }
                else
                {
                    CustomMemPanel.Visibility = Visibility.Collapsed;
                    ThemeManager.MaxMemoryMB = valueMB;
                    ThemeManager.SavePlayOptions();
                }
            }
        }

        private void CustomMem_Changed(object sender, TextChangedEventArgs e)
        {
            if (_initializing) return;
            if (int.TryParse(CustomMemBox.Text, out int val) && val >= 128 && val <= (int)ThemeManager.TotalSystemMemoryMB)
            {
                ThemeManager.MaxMemoryMB = val;
                ThemeManager.SavePlayOptions();
            }
        }

        private void SupportDonate_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://ko-fi.com/angelsoftware") { UseShellExecute = true });
            }
            catch { }
        }

        private void Author_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://angelmakes.software/") { UseShellExecute = true });
            }
            catch { }
        }

        private void Hyperlink_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch { }
            e.Handled = true;
        }

        private void OpenCredits_Click(object sender, RoutedEventArgs e)
        {
            // Hide Settings while Credits is open, then bring it back when Credits closes, so the two
            // themed windows don't stack on top of each other.
            var credits = new CreditsWindow { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterScreen };
            Hide();
            try
            {
                credits.ShowDialog();
            }
            finally
            {
                Show();
                Activate();
            }
        }

        // ═══════════════════════════════════════════
        //  F4 — Edit Cache
        // ═══════════════════════════════════════════

        /// <summary>
        /// Opens the scan cache in Notepad and folds any edits back in on close.
        ///
        /// The cache is stored gzipped, so it can't be handed to a text editor directly any more.
        /// Instead it's written out as readable JSON to a temp file, and re-imported once Notepad
        /// exits — which also makes this work properly for the first time: previously an edit only
        /// stuck until the next in-memory save overwrote the file.
        /// </summary>
        private async void EditCache_Click(object sender, RoutedEventArgs e)
        {
            // One editing session at a time: a second one would import or delete the first's edits.
            if (_cacheEditOpen) return;
            _cacheEditOpen = true;
            var button = sender as UIElement;
            if (button != null) button.IsEnabled = false;
            string temp = Path.Combine(Path.GetTempPath(), "AudioAuditor-scan_cache-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                // Export and import read and write the whole database: off the UI thread.
                if (await Task.Run(() => ScanCacheService.EntryCount == 0 && ScanCacheService.GetCacheSizeBytes() == 0))
                {
                    ErrorDialog.ShowInfo("Edit Cache",
                        "Cache file not found. Scan some files first to create it.", this);
                    return;
                }
                if (!await Task.Run(() => ScanCacheService.ExportPlainJson(temp)))
                {
                    ErrorDialog.Show("Edit Cache", "Could not read the scan cache.", this);
                    return;
                }
                byte[] exported = await Task.Run(() => SHA256.HashData(File.ReadAllBytes(temp)));

                if (CacheEditorOverride != null) await CacheEditorOverride(temp);
                else
                {
                    using var proc = Process.Start(new ProcessStartInfo("notepad.exe")
                    {
                        ArgumentList = { temp },
                        UseShellExecute = true
                    });

                    if (proc == null) return;
                    await proc.WaitForExitAsync();
                }

                // Closing the editor without saving changes nothing. Importing anyway would replace
                // every row, including results another window or the CLI saved in the meantime.
                if (!File.Exists(temp) || (await Task.Run(() => SHA256.HashData(File.ReadAllBytes(temp)))).AsSpan().SequenceEqual(exported))
                    return;
                var (imported, persistenceFailed) = await Task.Run(() =>
                {
                    bool ok = ScanCacheService.ImportPlainJson(temp, out bool failed);
                    return (ok, failed);
                });
                if (!imported)
                {
                    if (persistenceFailed)
                    {
                        ErrorDialog.Show("Edit Cache", "The edited cache could not be saved. The existing cache was kept.", this);
                        return;
                    }
                    ErrorDialog.Show("Edit Cache",
                        "The edited cache was not valid JSON, so it was discarded and the existing cache kept.",
                        this);
                }
            }
            catch (Exception ex)
            {
                ErrorDialog.Show("Edit Cache", $"Could not open Notepad: {ex.Message}", this);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                _cacheEditOpen = false;
                if (button != null) button.IsEnabled = true;
            }
        }

        private bool _cacheEditOpen;

        /// <summary>Replaces Notepad in tests; returns when editing of the given file is finished.</summary>
        internal Func<string, Task>? CacheEditorOverride { get; set; }

        // ═══════════════════════════════════════════
        //  F9 — Favorites management
        // ═══════════════════════════════════════════

        private void ClearFavorites_Click(object sender, RoutedEventArgs e)
        {
            bool result = ErrorDialog.Confirm("Clear All Favorites",
                "This will permanently remove all starred files from your favorites list.\n\nAre you sure?",
                this, confirmLabel: "Clear all", severity: AlertSeverity.Warning);
            if (!result) return;
            FavoritesService.ClearAll();
            (Owner as MainWindow)?.RefreshFavoriteSort();
        }

        private void OpenFavoritesFile_Click(object sender, RoutedEventArgs e)
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "AudioAuditor", "favorites.json");
            if (!File.Exists(path))
            {
                ErrorDialog.ShowInfo("Favorites", "No favorites saved yet.", this);
                return;
            }
            try { Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { path }, UseShellExecute = true }); }
            catch (Exception ex) { ErrorDialog.Show("Favorites", $"Could not open Notepad: {ex.Message}", this); }
        }

        // ═══════════════════════════════════════════
        //  F13 — Hz cutoff allow
        // ═══════════════════════════════════════════

        private void FreqCutoff_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.FrequencyCutoffAllowEnabled = ChkFreqCutoffAllow.IsChecked == true;
            AudioAnalyzer.FrequencyCutoffAllowEnabled = ThemeManager.FrequencyCutoffAllowEnabled;
            ThemeManager.SavePlayOptions();
        }

        private void HiResUpsampling_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.FlagHiResUpsamplingAsFake = ChkFlagHiResUpsampling.IsChecked == true;
            AudioAnalyzer.FlagHiResUpsamplingAsFake = ThemeManager.FlagHiResUpsamplingAsFake;
            ThemeManager.SavePlayOptions();
        }

        private void MdctAlignment_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.MdctAlignmentCheckEnabled = ChkMdctAlignment.IsChecked == true;
            AudioAnalyzer.EnableMdctAlignmentCheck = ThemeManager.MdctAlignmentCheckEnabled;
            ThemeManager.SavePlayOptions();
        }

        private void FreqCutoffHz_Changed(object sender, TextChangedEventArgs e)
        {
            if (_initializing) return;
            if (int.TryParse(TxtFreqCutoffHz.Text, out int hz) && hz > 0 && hz <= 96000)
            {
                ThemeManager.FrequencyCutoffAllowHz = hz;
                AudioAnalyzer.FrequencyCutoffAllowHz = hz;
                ThemeManager.SavePlayOptions();
            }
        }

        // ═══════════════════════════════════════════
        //  F14 — Clear spectrogram cache
        // ═══════════════════════════════════════════

        private void ClearSpectrogramCache_Click(object sender, RoutedEventArgs e)
        {
            (Owner as MainWindow)?.ClearSpectrogramCache();
            UpdateSpectrogramCacheStatus();
        }

        private void UpdateSpectrogramCacheStatus()
        {
            int n = (Owner as MainWindow)?.SpectrogramCacheCount ?? 0;
            SpectrogramCacheStatusText.Text = n > 0 ? $"{n} cached" : "Empty";
        }



        // ═══════════════════════════════════════════
        //  Rename & Default Folders
        // ═══════════════════════════════════════════

        private void RenamePattern_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing) return;
            if (RbRenameFake.IsChecked == true) ThemeManager.RenamePatternIndex = 0;
            else if (RbRenameStatusActual.IsChecked == true) ThemeManager.RenamePatternIndex = 1;
            else if (RbRenameStatusBoth.IsChecked == true) ThemeManager.RenamePatternIndex = 2;
            ThemeManager.SavePlayOptions();
        }

        private void DefaultFolder_Changed(object sender, TextChangedEventArgs e)
        {
            if (_initializing) return;
            ThemeManager.DefaultCopyFolder = TxtDefaultCopy.Text ?? "";
            ThemeManager.DefaultMoveFolder = TxtDefaultMove.Text ?? "";
            ThemeManager.DefaultPlaylistFolder = TxtDefaultPlaylist.Text ?? "";
            ThemeManager.SavePlayOptions();
        }

        private void BrowseCopyFolder_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "Select default copy folder" };
            if (dlg.ShowDialog() == true)
            {
                TxtDefaultCopy.Text = dlg.FolderName;
                ThemeManager.DefaultCopyFolder = dlg.FolderName;
                ThemeManager.SavePlayOptions();
            }
        }

        private void BrowseMoveFolder_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "Select default move folder" };
            if (dlg.ShowDialog() == true)
            {
                TxtDefaultMove.Text = dlg.FolderName;
                ThemeManager.DefaultMoveFolder = dlg.FolderName;
                ThemeManager.SavePlayOptions();
            }
        }

        private void BrowsePlaylistFolder_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "Select default playlist folder" };
            if (dlg.ShowDialog() == true)
            {
                TxtDefaultPlaylist.Text = dlg.FolderName;
                ThemeManager.DefaultPlaylistFolder = dlg.FolderName;
                ThemeManager.SavePlayOptions();
            }
        }
    }
}
