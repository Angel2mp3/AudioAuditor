using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using SharpCompress.Archives;
using SharpCompress.Common;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using IOPath = System.IO.Path;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using AudioQualityChecker.Services.Scrobbling;
using Microsoft.Win32;

namespace AudioQualityChecker
{
    public partial class MainWindow : Window
    {
        private readonly ObservableCollection<AudioFileInfo> _files = new();
        // Top-level paths the user actually added this session (folders or files).
        // Persisted by SessionRestoreService so "restore last session" can reload them.
        private readonly List<string> _sessionRootPaths = new();
        private ICollectionView? _filteredView;
        private CancellationTokenSource? _spectrogramCts;
        private CancellationTokenSource? _analysisCts;
        private bool _isAnalyzing;

        // ETA tracking for progress bar
        private DateTime _analysisStartTime;

        // Shared analysis state for re-entrant file additions
        private int _analysisTotal;
        private int _analysisCompleted;
        private int _activeBatches;
        private SemaphoreSlim? _analysisSemaphore;
        private SemaphoreSlim? _cosmicSemaphore;
        private AnalysisSettingsSnapshot? _analysisSettingsSnapshot;
        private ManualResetEventSlim _analysisPauseEvent = new(true); // signaled = not paused

        // Audio player
        private readonly AudioPlayer _player = new();
        private readonly DispatcherTimer _playerTimer;
        private bool _isSeeking;
        private bool _npIsSeeking;  // drag guard for NP seek slider

        // SMTC (media session for FluentFlyout/Windows media overlay, and Pano Scrobbler visibility)
        private SmtcService? _smtc;
        private DateTime _lastSmtcTimelinePush = DateTime.MinValue;

        // System tray icon fields (_trayIcon, _forceClose) live in MainWindow.Tray.cs.

        // Search
        private string _searchText = "";
        private AudioStatus? _statusFilter = null;
        private bool _mismatchedBitrateFilter;

        // Drag-from-grid: track whether we initiated an outbound drag
        private bool _isOutboundDrag;

        // Seek cooldown to prevent snap-back
        private DateTime _lastSeekTime = DateTime.MinValue;
        private TimeSpan _lastSeekTargetPosition = TimeSpan.Zero;

        // Track the currently displayed spectrogram file
        private AudioFileInfo? _currentSpectrogramFile;

        // In-memory spectrogram cache keyed by "filePath|linearScale|channel|magma|hifi"
        // Cleared when spectrogram settings change or manually via settings
        private readonly Dictionary<string, System.Windows.Media.Imaging.BitmapSource> _spectrogramCache =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<string> _spectrogramCacheLru = new();
        private const int SpectrogramCacheMaxEntries = 30;

        private readonly ColorThemeService _npColorThemeService = new();

        // Background color preload for the next track
        private CancellationTokenSource? _npPreloadCts;

        // Cover image bytes cache for instant track switching (path-hash → image bytes)
        private readonly Dictionary<string, byte[]> _coverBytesCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _coverBytesCacheLock = new();
        private const int CoverBytesCacheMaxEntries = 20;
        private string? _npBackdropCacheKey;
        private BitmapSource? _npBackdropCachedSource;
        private ImageSource? _npBackdropCustomSource;
        private string? _npBackdropCustomPath;

        // Generation counter to prevent stale async color tasks from overwriting current track
        private int _npColorGeneration;

        // Queue system
        private readonly ObservableCollection<AudioFileInfo> _queue = new();

        // Mini player window
        private MiniPlayerWindow? _miniPlayerWindow;

        // Shuffle mode — uses a pre-shuffled deck that is rebuilt when exhausted
        private bool _shuffleMode;
        private readonly ShuffleEngine _shuffleEngine = new();

        // Now Playing panel state
        private DispatcherTimer? _npUpdateTimer;
        private DispatcherTimer? _npLyricsScrollTimer;
        private DispatcherTimer? _npLyricStatusRestoreTimer;
        private CancellationTokenSource? _npLyricsCts;
        private TimeSpan _npLastPlaybarRenderPosition = TimeSpan.MinValue;
        private DateTime _npLastPlaybarRenderUtc = DateTime.MinValue;
        private LyricsResult _npCurrentLyrics = LyricsResult.Empty;
        private int _npCurrentLyricIndex = -1;
        private readonly List<TextBlock> _npLyricTextBlocks = new();
        private bool _npLyricsAutoScrolling;
        private DateTime _npLyricsManualScrollPauseUntilUtc = DateTime.MinValue;
        private LyricService.LyricProvider _npLyricProvider = LyricService.LyricProvider.Auto;
        private bool _npVisible;
        private enum NpLifecycleState
        {
            Hidden,
            Suspended,
            Resuming,
            Active
        }
        private NpLifecycleState _npLifecycleState = NpLifecycleState.Hidden;
        private bool _npResumeVisibleWorkRunning;
        private DateTime _npLastResumeVisibleWorkUtc = DateTime.MinValue;
        private bool _npVisualizerEnabled;
        private bool _npColorMatchEnabled;
        private int _gaplessSequence;
        private (int Generation, int Sequence)? _completedPlayback;
        private volatile bool _crossfadeEarlyTriggered;
        private string? _crossfadeTargetPath;
        // Single-flight latch for gapless pre-buffering: the 50ms player timer would otherwise
        // spawn a fresh PrepareGapless task on every tick (~20 concurrent during the <5s window),
        // each nulling _gaplessNext mid-scan and racing the track switch into a frozen UI.
        private volatile bool _gaplessPrepInFlight;
        // A file that cannot be prepared would otherwise be reopened on every 50ms tick to the end of the track.
        private string? _gaplessPrepPath;
        private long _gaplessPrepRetryAt;
        private DateTime _lastOfflineNoticeTime = DateTime.MinValue;
        private string? _npLastTrackPath; // track which song is loaded in NP to detect changes
        private int _npVisualizerStyle; // NP has its own style selection
        private bool _mainVizWasActive; // remember main visualizer state when NP takes over
        private bool _npPlaybarCycleRendering;
        private bool _npLyricRendering; // frame-synced lyric-highlight loop (tighter than the 50ms timer)

        // Album colors for color-match theming (set in NpApplyGlow)
        private System.Windows.Media.Color _npAlbumPrimary;
        private System.Windows.Media.Color _npAlbumSecondary;
        private System.Windows.Media.Color _npAlbumTertiary;
        private System.Windows.Media.Color _npAlbumBackground;

        // Album colors for main-window color-match theming
        private System.Windows.Media.Color _mainAlbumPrimary;
        private System.Windows.Media.Color _mainAlbumSecondary;
        private System.Windows.Media.Color _mainAlbumTertiary;
        private System.Windows.Media.Color _npVizColorPrimary;   // for visualizer tinting
        private System.Windows.Media.Color _npVizColorSecondary; // for visualizer tinting

        // ColorMatch eyedropper: up to 3 user-picked colors that override the auto-extracted
        // album palette for the current track.
        private bool _npColorPickerActive;
        private readonly List<System.Windows.Media.Color> _npColorPickerOverrides = new(6);
        private int _npColorPickerNextSlot;
        private int _npColorPickerSessionPicks;
        private string? _npColorPickerOwnerPath;
        // Cover-content hash of the current track's album art. Manual picks are persisted under
        // this key so every track sharing the EXACT same cover inherits them. Null until the
        // cover bytes are read (or when a track has no embedded cover — then picks fall back to
        // the per-file key).
        private string? _npCurrentCoverKey;
        private System.Windows.Media.Imaging.BitmapSource? _npPickerCachedSource;
        private const double NpDefaultVizBarHeight = 100;
        private double _npVizBarHeight = NpDefaultVizBarHeight;
        private bool _npVizResizing;          // drag-resize in progress
        private double _npVizResizeStartY;    // mouse Y at drag start
        private double _npVizResizeStartH;    // height at drag start
        private int _npVizPlacement;          // 0 = full-width, 1 = under-cover
        private bool _npLyricsHidden;             // lyrics-off mode (pure viz + art)
        private bool _npTranslateEnabled;         // show translated lyrics alongside original
        private string _npTranslateFrom { get => NowPlayingSettings.NpTranslateFrom; set => NowPlayingSettings.NpTranslateFrom = value; } // source language (auto = detect)
        private string _npTranslateTo { get => NowPlayingSettings.NpTranslateTo; set => NowPlayingSettings.NpTranslateTo = value; }     // target language
        private List<string>? _npTranslatedLines; // cached translation of current lyrics
        private LyricsResult? _npTranslatingLyrics; // the lyrics being translated right now, if any
        private int _npTranslationRequest;        // a newer request makes every older one stale
        private Func<List<string>, string, string, Task<List<string>>> _npTranslateLines = TranslateService.TranslateLinesAsync;
        private bool _npKaraokeEnabled;           // word-by-word karaoke mode
        private NpLyricDisplayMode _npLyricMode;   // Standard / Blur / Uniform lyric display
        private bool _npPendingVisibleRefresh;    // defer NP lyric/UI loads while hidden or minimized
        private int _npLyricsVersion;              // incremented each track change to discard stale lyrics
        private bool _npLyricsNeedCatchUp;         // force one immediate highlight update on next tick
        private bool _npSubCoverShowArtist = true; // true = Artist (default), false = Queue preview
        private bool _npPrefsLoaded;              // one-time load from ThemeManager
        private int _npCoverSize;                 // custom album cover size (0 = follows the window)
        private int _npTitleSize;                 // custom title font size (0 = follows the window)
        private int _npSubTextSize;               // custom artist/up-next font size (0 = follows the window)
        private int _npLyricsSize;                // custom lyrics font size (0 = follows the window)
        private int _npVizSize;                   // custom visualizer height (0 = default)
        private (int Cover, int Title, int SubText, int Lyrics, int Viz) _npSliderShown; // what the layout sliders last displayed
        private double _npCoverGlowSize = 1.0;    // album cover glow scale (0 = off, 1 = default, >1 larger)
        private double _npFocusedLyricsBlurRadius = 6.5;
        private bool _npCoverGlowMotionEnabled = true;   // animate album glow gradient while NP is visible
        private GlowMotionMode _npGlowMotionMode = GlowMotionMode.Swirl;
        // Random-mode state — palette swap between "current" and a tween target every ~2s
        private Color _npGlowRandomCurrentA, _npGlowRandomCurrentB;
        private Color _npGlowRandomTargetA,  _npGlowRandomTargetB;
        private double _npGlowRandomTweenT = 1.0;
        private long _npGlowRandomLastSwapMs;
        private const int NpGlowRandomSwapMs = 2000;
        private const int NpGlowRandomTweenDurationMs = 600;
        private static readonly Random _npGlowRandomRng = new();
        private int _npLyricsOffsetX;             // horizontal lyrics offset in px (0 = default ~24px margin)
        private int _npCoverOffsetX;              // cover horizontal position offset
        private int _npCoverOffsetY;              // cover vertical position offset
        private int _npTitleOffsetX;              // title horizontal position offset
        private int _npTitleOffsetY;              // title vertical position offset
        private int _npArtistOffsetX;             // artist horizontal position offset
        private int _npArtistOffsetY;             // artist vertical position offset
        private int _npVizOffsetY;                 // visualizer vertical position offset
        private bool _npLayoutProfileIsFullscreen; // active persisted layout profile
        private bool _npLayoutProfileVisualizerEnabled;
        private DispatcherTimer? _npBgAnimTimer;  // animated background timer
        private DispatcherTimer? _npBackgroundCycleTimer;
        private bool _npBgFxPopupSyncing;
        private readonly List<UIElement> _npStarShapes = new();
        private double _npStarfieldWidth;
        private double _npStarfieldHeight;
        private double _npStarfieldDensity = 1.0;
        private double _npStarfieldShootingStarDensity = 1.0;
        private bool _npStarfieldShootingStars = true;
        private string _npBgFxPaletteKey = "fixed";
        private string _npBgFxMode = "Off";       // active particle-bg mode (Stars/Rain/Snow)
        private DispatcherTimer? _npShootingStarTimer; // sporadic shooting-star spawner
        private DispatcherTimer? _npLightningTimer;    // sporadic rain lightning spawner
        private DispatcherTimer? _npFishTimer;         // sporadic underwater fish spawner
        private readonly List<Canvas> _npShootingStarPool = new();
        private System.Windows.Shapes.Rectangle? _npLightningOverlay;

        // Ambient-motion freeze state. Particle Forever-animations are applied via retained clocks
        // (NpBeginParticleAnim) so they can be paused/resumed in place — no rebuild/jump. Frozen when
        // playback is paused or while the NP view is actively being resized.
        private readonly List<System.Windows.Media.Animation.AnimationClock> _npParticleClocks = new();
        private bool _npMotionFrozen;
        private bool? _npAmbientMotionPlaying; // last seen playing state, for edge detection
        private bool _npResizeActive;
        private bool _npTransitionFreeze;      // brief freeze while a track transition settles
        private System.Windows.Threading.DispatcherTimer? _npTransitionPauseTimer;
        // _feedbackUsageTimer and other overlay state live in MainWindow.Overlays.cs.

        // Active visualizer canvas (NP or main)
        private Canvas VizTarget => (_npVisible && _npVisualizerEnabled)
            ? (_npVizPlacement == 1 ? NpUnderCoverVizCanvas : NpVisualizerCanvas)
            : VisualizerCanvas;

        private static readonly (LyricService.LyricProvider Provider, string Name)[] NpLyricProviders =
        {
            (LyricService.LyricProvider.Auto, "Auto"),
            (LyricService.LyricProvider.LrcFile, "LRC File"),
            (LyricService.LyricProvider.Embedded, "Embedded"),
            (LyricService.LyricProvider.LrcLib, "LRCLIB"),
            (LyricService.LyricProvider.Netease, "Netease"),
            // Musixmatch is not offered: its API needs a key the app does not have, so choosing it
            // could only ever show "no lyrics" (LyricService.FetchFromMusixmatch is a stub).
        };
        private int _npProviderIndex;
        private System.Windows.Media.Effects.BlurEffect? _npFocusedLyricsInactiveBlur;
        private Panel? _eqPanelHome;
        private int _eqPanelHomeIndex = -1;

        private System.Windows.Media.Effects.BlurEffect NpGetFocusedLyricsInactiveBlur()
        {
            double radius = Math.Clamp(_npFocusedLyricsBlurRadius, 0, 16.0);
            if (_npFocusedLyricsInactiveBlur != null
                && Math.Abs(_npFocusedLyricsInactiveBlur.Radius - radius) < 0.001)
            {
                return _npFocusedLyricsInactiveBlur;
            }

            var blur = new System.Windows.Media.Effects.BlurEffect
            {
                Radius = radius,
                KernelType = System.Windows.Media.Effects.KernelType.Gaussian,
                RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance
            };
            blur.Freeze();
            _npFocusedLyricsInactiveBlur = blur;
            return blur;
        }

        // Kept as a shorthand for the many call sites in the MainWindow partials; the
        // implementation lives in WindowExtensions so every window shares one copy.
        private static void ObserveUiTask(Task task, string operation) => task.Observe(operation);

        // Playback history for back-button navigation
        private readonly List<AudioFileInfo> _playHistory = new();
        private int _playHistoryIndex = -1;
        private bool _navigatingHistory; // true when playing from history (prevents re-pushing)

        // Animated waveform state (fields) lives in MainWindow.Waveform.cs.

        // Cached position for smooth interpolation between timer ticks
        private double _cachedPositionSec;
        private double _cachedDurationSec;
        private DateTime _cachedPositionTime = DateTime.UtcNow;
        private bool _isPlayingCached;

        // Visualizer
        private bool _visualizerMode;
        private bool _visualizerActive;
        private int _visualizerStyle; // 0=Classic Bars, 1=Mirrored Bars, 2=Particle Fountain, 3=Circle Rings, 4=Oscilloscope, 5=VU Meter

        // Animation occlusion pause
        private bool _isPausedForOcclusion;
        private bool _isResumingAnimations; // re-entrancy guard
        private DispatcherTimer? _occlusionCheckTimer;

        // Spectrogram options
        private bool _spectrogramLinearScale;
        private SpectrogramChannel _spectrogramChannel = SpectrogramChannel.Mono;
        private bool _spectrogramEndZoom;
        private double _spectrogramZoomLevel = 1.0;
        private DispatcherTimer? _stripDetailTimer;
        private CancellationTokenSource? _stripDetailCts;
        private double _stripDetailStart, _stripDetailEnd;

        // Integrations
        private readonly DiscordRichPresenceService _discord = new();
        private readonly ScrobbleManager _scrobbler = new();
        // Most recent scrobble submission failure for the current track; surfaced in the widget
        // and cleared when a new track starts. Null when the last submission succeeded.
        private string? _lastScrobbleError;
        private LastFmScrobbler? _lastFm;
        private LibreFmScrobbler? _libreFm;
        private ListenBrainzScrobbler? _listenBrainz;
        private MalojaScrobbler? _maloja;

        // EQ sliders
        private Slider[] _eqSliders = Array.Empty<Slider>();
        private TextBlock[] _eqValueLabels = Array.Empty<TextBlock>();

        // Mute state
        private bool _isMuted;
        private double _preMuteVolume = 100;

        // Previous track: restart vs go-back
        private DateTime _lastPrevClickTime = DateTime.MinValue;

        public MainWindow()
        {
            if (Application.Current is App) BeginStartupSessionRead();
            _loadedFilePaths = new LoadedFilePathIndex(_files);
            InitializeComponent();
            _queue.CollectionChanged += Queue_PreparationChanged;
            WindowWorkArea.Attach(this, margin: 0, minimumOnly: true);
            FileGrid.SelectionChanged += (_, _) => CancelFileTagOperation();
            ConfigureImmersiveColumn();
            ConfigureTrueHdFeatures();
            InitializeFileActionShortcuts();
            WaveformCanvas.SizeChanged += WaveformCanvas_SizeChanged;
            NpWaveformCanvas.SizeChanged += WaveformCanvas_SizeChanged;
            NowPlayingPanel.SizeChanged += NowPlayingPanel_SizeChanged;

            // Feed live, non-private app state into crash logs (no paths/metadata).
            LocalCrashLogger.AppStateProvider = () =>
                $"Analyzing={_isAnalyzing}; ActiveBatches={_activeBatches}; Files={_files.Count}";

            // A theme change writes global resources that clobber the NP ColorMatch overrides.
            // Re-apply ColorMatch when NP is visible so album colors survive a theme switch.
            ThemeManager.ThemeChanged += OnThemeChangedReapplyColorMatch;

            // Guidance is tied to content revisions, so patch updates do not repeat setup.
            string currentVersion = System.Reflection.Assembly.GetExecutingAssembly()
                .GetName().Version is { } cv ? $"{cv.Major}.{cv.Minor}.{cv.Build}" : "0.0.0";
            InitializeGuidance(currentVersion);
            AfterStartupGuidance(ApplySeasonalTheme);

            // Build the Settings window ahead of the first click, at idle priority so it costs the
            // user nothing — startup work and the first paint both outrank it.
            Dispatcher.InvokeAsync(PrewarmSettingsWindow,
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);

            // Record usage day and check for 30-day donation popup
            RecordUsageDay();
            Dispatcher.InvokeAsync(() =>
            {
                try { Check30DayDonationPopup(); }
                catch { /* never block startup */ }
            }, DispatcherPriority.Background);
            StartFeedbackUsageTimer();

            // Load scan cache if enabled. Off the UI thread: a full 50,000-entry cache takes seconds
            // to parse. Readers call EnsureLoaded themselves, which waits for this load to finish.
            if (ThemeManager.ScanCacheEnabled)
                _ = Task.Run(ScanCacheService.EnsureLoaded);

            // Restore saved column layout (order + widths)
            RestoreColumnLayout();
            ApplyColumnVisibility();
            ApplyMainCustomBackground();

            // Column header right-click menu (created in code to avoid WPF style setter event bug)
            var headerMenu = new ContextMenu();
            var hideItem = new MenuItem { Header = "Hide Column" };
            hideItem.Click += HideColumn_Click;
            var showAllItem = new MenuItem { Header = "Show All Columns" };
            showAllItem.Click += ShowAllColumns_Click;
            headerMenu.Items.Add(hideItem);
            headerMenu.Items.Add(showAllItem);
            var headerStyle = FileGrid.ColumnHeaderStyle ?? new Style(typeof(DataGridColumnHeader));
            var newStyle = new Style(typeof(DataGridColumnHeader), headerStyle);
            newStyle.Setters.Add(new Setter(DataGridColumnHeader.ContextMenuProperty, headerMenu));
            FileGrid.ColumnHeaderStyle = newStyle;

            // Persist column layout when the user reorders or resizes columns, not only
            // on close — a crash skips OnClosed and would otherwise lose the layout.
            HookColumnLayoutPersistence();

            // Set up filtered view
            _files.CollectionChanged += TrackSourceOrder;
            _filteredView = CollectionViewSource.GetDefaultView(_files);
            _filteredView.CollectionChanged += (_, _) => _fileCollectionRevision++;
            // Preserve source order without WPF's repeated linear source-list scans while grouping.
            ((ListCollectionView)_filteredView).CustomSort = new SourceOrderComparer(_sourcePositions);
            FileGrid.Sorting += FileGrid_Sorting;
            UpdateFileFilter();
            InitializeFolderGrouping();
            FileGrid.ItemsSource = _filteredView;
            FileGrid.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(FileGrid_ScrollChanged));
            FileGrid.AddHandler(System.Windows.Controls.Primitives.ScrollBar.ScrollEvent,
                new System.Windows.Controls.Primitives.ScrollEventHandler((source, args) =>
                {
                    if (args.OriginalSource is System.Windows.Controls.Primitives.ScrollBar { Orientation: Orientation.Vertical })
                        AcceptFileGridVerticalInput();
                }));
            FileGrid.PreviewKeyDown += (_, args) =>
            {
                if (args.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
                    AcceptFileGridVerticalInput();
            };

            _player.PlaybackStopped += Player_PlaybackStopped;
            _player.PlaybackFailed += Player_PlaybackFailed;
            _player.TrackFinished += Player_TrackFinished;
            _player.GaplessTrackChanged += Player_GaplessTrackChanged;

            _playerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _playerTimer.Tick += PlayerTimer_Tick;

            // Initialize music service button labels
            UpdateServiceButtonLabels();
            ApplyToolbarButtonVisibility();

            // Restore visualizer mode
            _visualizerMode = ThemeManager.VisualizerMode;
            _visualizerStyle = ThemeManager.VisualizerStyle;
            UpdateVisualizerToggleText();
            UpdateVisualizerStyleText();

            // Restore spectrogram display preferences
            _spectrogramLinearScale = ThemeManager.SpectrogramLinearScale;
            _spectrogramChannel = ThemeManager.SpectrogramDifferenceChannel ? SpectrogramChannel.Difference : SpectrogramChannel.Mono;
            UpdateSpectrogramScaleText();
            UpdateSpectrogramChannelText();

            // Initialize equalizer UI
            InitializeEqualizerSliders();
            ChkEqEnabled.IsChecked = ThemeManager.EqualizerEnabled;
            EqPanel.Visibility = Visibility.Collapsed;

            // Load persisted NP color cache if enabled
            LoadNpColorCacheFromDisk();

            // Restore loop mode UI
            UpdateLoopUI();

            // Restore persisted volume so it survives across sessions
            try
            {
                double savedVol = Math.Clamp(ThemeManager.Volume, 0, 100);
                VolumeSlider.Value = savedVol;
                if (NpVolumeSlider != null) NpVolumeSlider.Value = savedVol;
                _player.Volume = (float)(savedVol / 100.0);
            }
            catch { /* slider not yet initialized — defaults will apply */ }

            // Main color match is restored via ApplyMainColorMatch on track change

            // Initialize Discord Rich Presence
            if (ThemeManager.DiscordRpcEnabled && !string.IsNullOrWhiteSpace(ThemeManager.DiscordRpcClientId))
            {
                _discord.Enable();
                // Idle presence set automatically on Ready event
            }

            // Initialize scrobblers
            InitializeScrobblers();
            UpdateScrobbleWidgetVisual();
            _scrobbler.StateChanged += (_, __) => Dispatcher.Invoke(UpdateScrobbleWidgetVisual);
            _scrobbler.SubmissionFailed += (_, msg) => Dispatcher.Invoke(() =>
            {
                _lastScrobbleError = msg;
                if (ThemeManager.CrashLoggingEnabled)
                    try { LocalCrashLogger.Write(new Exception(msg)); } catch { }
                UpdateScrobbleWidgetVisual();
            });

            // Animation occlusion pause
            this.Activated += OnWindowActivated;
            this.Deactivated += OnWindowDeactivated;
            this.StateChanged += OnWindowStateChanged;

            // Initialize footer support link visibility
            InitializeFooterSupport();

            // AI config is now always dismissed (popup removed in v1.4.5)
            if (!ThemeManager.AiConfigDismissed)
            {
                ThemeManager.AiConfigDismissed = true;
                ThemeManager.SetRegistryFlag("AiConfigDismissed", true);
                ThemeManager.SavePlayOptions();
            }

            // Sync feature toggle flags from persisted settings → AudioAnalyzer
            AudioAnalyzer.EnableSilenceDetection = ThemeManager.SilenceDetectionEnabled;
            AudioAnalyzer.EnableFakeStereoDetection = ThemeManager.FakeStereoDetectionEnabled;
            AudioAnalyzer.EnableDynamicRange = ThemeManager.DynamicRangeEnabled;
            AudioAnalyzer.EnableTruePeak = ThemeManager.TruePeakEnabled;
            AudioAnalyzer.EnableLufs = ThemeManager.LufsEnabled;
            AudioAnalyzer.EnableClippingDetection = ThemeManager.ClippingDetectionEnabled;
            AudioAnalyzer.EnableMqaDetection = ThemeManager.MqaDetectionEnabled;
            AudioAnalyzer.EnableBitDepthAnalysis = ThemeManager.BitDepthAnalysisEnabled;
            AudioAnalyzer.EnableHdcdDetection = ThemeManager.HdcdDetectionEnabled;
            AudioAnalyzer.Enable8DDetection = ThemeManager.EightDDetectionEnabled;
            AudioAnalyzer.EnableDefaultAiDetection = ThemeManager.DefaultAiDetectionEnabled;
            AudioAnalyzer.DefaultAiDetectionMode = ThemeManager.DefaultAiDetectionMode;
            AudioAnalyzer.EnableExperimentalAi = ThemeManager.ExperimentalAiDetection;

            // Feature config overlay is still available via Settings but no longer shown automatically.
            // Revision-based guidance handles first-run setup and substantial update highlights.

            // Reflect offline mode in UI badge
            Dispatcher.InvokeAsync(UpdateOfflineBadge, DispatcherPriority.Loaded);

            // Silent update check on startup
            InitializeSignedUpdates();
            if (ThemeManager.CheckForUpdates && !OperatingSystem.IsWindows())
            {
                ObserveUiTask(Task.Run(async () =>
                {
                    try
                    {
                        string currentVersion = System.Reflection.Assembly.GetExecutingAssembly()
                            .GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.0.0";
                        bool hasUpdate = await UpdateChecker.CheckForUpdateAsync(currentVersion);
                        if (hasUpdate && UpdateChecker.LatestVersion != null)
                        {
                            await Dispatcher.InvokeAsync(() =>
                            {
                                UpdateLatestText.Text = $"AudioAuditor v{UpdateChecker.LatestVersion} is available!";
                                UpdateCurrentText.Text = $"You're currently on v{currentVersion}";

                                // UpdateChecker drops the download and hash URLs together when the
                                // release does not carry a verifiable AudioAuditor.exe +
                                // AudioAuditor.exe.sha256 pair, so the in-app installer genuinely
                                // cannot run. Hide it and say why — the button used to stay on
                                // screen and return immediately on click, which just looked broken.
                                bool canInstallInApp = UpdateChecker.LatestDownloadUrl != null;
                                BtnUpdateDownloadInstall.Visibility =
                                    canInstallInApp ? Visibility.Visible : Visibility.Collapsed;
                                if (!canInstallInApp)
                                {
                                    UpdateProgressText.Text =
                                        "This release has no verified download — update from the release page.";
                                    UpdateProgressText.Visibility = Visibility.Visible;
                                }

                                UpdateOverlay.Visibility = Visibility.Visible;
                                PresentUpdateAnnouncement(UpdateChecker.LatestAnnouncement,
                                    UpdateChecker.LatestVersion, currentVersion, canInstallInApp);
                            });
                        }
                    }
                    catch { /* silently ignore update check failures */ }
                }), "StartupUpdateCheck");
            }
        }

        // System tray setup (InitializeTrayIcon, RestoreFromTray, DarkColorTable) lives in MainWindow.Tray.cs.

        protected override void OnClosing(CancelEventArgs e)
        {
            if (ThemeManager.CloseToTray && !_forceClose)
            {
                try
                {
                    e.Cancel = true;
                    InitializeTrayIcon();
                    _trayIcon!.Visible = true;
                    PauseAnimations();
                    Hide();
                    return;
                }
                catch (Exception ex)
                {
                    // If tray icon initialization fails, show error and fall through to normal close.
                    ErrorDialog.ShowWarning("System Tray Error",
                        $"Could not minimize to system tray:\n{ex.Message}\n\nThe app will close normally.", this);
                    e.Cancel = false;
                }
            }

            // Flush any debounced settings write before the window goes away (see
            // ThemeManager.SavePlayOptionsDebounced) — closing right after a slider drag must not
            // lose the value the user just set.
            try
            {
                _npVisualPreviews?.Flush();
                if (NpMenuOpen) NpSavePreferences();
                ThemeManager.FlushPendingPlayOptions();
            }
            catch (Exception ex) { if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex); }

            _trayIcon?.Dispose();
            base.OnClosing(e);
            if (!e.Cancel) _fileTagOperation?.Cancel();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            ApplyThemeTitleBar();

            // The layout's minimum (1190 x 550) can exceed a small or heavily scaled screen, which
            // left part of the window permanently off-screen. Fit the minimum to the work area.
            MinWidth = Math.Min(MinWidth, SystemParameters.WorkArea.Width);
            MinHeight = Math.Min(MinHeight, SystemParameters.WorkArea.Height);

            // Hook WndProc for horizontal scroll (touchpad) support
            var hwnd = new WindowInteropHelper(this).Handle;
            var source = HwndSource.FromHwnd(hwnd);
            source?.AddHook(WndProc);

            // Initialize SMTC for media overlay integration (FluentFlyout, etc.)
            if (_smtc != null) return;
            _smtc = new SmtcService { Enabled = ThemeManager.SystemMediaControlsEnabled };
            _smtc.Initialize(hwnd);
            _smtc.PlayRequested += (_, _) => Dispatcher.InvokeAsync(RequestMediaPlay);
            _smtc.PauseRequested += (_, _) => Dispatcher.InvokeAsync(RequestMediaPause);
            _smtc.NextRequested += (_, _) => Dispatcher.InvokeAsync(() => NextTrack_Click(this, new RoutedEventArgs()));
            _smtc.PreviousRequested += (_, _) => Dispatcher.InvokeAsync(() => PrevTrack_Click(this, new RoutedEventArgs()));
            _smtc.StopRequested += (_, _) => Dispatcher.InvokeAsync(() => { if (!_mainWindowClosed) Stop_Click(this, new RoutedEventArgs()); });

            // If the previous run ended in a crash (and relaunched us), consume the
            // breadcrumb and show a subtle "recovered from a problem" notice.
            Dispatcher.InvokeAsync(MaybeShowCrashRecoveryNotice,
                System.Windows.Threading.DispatcherPriority.Background);

            // Consume any file/folder paths passed via "Open With" / drag-onto-exe at startup
            if (App.PendingStartupPaths is { Count: > 0 } pending)
            {
                Dispatcher.InvokeAsync(() => AfterStartupGuidance(() => LoadPathsFromExternal(pending)),
                    System.Windows.Threading.DispatcherPriority.Background);
            }
            else
            {
                // No startup paths — offer to restore the last session (if enabled and one exists).
                // Deferred to Background priority so the window paints first.
                Dispatcher.InvokeAsync(() => AfterStartupGuidance(() => { if (!OfferInterruptedScanResume()) MaybeOfferSessionRestore(); }),
                    System.Windows.Threading.DispatcherPriority.Background);
            }
        }

        // MaybeShowCrashRecoveryNotice lives in MainWindow.Overlays.cs.

        /// <summary>
        /// Applies the "expose to system media controls / Pano Scrobbler" toggle to the live SMTC
        /// session without a restart. When re-enabled mid-playback, re-publishes the current track
        /// so the session isn't blank until the next track change.
        /// </summary>
        public void ApplySystemMediaControlsEnabled(bool enabled)
        {
            if (_smtc == null) return;
            _smtc.Enabled = enabled;
            if (enabled && !string.IsNullOrEmpty(_player.CurrentFile))
            {
                string playing = _player.CurrentFile;
                if (_files.FirstOrDefault(f => string.Equals(f.FilePath, playing, StringComparison.OrdinalIgnoreCase)) is { IsCueVirtualTrack: true } track)
                    _smtc.UpdateNowPlayingFromTags(CueVirtualTracks.AudioPath(track), track.Artist, track.Title.Length > 0 ? track.Title : track.FileName);
                else
                    _smtc.UpdateNowPlayingFromTags(playing);
                _smtc.UpdatePlaybackState(_player.IsPlaying, _player.IsPaused);
                _lastSmtcTimelinePush = DateTime.MinValue; // force a timeline push on the next tick
            }
        }

        private const int WM_MOUSEHWHEEL = 0x020E;
        private const int WM_COPYDATA = 0x004A;
        // Magic ID identifying WM_COPYDATA messages from another instance carrying paths.
        // Pinned: changing this number breaks cross-instance "Open With" forwarding.
        public const int OpenPathsCopyDataId = 0x415541;
        private readonly SingleInstanceForwarding.HandledRequests _forwardedRequests = new();

        [StructLayout(LayoutKind.Sequential)]
        private struct CopyDataStruct
        {
            public IntPtr dwData;
            public int cbData;
            public IntPtr lpData;
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr hParam, ref bool handled)
        {
            if (msg == WM_MOUSEHWHEEL)
            {
                // wParam high word is the delta (positive = scroll right, negative = scroll left)
                int delta = (short)(wParam.ToInt64() >> 16);
                var scrollViewer = _fileGridScrollViewer ??= FindVisualChild<ScrollViewer>(FileGrid);
                if (scrollViewer != null)
                {
                    ScrollFileGridHorizontally(scrollViewer, delta);
                    handled = true;
                }
            }
            else if (msg == WM_COPYDATA)
            {
                try
                {
                    var cds = Marshal.PtrToStructure<CopyDataStruct>(hParam);
                    if (cds.dwData.ToInt32() == OpenPathsCopyDataId &&
                        CopyDataPayload.IsValidByteCount(cds.cbData) &&
                        cds.lpData != IntPtr.Zero)
                    {
                        // CharCountFor excludes the NUL terminator the sender counted in cbData —
                        // PtrToStringUni copies exactly the requested chars and does not stop at it,
                        // so asking for cbData/2 embedded a '\0' in the last path and File.Exists
                        // then rejected it, silently dropping the file.
                        string payload = Marshal.PtrToStringUni(
                            cds.lpData, CopyDataPayload.CharCountFor(cds.cbData)) ?? "";
                        var paths = CopyDataPayload.Unpack(payload);
                        if (paths.Length == 0) return IntPtr.Zero;
                        handled = true;
                        // A sender's retry can arrive after its earlier timed-out send; open the paths once.
                        if (!_forwardedRequests.TryAdd(wParam)) return SingleInstanceForwarding.Acknowledged;
                        Dispatcher.InvokeAsync(() =>
                        {
                            // Close to Tray hides the window; bring it back so the opened files are visible.
                            if (!IsVisible) RestoreFromTray();
                            else if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                            Activate();
                            LoadPathsFromExternal(paths);
                        });
                        handled = true;
                        // Tells the sending launch the paths were accepted, so it does not retry them.
                        return SingleInstanceForwarding.Acknowledged;
                    }
                }
                catch { }
            }
            return IntPtr.Zero;
        }

        protected override void OnClosed(EventArgs e)
        {
            // Set before anything else: it stops a queued pre-warm from constructing a Settings
            // window after this point, which (ShutdownMode.OnLastWindowClose) would leave the
            // process running with no visible window.
            _mainWindowClosed = true;
            App.Closing = true;
            _startupSessionAllowed?.TrySetResult(false);
            // Pending publications drain their budget without touching the closed window.
            _analysisGeneration++;
            // The stop that player disposal raises below is dropped once the window is closed, so
            // the track playing at exit is recorded here (App.OnExit flushes it to disk).
            RecordPlaybackStats();
            _fileTagOperation?.Cancel();
            CloseSignedUpdateServices();
            CancelPendingSkip();
            _loadedFilePaths.Dispose();
            CloseTrackArtworkWork();
            _reportExportCts?.Cancel();
            _remoteScanScheduler?.Stop();
            _issueRefreshTimer?.Stop();
            foreach (var row in _sourcePositions.Keys) row.PropertyChanged -= WatchIssueChanges;
            _importCts.Cancel();
            _spectrogramExportCts.Cancel();
            // The final synchronous layout save supersedes any delayed write from this window.
            _columnLayoutSaveTimer?.Stop();
            if (_columnLayoutSaveTimer != null) _columnLayoutSaveTimer.Tick -= PrewarmAfterColumnSave;
            _settingsPrewarmTimer?.Stop();
            if (_pendingSettingsWindow != null)
            {
                try { _pendingSettingsWindow.Close(); } catch { }
                _pendingSettingsWindow = null;
            }

            SaveColumnLayout();
            UnhookColumnLayoutPersistence();
            _searchDebounceTimer?.Stop();
            _refreshStatusTimer?.Stop();
            // Final session snapshot for restore-on-next-launch (no-op unless enabled).
            SaveSessionState(cleanExit: true);
            // Results finished since the last checkpoint. An unfinished scan keeps its
            // interrupted-scan record, so the next launch offers to pick it up.
            FlushScanCacheBounded(TimeSpan.FromSeconds(5));
            StopWaveformAnimation();
            StopVisualizer();
            _playerTimer.Stop();
            _donationTimer?.Stop();
            _feedbackUsageTimer?.Stop();
            _occlusionCheckTimer?.Stop();

            this.Activated -= OnWindowActivated;
            this.Deactivated -= OnWindowDeactivated;
            this.StateChanged -= OnWindowStateChanged;
            CompositionTarget.Rendering -= WaveformAnimation_Tick;
            CompositionTarget.Rendering -= Visualizer_Tick;
            EnsurePlaybarAnimRendering(false);
            if (_occlusionCheckTimer != null) _occlusionCheckTimer.Tick -= OcclusionCheckTimer_Tick;
            if (_vizCycleTimer != null) _vizCycleTimer.Tick -= VizCycleTimer_Tick;
            if (_npUpdateTimer != null) _npUpdateTimer.Tick -= NpUpdateTimer_Tick;
            _npLyricsScrollTimer?.Stop();
            _npLyricsScrollTimer = null;
            NpCancelLyricsWork(invalidateVersion: true);
            if (_npBgAnimTimer != null) _npBgAnimTimer.Tick -= NpBgAnim_Tick;
            if (_npGlowPulseTimer != null) _npGlowPulseTimer.Tick -= NpGlowPulse_Tick;

            _miniPlayerWindow?.Close();

            // Cancel every outstanding token source, but dispose only the ones whose tokens never
            // reach CancellationTokenSource.CreateLinkedTokenSource. _analysisCts (Analysis.cs),
            // _refreshCts (Refresh.cs) and _npLyricsCts (via LyricLookupPolicy) all do, and
            // creating a linked source from a disposed parent throws ObjectDisposedException on
            // the background thread. Cancelling is enough — an undisposed CTS with no timer and
            // no WaitHandle holds nothing but managed memory.
            _analysisCts?.Cancel();
            _refreshCts?.Cancel();
            _spectrogramCts?.Cancel();
            _spectrogramCts?.Dispose();
            _spectrogramCts = null;
            _npPreloadCts?.Cancel();
            _npPreloadCts?.Dispose();
            _npPreloadCts = null;

            _analysisPauseEvent.Set();
            if (ReferenceEquals(AudioAnalyzer.PauseEvent, _analysisPauseEvent)) AudioAnalyzer.PauseEvent = null;
            if (_analysisBatchesByGeneration.Count == 0)
            {
            _analysisSemaphore?.Dispose();
            _cosmicSemaphore?.Dispose();
            _analysisPauseEvent?.Dispose();
            }
            _player.Dispose();
            _extractionCleanupTask.GetAwaiter().GetResult();
            DiscardOwnedExtractedFilesAsync().GetAwaiter().GetResult();
            _discord.Dispose();
            _scrobbler.Dispose();
            _smtc?.Dispose();
            SaveNpColorCacheToDisk();
            base.OnClosed(e);
        }

        // ═══════════════════════════════════════════
        //  Search / Filter
        // ═══════════════════════════════════════════

        private AudioFileInfo[] _lastFilterSelection = [];

        private bool SearchFilter(object obj) =>
            obj is AudioFileInfo f && Matches(f, _searchText, _statusFilter, _mismatchedBitrateFilter) && MatchesIssue(f, _issueFilter);

        private void UpdateFileFilter()
        {
            if (_filteredView == null) return;
            _searchFilterPending = false;
            var selected = FileGrid.SelectedItems.OfType<AudioFileInfo>().ToArray();
            var current = FileGrid.SelectedItem as AudioFileInfo;
            if (selected.Length > 0) _lastFilterSelection = selected;
            else if (current != null) _lastFilterSelection = [current];
            // A no-op filter makes WPF linearly match source/view indices on every unsorted Add.
            Predicate<object>? filter = string.IsNullOrWhiteSpace(_searchText) && _statusFilter == null && !_mismatchedBitrateFilter && _issueFilter == 0
                ? null : SearchFilter;
            if (Equals(_filteredView.Filter, filter)) _filteredView.Refresh();
            else _filteredView.Filter = filter;
            if (FileGrid.SelectedItem == null && _lastFilterSelection.Length > 0)
            {
                foreach (var row in _lastFilterSelection)
                    if (_filteredView.Contains(row)) FileGrid.SelectedItems.Add(row);
                FileGrid.SelectedItem = current != null && _filteredView.Contains(current)
                    ? current : _lastFilterSelection.FirstOrDefault(row => _filteredView.Contains(row));
            }
            RecordIssueFilterVerdicts();
        }

        /// <summary>
        /// The grid's filter predicate, free of window state so it can be unit tested. Runs once
        /// per row on every refresh, so it stays allocation-free on the common paths.
        /// </summary>
        internal static bool Matches(AudioFileInfo f, string? searchText, AudioStatus? statusFilter, bool mismatchedBitrateOnly)
        {
            // Status filter
            if (statusFilter.HasValue && f.Status != statusFilter.Value)
                return false;

            // Mismatched bitrate filter
            if (mismatchedBitrateOnly)
            {
                if (f.ReportedBitrate <= 0)
                    return false;
                // For lossy files the analyzer normalises ActualBitrate back to
                // ReportedBitrate when the evidence is ambiguous, hiding real mismatches.
                // EstimatedSourceBitrate holds the raw spectral estimate before that
                // normalisation, so prefer it when available (set for lossy only).
                int compareBitrate = f.EstimatedSourceBitrate > 0 ? f.EstimatedSourceBitrate : f.ActualBitrate;
                if (compareBitrate <= 0)
                    return false;
                double ratio = (double)compareBitrate / f.ReportedBitrate;
                if (ratio >= 0.80)
                    return false;
            }

            // Text search
            if (string.IsNullOrWhiteSpace(searchText)) return true;

            var q = searchText;
            return f.FileName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || f.Artist.Contains(q, StringComparison.OrdinalIgnoreCase)
                || f.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || f.Album.Contains(q, StringComparison.OrdinalIgnoreCase)
                || f.FilePath.Contains(q, StringComparison.OrdinalIgnoreCase)
                || f.FormatDisplay.Contains(q, StringComparison.OrdinalIgnoreCase)
                || f.Status.ToString().Contains(q, StringComparison.OrdinalIgnoreCase)
                || (f.Status == AudioStatus.Valid && "Real".Contains(q, StringComparison.OrdinalIgnoreCase))
                || (f.Status == AudioStatus.Corrupt && "Corrupted".Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        // Refresh() re-filters, re-groups and re-sorts the entire library and regenerates every
        // container — far too expensive to run per keystroke. The placeholder still updates
        // instantly; only the (invisible-until-done) list rebuild is coalesced.
        private DispatcherTimer? _searchDebounceTimer;
        private bool _searchFilterPending;

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _searchFilterPending = true;
            _searchText = SearchBox.Text;
            SearchPlaceholder.Visibility = string.IsNullOrEmpty(_searchText)
                ? Visibility.Visible : Visibility.Collapsed;

            if (_searchDebounceTimer == null)
            {
                _searchDebounceTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(250)
                };
                _searchDebounceTimer.Tick += (_, _) =>
                {
                    _searchDebounceTimer!.Stop();
                    // Another filter control can already have applied this query while the
                    // timer was pending. Keep the scroll without rebuilding every group twice.
                    if (!_searchFilterPending)
                    {
                        ScrollToPlayingTrack();
                        return;
                    }
                    UpdateFileFilter();
                    ScrollToPlayingTrack();
                };
            }
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Start();
        }

        private void StatusFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (StatusFilterCombo?.SelectedIndex is not int idx) return;

            _statusFilter = idx switch
            {
                1 => AudioStatus.Valid,
                2 => AudioStatus.Fake,
                3 => AudioStatus.Unknown,
                4 => AudioStatus.Corrupt,
                5 => AudioStatus.Optimized,
                _ => null // "All Statuses" or special filters
            };

            _mismatchedBitrateFilter = idx == 6;

            UpdateFileFilter();
            ScrollToPlayingTrack();
        }

        /// <summary>
        /// After a filter or search change, if the currently playing track is visible
        /// in the filtered view, auto-select it and scroll to it.
        /// </summary>
        private void ScrollToPlayingTrack()
        {
            if (_filteredView == null) return;
            if (!_player.IsPlaying && !_player.IsPaused) return;
            if (_player.CurrentFile == null) return;

            var playingItem = _filteredView.Cast<AudioFileInfo>()
                .FirstOrDefault(f => string.Equals(f.FilePath, _player.CurrentFile, StringComparison.OrdinalIgnoreCase));

            if (playingItem != null)
            {
                FileGrid.SelectedItem = playingItem;
                FileGrid.ScrollIntoView(playingItem);
            }
        }

        // ═══════════════════════════════════════════
        //  Toolbar
        // ═══════════════════════════════════════════

        private void AddFiles_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "Select Audio Files or Reports",
                // Built from SupportedFormats rather than hand-written, so the picker offers every
                // format the scanner actually handles — .mka, .webm, .tak, .mp2 and friends were
                // all missing from the old literal and looked unsupported here.
                Filter = $"Audio Files|{SupportedFormats.ToDialogMask(SupportedFormats.AudioExtensions)};*.cue"
                       + $"|Playlists|{SupportedFormats.ToDialogMask(SupportedFormats.PlaylistExtensions)}"
                       + $"|Archives|{SupportedFormats.ToDialogMask(SupportedFormats.ArchiveExtensions)}"
                       + "|AudioAuditor Reports|*.csv;*.txt;*.xlsx;*.pdf;*.docx;*.json;*.jsonl"
                       + "|All Files|*.*",
                Multiselect = true
            };

            if (dialog.ShowDialog() == true)
            {
                ObserveUiTask(PrepareAndAnalyzeAsync(dialog.FileNames), "Add files");
            }
        }

        private void AddFolder_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog
            {
                Title = "Select folders containing audio files",
                Multiselect = true
            };

            if (dialog.ShowDialog() != true) return;

            ObserveUiTask(PrepareAndAnalyzeAsync(dialog.FolderNames, showEmptyNotice: true), "Add folder");
        }

        private void ClearAll_Click(object sender, RoutedEventArgs e)
        {
            CancelPendingSkip();
            // Pending callbacks from the cleared scan must not mutate the replacement scan.
            _analysisGeneration++;
            _remoteScanScheduler?.Stop();
            _importCts.Cancel();
            _importCts.Dispose();
            _importCts = new CancellationTokenSource();
            _scanPublicationBudget = new ScanPublicationBudget(1024);
            _sessionRootPaths.Clear();
            _sessionRootPathSet.Clear();
            ClearInterruptedScan();
            _pendingAnalysisPaths.Clear();
            // Cancel any in-progress analysis so pending files stop loading
            _analysisPauseEvent.Set(); // unblock paused tasks so they can observe cancellation
            _analysisCts?.Cancel();
            _refreshCts?.Cancel(); // also stop an in-flight Refresh
            CancelRefreshButton.Visibility = Visibility.Collapsed;
            _refreshStatusTimer?.Stop();
            _isAnalyzing = false;
            _scanEta = null;
            _activeBatches = 0;
            _analysisTotal = 0;
            _analysisCompleted = 0;
            _analysisSettingsSnapshot = null;
            AnalysisProgressPanel.Visibility = Visibility.Collapsed;
            AnalysisPauseButton.Visibility = Visibility.Collapsed;

            _player.Stop();
            _playerTimer.Stop();
            DiscardOwnedExtractedFilesAsync().Observe(nameof(DiscardOwnedExtractedFilesAsync));
            StopWaveformAnimation();
            StopVisualizer();
            CueVirtualTracks.Clear();
            _files.Clear();
            SessionRestoreService.Clear();
            SaveSessionState();
            _queue.Clear();
            _playHistory.Clear();
            _playHistoryIndex = -1;
            IssueFilterCombo.SelectedIndex = 0;
            SearchBox.Text = "";
            SpectrogramPanel.Visibility = Visibility.Collapsed;
            SpectrogramLoading.Visibility = Visibility.Collapsed;
            SpectrogramPlaceholder.Text = "Select a file to view its spectrogram — Double-click or press Enter to play";
            SpectrogramPlaceholder.Visibility = Visibility.Visible;
            StatusText.Text = "Ready — Drag and drop audio files or folders to begin";
            _currentSpectrogramFile = null;
            SpectrogramImage.Source = null;
            VisualizerCanvas.Children.Clear();
            WaveformCanvas.Children.Clear();
            _waveformData = Array.Empty<double>();
            _waveformBaseData = Array.Empty<double>();
            UpdatePlayerUI();

            // Nudge the GC to release spectrogram bitmaps and audio data. A blocking gen-2
            // collect plus WaitForPendingFinalizers froze the UI for hundreds of milliseconds on
            // a large library; this matches the non-blocking policy ThemeManager already uses
            // (see ThemeManager.WaitForMemoryAsync).
            GC.Collect(0, GCCollectionMode.Optimized, blocking: false);
        }

        private void AnalysisPause_Click(object sender, RoutedEventArgs e)
        {
            if (_analysisPauseEvent.IsSet)
            {
                // Currently running → pause
                _analysisPauseEvent.Reset();
                _scanEta?.SetPaused(true);
                AnalysisPauseButton.Content = "▶";
                AnalysisPauseButton.ToolTip = "Resume scanning";
                int c = _analysisCompleted, t = _analysisTotal;
                StatusText.Text = $"Pausing after current {DisplayText.Count(c, "file")}… {c} / {t}";
            }
            else
            {
                // Currently paused → resume
                StartLowMemoryGrace();
                _scanEta?.SetPaused(false);
                _analysisPauseEvent.Set();
                AnalysisPauseButton.Content = "⏸";
                AnalysisPauseButton.ToolTip = "Pause scanning";
                int c = _analysisCompleted, t = _analysisTotal;
                StatusText.Text = $"Analyzing {c} / {t} files...";
            }
        }

        // File Analysis (multi-threaded) - see Analysis.cs


        // Donation, 30-day donation, feedback-one-hour, themed notice, and restore-session
        // overlays live in MainWindow.Overlays.cs.

        // ═══════════════════════════════════════════
        //  Update Available Overlay
        // ═══════════════════════════════════════════

        private void UpdateBackdrop_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            UpdateOverlay.Visibility = Visibility.Collapsed;
        }

        private void UpdateDownload_Click(object sender, RoutedEventArgs e)
        {
            UpdateOverlay.Visibility = Visibility.Collapsed;
            string url = UpdateChecker.ReleaseUrl ?? "https://github.com/Angel2mp3/AudioAuditor/releases/latest";
            try
            {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or System.IO.FileNotFoundException)
            {
                ErrorDialog.Show("Could not open browser", $"Open this address in your browser to view the update.\n{url}", this);
            }
        }

        private void UpdateDismiss_Click(object sender, RoutedEventArgs e)
        {
            UpdateOverlay.Visibility = Visibility.Collapsed;
            UpdateBanner.Visibility = Visibility.Collapsed;
        }

        private async void UpdateDownloadInstall_Click(object sender, RoutedEventArgs e)
        {
            if (OperatingSystem.IsWindows()) { await InstallSignedUpdateAsync(); return; }
            string? updateTempDir = null;
            bool updaterStarted = false;
            try
            {
                // Belt and braces: the overlay already hides this button when there is nothing
                // verifiable to download. Returning silently here would be a dead click.
                if (UpdateChecker.LatestDownloadUrl == null)
                {
                    UpdateProgressText.Text =
                        "This release has no verified download — update from the release page.";
                    UpdateProgressText.Visibility = Visibility.Visible;
                    return;
                }

                BtnUpdateDownloadInstall.IsEnabled = false;
                BtnUpdateOpenBrowser.IsEnabled = false;
                UpdateProgressPanel.Visibility = Visibility.Visible;
                UpdateProgressText.Visibility = Visibility.Visible;
                UpdateProgressText.Text = "Downloading update…";

                updateTempDir = Path.Combine(
                    Path.GetTempPath(), "AudioAuditor_Update_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(updateTempDir);
                string tempExe = Path.Combine(updateTempDir, "AudioAuditor.exe");
                var progress = new Progress<double>(p =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        UpdateProgressBar.Width = UpdateProgressPanel.ActualWidth * p;
                        UpdateProgressText.Text = $"Downloading… {p * 100:0}%";
                    });
                });

                bool downloaded = await UpdateChecker.DownloadAssetAsync(tempExe, progress);
                if (!downloaded)
                {
                    UpdateProgressText.Text = "Download failed. Try opening in browser.";
                    BtnUpdateDownloadInstall.IsEnabled = true;
                    BtnUpdateOpenBrowser.IsEnabled = true;
                    return;
                }

                UpdateProgressText.Text = "Verifying download…";
                bool verified = await UpdateChecker.VerifySha256Async(tempExe);
                if (!verified)
                {
                    try { Directory.Delete(updateTempDir, recursive: true); } catch { }
                    ErrorDialog.Show("AudioAuditor — Verification Failed",
                        "The downloaded update did not match its published SHA256 hash and will not be installed. Open the GitHub release page to update manually.",
                        this);
                    UpdateProgressPanel.Visibility = Visibility.Collapsed;
                    UpdateProgressText.Visibility = Visibility.Collapsed;
                    BtnUpdateDownloadInstall.IsEnabled = true;
                    BtnUpdateOpenBrowser.IsEnabled = true;
                    return;
                }

                UpdateProgressText.Text = "Preparing to restart…";

                string currentExe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (string.IsNullOrEmpty(currentExe))
                {
                    ErrorDialog.Show("AudioAuditor — Update Error",
                        "Could not determine the current executable path. Please update manually.", this);
                    UpdateOverlay.Visibility = Visibility.Collapsed;
                    return;
                }

                // Write a tiny batch script that waits for this process to exit,
                // copies the new exe over the old one, then restarts.
                string updaterBat = Path.Combine(updateTempDir, "update.cmd");
                string quotedCurrent = QuoteBatchPath(currentExe);
                string quotedTemp = QuoteBatchPath(tempExe);
                string quotedUpdateDir = QuoteBatchPath(updateTempDir);
                string quotedSystemTemp = QuoteBatchPath(Path.GetTempPath());
                // Wait on this process's PID, not on a name substring: "AudioAuditor" also matches
                // AudioAuditorCLI.exe, so a running CLI used to keep the updater looping forever
                // and the update never installed.
                int currentPid = Environment.ProcessId;
                string batch = $@"@echo off
chcp 65001 >nul
title AudioAuditor Updater
set updateExit=0
echo Waiting for AudioAuditor to close...
:waitloop
tasklist /FI ""PID eq {currentPid}"" /NH | findstr /I /C:""AudioAuditor"" >nul
if %errorlevel% == 0 (
    timeout /t 1 /nobreak >nul
    goto waitloop
)
echo Installing update...
copy /Y {quotedTemp} {quotedCurrent}
if %errorlevel% neq 0 (
    echo Update failed. Please download manually from GitHub.
    pause
    set updateExit=1
    goto cleanup
)
echo Starting AudioAuditor...
start """" {quotedCurrent}
:cleanup
del {quotedTemp} >nul 2>&1
cd /d {quotedSystemTemp}
rmdir /S /Q {quotedUpdateDir}
exit /b %updateExit%
";
                File.WriteAllText(updaterBat, batch);

                // Launch the updater and exit
                Process.Start(new ProcessStartInfo(updaterBat)
                {
                    UseShellExecute = true,
                    CreateNoWindow = false,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                updaterStarted = true;

                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[UpdateDownloadInstall_Click] {ex}");
                UpdateProgressText.Text = "Update failed.";
                BtnUpdateDownloadInstall.IsEnabled = true;
                BtnUpdateOpenBrowser.IsEnabled = true;
            }
            finally
            {
                if (!updaterStarted && updateTempDir != null)
                    try { Directory.Delete(updateTempDir, recursive: true); } catch { }
            }
        }

        internal static string QuoteBatchPath(string path) =>
            "\"" + path.Replace("%", "%%") + "\"";

        // Feature-config, COSMIC consent/batch/announcement, and footer-support overlays live in
        // MainWindow.Overlays.cs.

        private void Wrapped_Click(object sender, RoutedEventArgs e)
        {
            // In-app overlay (not a separate window) so it fits the current window size.
            ShowWrappedOverlay();
        }

        private void UpdateStatusSummary()
        {
            int valid = 0, fake = 0, unknown = 0, corrupt = 0, optimized = 0, mqa = 0, ai = 0;
            foreach (var file in _files)
            {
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
            }
            // Match the grid's AI column, which shows the combined verdict — counting
            // IsAiGenerated alone would only tally watermark hits and undercount the visible total.
            string optimizedPart = optimized > 0 ? $", {optimized} optimized" : "";
            string mqaPart = mqa > 0 ? $", {mqa} MQA" : "";
            string aiPart = ai > 0 ? $", {ai} AI" : "";
            StatusText.Text = $"{_files.Count} files — {valid} real, {fake} fake, {unknown} unknown, {corrupt} corrupted{optimizedPart}{mqaPart}{aiPart}";
        }

        // Audio Player - see Playback.cs
        // ═══════════════════════════════════════════
        //  Drag & Drop (into the app)
        // ═══════════════════════════════════════════

        private void Window_DragOver(object sender, DragEventArgs e)
        {
            // Ignore drags that originated from our own grid
            if (_isOutboundDrag)
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                return;
            }

            if (e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effects = DragDropEffects.Copy;
            else
                e.Effects = DragDropEffects.None;
            e.Handled = true;
        }

        private void Window_Drop(object sender, DragEventArgs e)
        {
            // Ignore drops from our own outbound drag
            if (_isOutboundDrag) return;

            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

            var droppedPaths = (string[])e.Data.GetData(DataFormats.FileDrop)!;
            LoadPathsFromExternal(droppedPaths);
        }

        /// <summary>
        /// Loads files and folders given by absolute path. Called from the in-window drag/drop
        /// handler, from command-line args at startup, and from WM_COPYDATA messages forwarded
        /// by a second instance launched via Open With or "drag onto the exe".
        /// </summary>
        public void LoadPathsFromExternal(IEnumerable<string> paths)
        {
            if (paths == null) return;
            // Own only the shell payload here; filesystem work belongs to the preparation worker.
            ObserveUiTask(PrepareAndAnalyzeAsync(paths.ToArray()), "Load external paths");
        }

        private async Task ExpandAndAnalyzeAsync(List<string> folders, List<string> directFiles)
        {
            await PrepareAndAnalyzeAsync(folders.Concat(directFiles).ToArray());
        }

        /// <summary>
        /// Persists the current working set (added roots + loaded file paths) so the app
        /// can offer to restore it next launch. No-op unless the user enabled restore.
        /// <paramref name="cleanExit"/>/<paramref name="crashSnapshot"/> tag why we saved.
        /// </summary>
        public void SaveSessionState(bool cleanExit = false, bool crashSnapshot = false)
        {
            try
            {
                if (!ThemeManager.RestoreLastSessionEnabled) return;
                // Real on-disk file paths only — skip cue virtual tracks (path#CUEnn).
                var files = _files
                    .Where(f => !f.IsCueVirtualTrack && string.IsNullOrEmpty(f.ImportedReportPath) && !string.IsNullOrEmpty(f.FilePath))
                    .Select(f => f.FilePath).ToArray();
                var reports = _files.Where(f => !string.IsNullOrEmpty(f.ImportedReportPath)).ToArray();
                var roots = _sessionRootPaths.ToArray();
                if (cleanExit || crashSnapshot)
                    SessionRestoreService.Save(roots, files, reports, cleanExit, crashSnapshot);
                else
                {
                    _sessionSaveTask = SessionRestoreService.SaveAsync(roots, files, reports);
                    _sessionSaveTask.Observe("Save session");
                }
            }
            catch (Exception ex)
            {
                // Never let session saving break the app — but a silent failure here means
                // "restore last session" quietly offers stale data, or nothing at all, next launch.
                if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex);
            }
        }

        // ═══════════════════════════════════════════
        //  Drag FROM grid to Explorer / Mp3tag
        //  Uses DataGrid.PreviewMouseMove only on actual rows
        // ═══════════════════════════════════════════

        protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnPreviewMouseLeftButtonDown(e);
            _isOutboundDrag = false;
        }

        protected override void OnPreviewMouseMove(MouseEventArgs e)
        {
            base.OnPreviewMouseMove(e);

            if (e.LeftButton != MouseButtonState.Pressed) return;
            if (_isOutboundDrag) return;

            // Only start drag if the mouse is over a DataGridRow (not scrollbar, header, splitter)
            if (e.OriginalSource is not DependencyObject dep) return;
            var row = FindParent<DataGridRow>(dep);
            if (row == null) return;

            if (FileGrid.SelectedItem is AudioFileInfo file && File.Exists(file.FilePath))
            {
                _isOutboundDrag = true;
                var data = new DataObject(DataFormats.FileDrop, new[] { file.FilePath });
                DragDrop.DoDragDrop(FileGrid, data, DragDropEffects.Copy);
                _isOutboundDrag = false;
            }
        }

        private static T? FindParent<T>(DependencyObject child) where T : DependencyObject
        {
            var current = UiTree.GetParent(child);
            while (current != null)
            {
                if (current is T found) return found;
                current = UiTree.GetParent(current);
            }
            return null;
        }

        // ═══════════════════════════════════════════
        //  Context Menu
        // ═══════════════════════════════════════════

        private void OpenFileLocation_Click(object sender, RoutedEventArgs e)
        {
            if (FileGrid.SelectedItem is AudioFileInfo file)
                Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", file.FilePath }, UseShellExecute = false });
        }

        private void CopyPath_Click(object sender, RoutedEventArgs e)
        {
            CopySelectedRows(file => file.FilePath);
        }

        private void CopyFileName_Click(object sender, RoutedEventArgs e)
        {
            CopySelectedRows(file => file.FileName);
        }

        private void RemoveFromList_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileGrid.SelectedItems.Cast<AudioFileInfo>().ToList();
            if (selected.Count == 0) return;
            foreach (var file in selected)
                _files.Remove(file);
        }

        private void EditMetadata_Click(object sender, RoutedEventArgs e)
        {
            if (FileGrid.SelectedItem is not AudioFileInfo file) return;

            var editor = new MetadataEditorWindow(file, this);
            editor.ShowDialog();

            if (editor.MetadataChanged)
            {
                // Refresh the DataGrid row
                _filteredView?.Refresh();
            }
        }

        private void CdRipChecker_Click(object sender, RoutedEventArgs e)
        {
            // If a row is selected, pre-check the log in that file's folder; otherwise open empty.
            string? initial = FileGrid.SelectedItem is AudioFileInfo file ? file.FolderPath : null;
            new CdRipCheckerWindow(this, initial).Show();
        }

        private void BatchMetadata_Click(object sender, RoutedEventArgs e)
            => OpenBatchEditor(BatchEditorTab.AutoTag);

        private void BatchEditTags_Click(object sender, RoutedEventArgs e)
            => OpenBatchEditor(BatchEditorTab.ManualEdit);

        private void OpenBatchEditor(BatchEditorTab tab)
        {
            var selected = FileGrid.SelectedItems.Cast<AudioFileInfo>().ToList();
            if (selected.Count == 0 && FileGrid.SelectedItem is AudioFileInfo current)
                selected.Add(current);
            if (selected.Count == 0) return;

            ShowBatchFileEditor(selected, tab);
        }

        private void StripMetadata_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileGrid.SelectedItems.Cast<AudioFileInfo>().ToList();
            if (selected.Count == 0) return;

            var stripper = new MetadataStripWindow(selected, this);
            stripper.ShowDialog();

            if (stripper.MetadataChanged)
                _filteredView?.Refresh();
        }

        private void RestoreBackup_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileGrid.SelectedItems.Cast<AudioFileInfo>().ToList();
            if (selected.Count == 0) return;

            var restorer = new RestoreBackupWindow(selected, this);
            restorer.ShowDialog();

            // The bytes on disk changed, so the cached tags on the rows are stale — a plain view
            // refresh would keep showing the post-edit values.
            if (restorer.MetadataChanged)
                RefreshMetadataFromDisk(selected);
        }

        /// <summary>
        /// Re-reads the grid's metadata columns from disk for the given rows. Used after a restore,
        /// where the file's bytes changed underneath a row that still holds the post-edit values.
        /// Only the metadata columns the grid shows — the analysis figures are unaffected by a tag
        /// write, so there is nothing here worth a full re-scan.
        /// </summary>
        private void RefreshMetadataFromDisk(List<AudioFileInfo> files)
        {
            foreach (var file in files)
            {
                try
                {
                    var tags = Services.MetadataEditService.Read(file.FilePath);
                    file.Title = string.IsNullOrWhiteSpace(tags.Title)
                        ? Path.GetFileNameWithoutExtension(file.FilePath)
                        : tags.Title.Trim();
                    file.Artist = tags.Artist.Trim();
                    file.Album = tags.Album.Trim();
                    file.HasAlbumCover = Services.MetadataEditService.ReadCover(file.FilePath) != null;
                }
                catch
                {
                    // An unreadable file keeps whatever the row already showed; the restore result
                    // itself was already reported in the dialog.
                }
            }

            _filteredView?.Refresh();
        }

        private void WriteAnalysis_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileGrid.SelectedItems.Cast<AudioFileInfo>().ToList();
            if (selected.Count == 0 && FileGrid.SelectedItem is AudioFileInfo current)
                selected.Add(current);
            if (selected.Count == 0) return;

            new WriteAnalysisWindow(selected, this).ShowDialog();
        }

        private void TransferFromFolder_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileGrid.SelectedItems.Cast<AudioFileInfo>().ToList();
            if (selected.Count == 0 && FileGrid.SelectedItem is AudioFileInfo current)
                selected.Add(current);
            if (selected.Count == 0) return;

            var dialog = new PasteMetadataWindow(selected, this);
            dialog.SelectFolderMode();
            dialog.ShowDialog();
            if (dialog.MetadataChanged)
                _filteredView?.Refresh();
        }

        private void BatchRename_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileGrid.SelectedItems.Cast<AudioFileInfo>().ToList();
            if (selected.Count == 0) return;

            ShowBatchFileEditor(selected, BatchEditorTab.Rename);
        }

        private void ShowBatchFileEditor(List<AudioFileInfo> selected, BatchEditorTab tab)
        {
            var pathChanges = new List<(string Source, string Destination)>();
            var editor = new BatchEditorWindow(selected, this,
                (file, newPath) => pathChanges.Add(ApplyAudioPathChange(file, newPath)), tab)
            {
                RenameCompleted = () =>
                {
                    PersistAudioPathChanges(pathChanges);
                    pathChanges.Clear();
                }
            };
            editor.ShowDialog();
            if (editor.MetadataChanged)
                _filteredView?.Refresh();
        }

        private void CompareWaveforms_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileGrid.SelectedItems.Cast<AudioFileInfo>().ToList();
            if (selected.Count != 2)
            {
                ErrorDialog.Show("Select Two Files", "Select exactly two files to compare their waveforms.", this);
                return;
            }

            var win = new WaveformCompareWindow(selected[0].FilePath, selected[1].FilePath);
            win.Owner = this;
            win.Show();
        }

        private void CompareSpectrograms_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileGrid.SelectedItems.Cast<AudioFileInfo>().ToList();
            if (selected.Count != 2)
            {
                ErrorDialog.Show("Select Two Files", "Select exactly two files to compare their spectrograms.", this);
                return;
            }

            var win = new SpectrogramCompareWindow(selected[0], selected[1]) { Owner = this };
            win.Show();
        }

        private void FindDuplicates_Click(object sender, RoutedEventArgs e)
        {
            if (_files.Count < 2) return;
            var win = new DuplicateDetectionWindow(_files.ToList());
            win.Owner = this;
            win.Show();
        }

        private void AudioBaseline_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileGrid.SelectedItems.OfType<AudioFileInfo>().ToList();
            bool wholeList = selected.Count < 2;
            var files = (wholeList ? _files : (IEnumerable<AudioFileInfo>)selected).Where(file => string.IsNullOrEmpty(file.ImportedReportPath) || !file.ImportedAudioUnavailable).ToList();
            if (files.Count > 0) new AudioBaselineWindow(files, wholeList) { Owner = this }.Show();
        }

        private FileTagOperation? _fileTagOperation;

        private void SetFileTagStatus(FileTagOperation operation, string status)
        {
            if (_mainWindowClosed || !ReferenceEquals(_fileTagOperation, operation) || operation.Token.IsCancellationRequested) return;
            StatusText.Text = operation.Status = status;
        }

        private void CancelFileTagOperation()
        {
            if (_fileTagOperation is not { } operation) return;
            operation.Cancel();
            if (!_mainWindowClosed && StatusText.Text == operation.Status) StatusText.Text = "";
        }

        private void FinishFileTagOperation(FileTagOperation operation)
        {
            if (operation.Token.IsCancellationRequested && !_mainWindowClosed && StatusText.Text == operation.Status)
                StatusText.Text = "";
            _fileTagOperation = null;
            if (!_mainWindowClosed) CommandManager.InvalidateRequerySuggested();
        }

        private async void AcoustIdIdentify_Click(object sender, RoutedEventArgs e)
        {
            if (_mainWindowClosed || _fileTagOperation != null) return;
            if (ThemeManager.OfflineModeEnabled)
            {
                ShowOfflineNotice("AcoustID fingerprinting");
                return;
            }
            if (FileGrid.SelectedItem is not AudioFileInfo file) return;

            if (!File.Exists(CueVirtualTracks.AudioPath(file)))
            {
                ErrorDialog.Show("File Not Found", "The audio file could not be found.", this);
                return;
            }

            if (string.IsNullOrWhiteSpace(ThemeManager.AcoustIdApiKey))
            {
                ErrorDialog.Show("AcoustID Not Configured",
                    "Enter your AcoustID API key in Settings → Integrations.\n\nGet a free key at https://acoustid.org/new-application", this);
                return;
            }

            using var operation = new FileTagOperation(new[] { file });
            _fileTagOperation = operation;
            CommandManager.InvalidateRequerySuggested();
            string path = operation.Targets[0].Path;
            try
            {
                if (AcoustIdService.FindFpcalc() == null)
                {
                    SetFileTagStatus(operation, "Downloading fpcalc...");
                    var fpcalc = await AcoustIdService.EnsureFpcalcAsync(operation.Token);
                    operation.Token.ThrowIfCancellationRequested();
                    if (fpcalc == null)
                    {
                        ErrorDialog.Show("fpcalc Not Found",
                            "AcoustID requires fpcalc.exe (Chromaprint).\n\nAutomatic download failed. Download it manually from https://acoustid.org/chromaprint and place it next to AudioAuditor.exe or in your PATH.", this);
                        SetFileTagStatus(operation, "");
                        return;
                    }
                }

                SetFileTagStatus(operation, "Fingerprinting with AcoustID...");
                // Step 1: Generate fingerprint
                var fp = await AcoustIdService.GetFingerprint(file, operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                if (fp == null)
                {
                    SetFileTagStatus(operation, "AcoustID: Fingerprinting failed — fpcalc could not process this file.");
                    return;
                }

                // Step 2: Look up fingerprint
                SetFileTagStatus(operation, $"AcoustID: Fingerprint OK ({fp.Value.duration}s), searching database...");
                var results = await AcoustIdService.Lookup(fp.Value.fingerprint, fp.Value.duration, ThemeManager.AcoustIdApiKey, operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                if (results.Count == 0)
                {
                    SetFileTagStatus(operation, $"AcoustID: No matches in database (fingerprint {fp.Value.duration}s). Track may not be cataloged.");
                    return;
                }

                var best = results[0];
                // CUE tracks share their source file, so writing would stamp one track's tags on the whole album.
                if (file.IsCueVirtualTrack)
                {
                    SetFileTagStatus(operation, $"AcoustID: {best.Title} — {best.Artist} ({best.Score:P0})");
                    return;
                }
                string msg = $"File: {path}\n\nTitle: {best.Title}\nArtist: {best.Artist}";
                if (!string.IsNullOrEmpty(best.Album)) msg += $"\nAlbum: {best.Album}";
                if (best.Year.HasValue) msg += $"\nYear: {best.Year}";
                if (best.TrackNumber.HasValue) msg += $"\nTrack: {best.TrackNumber}";
                msg += $"\nConfidence: {best.Score:P0}";
                msg += "\n\nWrite this metadata to the file?";

                bool write = ErrorDialog.Confirm("AcoustID Result", msg, this);
                operation.Token.ThrowIfCancellationRequested();
                if (write)
                {
                    try
                    {
                        var tags = await Task.Run(() => FileTagOperation.WriteMatch(path, best, operation.Token), operation.Token);
                        operation.Token.ThrowIfCancellationRequested();

                        file.Title = tags.Title;
                        file.Artist = tags.Artist;
                        _filteredView?.Refresh();
                        SetFileTagStatus(operation, "AcoustID: Metadata written.");
                    }
                    catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
                    catch (Exception ex)
                    {
                        if (!operation.Token.IsCancellationRequested && !_mainWindowClosed)
                            ErrorDialog.Show("Write Failed", $"Could not write metadata: {ex.Message}", this);
                    }
                }
                else
                {
                    SetFileTagStatus(operation, $"AcoustID: {best.Title} — {best.Artist} ({best.Score:P0})");
                }
            }
            catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                SetFileTagStatus(operation, $"AcoustID error: {ex.Message}");
            }
            finally { FinishFileTagOperation(operation); }
        }

        private async void WriteReplayGain_Click(object sender, RoutedEventArgs e) => await WriteReplayGainAsync(albums: false);

        private async void WriteAlbumReplayGain_Click(object sender, RoutedEventArgs e) => await WriteReplayGainAsync(albums: true);

        private async Task WriteReplayGainAsync(bool albums)
        {
            if (_mainWindowClosed || _fileTagOperation != null) return;
            var selected = FileGrid.SelectedItems.OfType<AudioFileInfo>().Where(file => !file.IsCueVirtualTrack)
                .DistinctBy(file => file.FilePath, StringComparer.OrdinalIgnoreCase).ToList();
            if (selected.Count == 0) return;
            using var operation = new FileTagOperation(selected);
            _fileTagOperation = operation;
            CommandManager.InvalidateRequerySuggested();
            SetFileTagStatus(operation, $"Calculating Replay Gain for {DisplayText.Count(selected.Count, "file")}...");
            try
            {
                var (written, failed, notes) = await Task.Run(() => operation.WriteReplayGainAsync(albums, async (file, path, gain) =>
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (_mainWindowClosed || !ReferenceEquals(_fileTagOperation, operation)
                            || operation.Token.IsCancellationRequested || file.FilePath != path) return;
                        file.ReplayGain = gain;
                        file.HasReplayGain = true;
                    }, System.Windows.Threading.DispatcherPriority.Normal, operation.Token)), operation.Token);

                operation.Token.ThrowIfCancellationRequested();
                _filteredView?.Refresh();

                string msg = FileTagOperation.ReplayGainSummary(written, failed, notes);
                operation.Token.ThrowIfCancellationRequested();
                SetFileTagStatus(operation, msg);
                ErrorDialog.ShowInfo("Replay Gain", msg, this);
            }
            catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[WriteReplayGain_Click] {ex}");
                if (!operation.Token.IsCancellationRequested && !_mainWindowClosed)
                    ErrorDialog.Show("Error", $"Replay Gain failed: {ex.Message}", this);
            }
            finally { FinishFileTagOperation(operation); }
        }

        // ═══════════════════════════════════════════
        //  Album Cover
        // ═══════════════════════════════════════════

        private bool _showAlbumCover;

        private void ToggleAlbumCover_Click(object sender, RoutedEventArgs e)
        {
            _showAlbumCover = !_showAlbumCover;
            AlbumCoverToggleText.Text = _showAlbumCover ? "Hide" : "Cover";

            if (_showAlbumCover)
            {
                AlbumCoverColumn.Width = new GridLength(210);
                AlbumCoverPanel.Visibility = Visibility.Visible;
                ObserveUiTask(UpdateAlbumCoverAsync(), nameof(UpdateAlbumCoverAsync));
            }
            else
            {
                AlbumCoverColumn.Width = new GridLength(0);
                AlbumCoverPanel.Visibility = Visibility.Collapsed;
                AlbumCoverImage.Source = null;
            }
        }

        private async Task UpdateAlbumCoverAsync(string? expectedPath = null, int generation = -1)
        {
            try
            {
                if (!_showAlbumCover) return;

                AudioFileInfo? file = null;
                if (!string.IsNullOrEmpty(expectedPath))
                    file = _files.FirstOrDefault(f => string.Equals(f.FilePath, expectedPath, StringComparison.OrdinalIgnoreCase));
                if (file == null && _player.CurrentFile != null)
                    file = _files.FirstOrDefault(f => string.Equals(f.FilePath, _player.CurrentFile, StringComparison.OrdinalIgnoreCase));
                if (file == null)
                    file = FileGrid.SelectedItem as AudioFileInfo;

                if (file == null || string.IsNullOrEmpty(file.FilePath))
                {
                    AlbumCoverImage.Source = null;
                    return;
                }

                string filePath = file.FilePath;
                int coverGeneration = generation >= 0 ? generation : _npColorGeneration;
                if (!CanUseReportAudio(file)) { AlbumCoverImage.Source = null; return; }
                if (await TryUpdatePlaybackCoverAsync(filePath, coverGeneration)) return;

                try
                {
                    var cover = await Task.Run(() => ExtractAlbumCover(filePath));
                    if (coverGeneration != _npColorGeneration) return;
                    if (!string.IsNullOrEmpty(_player.CurrentFile) &&
                        !string.Equals(_player.CurrentFile, filePath, StringComparison.OrdinalIgnoreCase))
                        return;
                    AlbumCoverImage.Source = cover;
                }
                catch
                {
                    if (coverGeneration == _npColorGeneration)
                        AlbumCoverImage.Source = null;
                }
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[UpdateAlbumCoverAsync] {ex}"); }
        }

        private void SaveAlbumCoverFromPanel_Click(object sender, RoutedEventArgs e)
        {
            // Determine which file's cover is shown (same logic as UpdateAlbumCover)
            AudioFileInfo? file = null;
            if (_player.CurrentFile != null)
                file = _files.FirstOrDefault(f => string.Equals(f.FilePath, _player.CurrentFile, StringComparison.OrdinalIgnoreCase));
            if (file == null)
                file = FileGrid.SelectedItem as AudioFileInfo;

            if (file == null || string.IsNullOrEmpty(file.FilePath)) return;
            if (!CanUseReportAudio(file)) return;
            SaveAlbumCoverToFile(file.FilePath);
        }

        private static BitmapSource? ExtractAlbumCover(string filePath)
        {
            try
            {
                using var tagFile = TagLib.File.Create(CueVirtualTracks.RealPath(filePath));
                var pictures = tagFile.Tag.Pictures;
                if (pictures == null || pictures.Length == 0) return null;

                var pic = pictures[0];
                using var ms = new MemoryStream(pic.Data.Data);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.StreamSource = ms;
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 400; // limit memory usage
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Extracts the original album cover bytes and MIME type from an audio file.
        /// Returns null if no cover is embedded.
        /// </summary>
        private static (byte[] data, string mime)? ExtractAlbumCoverBytes(string filePath)
        {
            try
            {
                using var tagFile = TagLib.File.Create(CueVirtualTracks.RealPath(filePath));
                var pictures = tagFile.Tag.Pictures;
                if (pictures == null || pictures.Length == 0) return null;
                var pic = pictures[0];
                return (pic.Data.Data, pic.MimeType ?? "image/jpeg");
            }
            catch
            {
                return null;
            }
        }

        internal static void SaveAlbumCoverData(string audioFilePath, string destination, byte[] data)
            => Services.ExportService.WriteAllBytes(destination, data, new[] { audioFilePath });

        private void SaveAlbumCoverToFile(string audioFilePath)
        {
            var coverData = ExtractAlbumCoverBytes(audioFilePath);
            if (coverData == null)
            {
                ErrorDialog.Show("No Album Cover", "This file does not contain an album cover image.", this);
                return;
            }

            var (data, mime) = coverData.Value;
            string ext = mime switch
            {
                "image/png" => ".png",
                "image/bmp" => ".bmp",
                "image/gif" => ".gif",
                _ => ".jpg"
            };

            string defaultName = IOPath.GetFileNameWithoutExtension(audioFilePath) + "_cover" + ext;

            var dialog = new SaveFileDialog
            {
                Title = "Save Album Cover",
                FileName = defaultName,
                Filter = $"Image Files|*{ext}|All Files|*.*"
            };

            if (dialog.ShowDialog() == true)
            {
                try
                {
                    SaveAlbumCoverData(audioFilePath, dialog.FileName, data);
                }
                catch (Exception ex)
                {
                    ErrorDialog.Show("Save Error", $"Could not save album cover:\n{ex.Message}", this);
                }
            }
        }

        private void ViewAlbumCover_Click(object sender, RoutedEventArgs e)
        {
            if (FileGrid.SelectedItem is not AudioFileInfo file) return;

            try
            {
                var cover = ExtractAlbumCover(file.FilePath);
                if (cover == null)
                {
                    ErrorDialog.Show("No Album Cover", "This file does not contain an album cover image.", this);
                    return;
                }

                // Show in a popup window
                var window = new Window
                {
                    Title = $"Album Cover — {file.Artist} - {file.Title}".Trim(' ', '-', '—'),
                    Width = Math.Min(cover.PixelWidth + 40, 800),
                    Height = Math.Min(cover.PixelHeight + 60, 800),
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Owner = this,
                    Background = new SolidColorBrush(Color.FromRgb(30, 30, 30)),
                    ResizeMode = ResizeMode.CanResize
                };

                // Apply dark title bar
                window.SourceInitialized += (s, _) =>
                {
                    try
                    {
                        var hwnd = new WindowInteropHelper(window).Handle;
                        int darkMode = 1;
                        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
                        int color = 0x001E1E1E; // RGB(30,30,30) as COLORREF
                        DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref color, sizeof(int));
                    }
                    catch { }
                };

                var image = new System.Windows.Controls.Image
                {
                    Source = cover,
                    Stretch = System.Windows.Media.Stretch.Uniform,
                    Margin = new Thickness(10)
                };

                var saveBtn = new Button
                {
                    Content = "Save Cover...",
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Padding = new Thickness(12, 4, 12, 4),
                    Margin = new Thickness(0, 6, 10, 0),
                    Cursor = Cursors.Hand,
                    Background = new SolidColorBrush(Color.FromRgb(55, 55, 55)),
                    Foreground = Brushes.White,
                    BorderBrush = new SolidColorBrush(Color.FromRgb(80, 80, 80)),
                    FontFamily = new FontFamily("Segoe UI"),
                    FontSize = 12
                };
                string capturedPath = file.FilePath;
                saveBtn.Click += (_, _) => SaveAlbumCoverToFile(capturedPath);

                var stack = new DockPanel();
                DockPanel.SetDock(saveBtn, Dock.Top);
                stack.Children.Add(saveBtn);
                stack.Children.Add(image);

                window.Content = stack;
                window.ShowDialog();
            }
            catch (Exception ex)
            {
                ErrorDialog.Show("Error", $"Could not load album cover:\n{ex.Message}", this);
            }
        }

        // ═══════════════════════════════════════════
        //  Settings
        // ═══════════════════════════════════════════

        // SettingsWindow.xaml is ~2,900 lines across seven tabs, and InitializeComponent builds all
        // of them even though the TabControl only ever renders one — so constructing it on the click
        // is a visible stall. We hold the next instance ready instead.
        //
        // Deliberately NOT a Hide()/Show() reuse: SettingsWindow's constructor is where every
        // control is populated from ThemeManager, and settings also change from outside that window
        // (the feature-config overlay, the welcome dialog, Now Playing). Re-showing one instance
        // would show stale values. Handing out a freshly constructed window each time keeps the
        // existing "constructor loads current state" contract exactly as it is.
        private SettingsWindow? _pendingSettingsWindow;
        private int _pendingSettingsRevision;
        private DispatcherTimer? _settingsPrewarmTimer;
        private bool _mainWindowClosed;

        private void PreservePreloadAfterBookkeeping(int previousRevision)
        {
            // The Settings controls don't use scan totals or grid widths and order. Preserve
            // only a current snapshot across exactly one such write, never a concurrent edit.
            if (_pendingSettingsWindow != null && _pendingSettingsRevision == previousRevision
                && ThemeManager.SettingsRevision == unchecked(previousRevision + 1))
                _pendingSettingsRevision = unchecked(previousRevision + 1);
        }

        private void PrewarmAfterColumnSave(object? sender, EventArgs e)
        {
            if (_columnLayoutSaveTimer != null) _columnLayoutSaveTimer.Tick -= PrewarmAfterColumnSave;
            PrewarmSettingsWindow();
        }

        /// <summary>Pushes the saved Spatial Audio choices into the stream that is playing now.</summary>
        internal void ApplySpatialAudioSettings()
        {
            var spatial = _player.CurrentSpatialAudio;
            if (spatial == null) return;
            spatial.Enabled = ThemeManager.SpatialAudioEnabled;
            spatial.Strength = ThemeManager.SpatialAudioStrength;
        }

        private void PrewarmSettingsWindow()
        {
            if (_pendingSettingsWindow != null || _mainWindowClosed) return;
            // A startup layout save changes the settings revision. During a background
            // restore it can invalidate a window built at the first idle opportunity.
            if (_sessionOfferTask is { IsCompleted: false } && _columnLayoutSaveTimer is { IsEnabled: true } layout)
            {
                layout.Tick += PrewarmAfterColumnSave;
                return;
            }
            Dispatcher.InvokeAsync(() =>
            {
                // WPF registers a Window with Application.Windows in its constructor, and the
                // default ShutdownMode is OnLastWindowClose — so a pre-warmed window built after
                // the main window has gone would keep the process alive with nothing on screen.
                if (_mainWindowClosed || _pendingSettingsWindow != null) return;
                try
                {
                    int revision = ThemeManager.SettingsRevision;
                    _pendingSettingsWindow = new SettingsWindow();
                    _pendingSettingsRevision = revision;
                }
                catch (Exception ex) { if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex); }
            }, System.Windows.Threading.DispatcherPriority.Background);
        }

        /// <summary>
        /// Builds the next Settings window a second after this one closed. Construction blocks the UI
        /// thread for several frames, so doing it straight away froze the close fade halfway.
        /// </summary>
        private void SchedulePrewarmSettingsWindow()
        {
            _settingsPrewarmTimer?.Stop();
            var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) => { timer.Stop(); PrewarmSettingsWindow(); };
            _settingsPrewarmTimer = timer;
            timer.Start();
        }

        /// <summary>
        /// Hands back a SettingsWindow whose controls reflect the *current* settings. The pre-built
        /// instance is only reusable while nothing has changed since it was constructed — the whole
        /// control state is loaded in its constructor, so a setting toggled from Now Playing or the
        /// feature-config overlay in the meantime would otherwise show the old value.
        /// </summary>
        private SettingsWindow TakeSettingsWindow()
        {
            if (_columnLayoutSaveTimer != null) _columnLayoutSaveTimer.Tick -= PrewarmAfterColumnSave;
            _settingsPrewarmTimer?.Stop();
            var pending = _pendingSettingsWindow;
            _pendingSettingsWindow = null;

            if (pending != null && _pendingSettingsRevision == ThemeManager.SettingsRevision)
                return pending;

            // Stale (or nothing warmed yet) — throw it away and build against today's values.
            if (pending != null)
            {
                try { pending.Close(); } catch { }
            }
            return new SettingsWindow();
        }

        private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings(tabIndex: null);

        // The Analysis tab holds AI Detection, where COSMIC is set up; scroll its controls into view.
        private void OpenSettingsAtAiDetection() => OpenSettings(tabIndex: 2, cosmicInView: true);

        private void OpenSettings(int? tabIndex, bool cosmicInView = false, string? category = null)
        {
            var settingsWindow = TakeSettingsWindow();
            settingsWindow.Owner = this;
            if (tabIndex is int tab && tab < settingsWindow.SettingsTabControl.Items.Count)
                settingsWindow.SelectLegacyCategory(tab);
            if (category != null) settingsWindow.SelectCategory(category);
            if (cosmicInView)
                settingsWindow.ContentRendered += (_, _) => settingsWindow.Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Loaded,
                    () => settingsWindow.ChkCosmicAskEachScan.BringIntoView());
            // If the NP screen is showing with ColorMatch on, tint Settings to match it —
            // unless the user has independently turned Settings ColorMatch off.
            if (ThemeManager.SettingsColorMatchEnabled && NpTryGetSettingsColorMatchBrushes(out var cmBrushes))
                settingsWindow.ApplyColorMatchTint(cmBrushes);
            bool normalizationBefore = ThemeManager.AudioNormalization;
            settingsWindow.ShowDialog();
            if (_mainWindowClosed) return;

            bool showPrivacy = settingsWindow.RequestPrivacyOnClose;
            bool showCosmicNotice = settingsWindow.RequestCosmicNoticeOnClose;

            // Build the next one once the close fade is over.
            SchedulePrewarmSettingsWindow();

            // Playback, Discord and scrobbling follow the new settings straight away.
            try
            {
                ChkEqEnabled.IsChecked = ThemeManager.EqualizerEnabled;

                // Sync Discord RPC state
                if (ThemeManager.DiscordRpcEnabled && !string.IsNullOrWhiteSpace(ThemeManager.DiscordRpcClientId))
                {
                    if (!_discord.IsEnabled)
                        _discord.Enable();
                    else
                        _discord.Enable();
                }
                else if (_discord.IsEnabled)
                    _discord.Disable();

                // Sync spatial audio state
                ApplySpatialAudioSettings();

                ApplySettingsNormalizationChange(normalizationBefore);

                // Sync scrobbler state from settings
                ApplyScrobbleSettings();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Settings_Click refresh] {ex}");
            }

            // Redrawing the main window takes several frames, so it waits for the close fade.
            UiMotion.AfterCloseFade(() => RefreshAfterSettings(settingsWindow.RequestedGuidance, showPrivacy, showCosmicNotice));
        }

        private void RefreshAfterSettings(GuidanceMode? requestedGuidance, bool showPrivacy, bool showCosmicNotice)
        {
            if (_mainWindowClosed) return;
            try
            {
                UpdateServiceButtonLabels();
                ApplyThemeTitleBar();
                UpdateShuffleUI();
                UpdateLoopUI();
                _eqSliderTemplateCache = null;
                InitializeEqualizerSliders();
                UpdateScrobbleWidgetVisual();
                ApplyColumnVisibility();
                NpUpdateCrossfadeIcon();
                NpUpdateAutoPlayIcon();

                // Settings can change theme / playbar theme / ColorMatch toggle. Re-apply NP
                // ColorMatch so the Now Playing screen reflects the change (and, when ColorMatch
                // is on, stays album-colored rather than picking up the new theme).
                NpResetColorMatchCaches();
                NpApplyColorMatchMode();
                NpRenderPlaybarStyle();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Settings_Click refresh] {ex}");
            }

            if (requestedGuidance is { } guidance)
                Dispatcher.InvokeAsync(() => PresentGuidance(guidance), DispatcherPriority.Loaded);

            // Show the COSMIC overlays AFTER all refresh is done — defer to next UI cycle so the
            // SettingsWindow is fully closed and focus is restored.
            if (showPrivacy || showCosmicNotice)
            {
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
                {
                    try
                    {
                        if (showPrivacy) ShowCosmicPrivacyOverlay();
                        else ShowCosmicNotice();
                    }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[COSMIC overlay] {ex}"); }
                });
            }
        }

        // Mini Player (MiniPlayer_Click, RefreshVisualizerOwnershipAfterMiniChange) lives in
        // MainWindow.WindowState.cs.

        // ═══════════════════════════════════════════
        //  Queue
        // ═══════════════════════════════════════════

        // The Queue window while it is open, so a track change can refresh its Up Next preview.
        private QueueWindow? _openQueueWindow;

        private void Queue_Click(object sender, RoutedEventArgs e)
        {
            var queueWindow = new QueueWindow(_queue, GetUpNextTracks) { Owner = this };
            if (ThemeManager.QueueColorMatchEnabled && ThemeManager.MainColorMatchEnabled && _mainAlbumPrimary != default)
            {
                var tertiary = _mainAlbumTertiary == default ? _mainAlbumSecondary : _mainAlbumTertiary;
                var background = Color.FromRgb(18, 22, 30);
                queueWindow.ApplyColorMatch(_mainAlbumPrimary, _mainAlbumSecondary, tertiary, background);
            }
            _openQueueWindow = queueWindow;
            try { queueWindow.ShowDialog(); }
            finally { _openQueueWindow = null; }
            if (_npVisible) NpUpdateQueuePopup();
        }

        private List<AudioFileInfo> GetUpNextTracks()
        {
            return GetUpcomingTracks(3);
        }



        private void AddToQueue_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileGrid.SelectedItems.Cast<AudioFileInfo>().Where(f => f.Status != AudioStatus.Corrupt).ToList();
            if (selected.Count == 0) return;
            foreach (var file in selected)
                _queue.Add(file);
            StatusText.Text = $"Added {DisplayText.Count(selected.Count, "file")} to queue ({_queue.Count} in queue)";
            if (_npVisible) NpUpdateQueuePopup();
        }

        // ═══════════════════════════════════════════
        //  Favorites
        // ═══════════════════════════════════════════

        private void ContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            RestoreReportMenuState();
            int count = FileGrid.SelectedItems.Count;
            bool anyFav = false, allFav = count > 0;
            foreach (AudioFileInfo file in FileGrid.SelectedItems)
            {
                anyFav |= file.IsFavorite;
                allFav &= file.IsFavorite;
                if (anyFav && !allFav) break;
            }
            if (sender is ContextMenu menu)
            {
                foreach (var item in menu.Items.OfType<MenuItem>()) item.IsEnabled = count > 0;
                ApplyReportMenuAvailability(menu);
                ApplyPendingLocalAiMenuAvailability(menu);
            }
            MenuToggleFavorite.Header = allFav ? "Remove from Favorites" : anyFav ? "Toggle Favorites" : "Add to Favorites";
            MenuFavMoveUp.Visibility   = (count == 1 && anyFav) ? Visibility.Visible : Visibility.Collapsed;
            MenuFavMoveDown.Visibility = (count == 1 && anyFav) ? Visibility.Visible : Visibility.Collapsed;
            UpdateFileMenuHeaders();
        }

        private void ToggleFavorite_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileGrid.SelectedItems.Cast<AudioFileInfo>().ToList();
            if (selected.Count == 0) return;
            FavoritesService.ToggleRange(selected);
            RefreshFavoriteRows();
        }

        private void StarCell_Click(object sender, MouseButtonEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is AudioFileInfo file)
            {
                FavoritesService.Toggle(file);
                RefreshFavoriteRows();
            }
        }

        private void MoveFavoriteUp_Click(object sender, RoutedEventArgs e)
        {
            if (FileGrid.SelectedItem is not AudioFileInfo file) return;
            FavoritesService.MoveUp(file, _files);
            RefreshFavoriteRows();
        }

        private void MoveFavoriteDown_Click(object sender, RoutedEventArgs e)
        {
            if (FileGrid.SelectedItem is not AudioFileInfo file) return;
            FavoritesService.MoveDown(file, _files);
            RefreshFavoriteRows();
        }

        private void RefreshFavoriteRows()
        {
            FavoritesService.Apply(_files);
            RefreshFavoriteSort();
        }

        public void RefreshFavoriteSort()
        {
            if (_filteredView == null) return;
            // Deferring view settings is safe; source additions must never occur inside this scope.
            // The favourites order replaces any header-click sort, so its arrows go too.
            foreach (var column in FileGrid.Columns) column.SortDirection = null;
            using (_filteredView.DeferRefresh())
            {
                _filteredView.SortDescriptions.Clear();
                _filteredView.SortDescriptions.Add(new SortDescription(nameof(AudioFileInfo.IsFavorite), ListSortDirection.Descending));
                _filteredView.SortDescriptions.Add(new SortDescription(nameof(AudioFileInfo.FavoriteOrder), ListSortDirection.Ascending));
            }
        }

        // ═══════════════════════════════════════════
        //  File Operations
        // ═══════════════════════════════════════════

        private void QuickRename_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileGrid.SelectedItems.OfType<AudioFileInfo>().ToList();
            var pathChanges = new List<(string Source, string Destination)>();
            // Counted like RunAutoRename/CopyToFolder: a locked or permission-denied file used to
            // be swallowed entirely, so renaming 5 files with 2 failures reported "Renamed 3" —
            // and 0 successes reported nothing at all, making the click look like a no-op.
            int count = 0, skipped = 0, failed = 0, cueKept = 0, review = 0;
            var references = new CueReferenceIndex();
            foreach (var file in selected)
            {
                if (file.IsCueVirtualTrack) { skipped++; continue; }

                // Naming lives in Core (RenameNaming) so the Avalonia menu produces the same
                // names; null means this file lacks the bitrate the pattern needs.
                string? newName = RenameNaming.QuickRenameFileName(file, ThemeManager.RenamePatternIndex, out bool needsReview);
                if (needsReview) review++;
                if (newName == null) { skipped++; continue; }
                if (references.Find(file.FilePath) != null) { cueKept++; continue; }

                string dir = IOPath.GetDirectoryName(file.FilePath) ?? "";
                string newPath = IOPath.Combine(dir, newName);
                try
                {
                    if (FileRenamer.Rename(file.FilePath, newPath) != RenameOutcome.Renamed) { skipped++; continue; }
                    pathChanges.Add(ApplyAudioPathChange(file, newPath));
                    count++;
                }
                catch (Exception ex)
                {
                    failed++;
                    if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex);
                }
            }
            PersistAudioPathChanges(pathChanges);
            if (selected.Count > 0)
                StatusText.Text = (failed > 0
                    ? $"Renamed {DisplayText.Count(count, "file")}, {skipped} skipped, {failed} failed."
                    : $"Renamed {DisplayText.Count(count, "file")}, {skipped} skipped.") + CueKeptNote(cueKept)
                    + (review == 0 ? "" : $" Review existing bitrate labels on {DisplayText.Count(review, "file")}.");
        }

        /// <summary>Status suffix for cue images a rename or move left alone.</summary>
        private static string CueKeptNote(int count) => count == 0 ? ""
            : $" {DisplayText.Count(count, "file")} left in place because a cue sheet may use {(count == 1 ? "it" : "them")}.";

        private void AutoRenameArtistTitle_Click(object sender, RoutedEventArgs e)
            => RunAutoRename(artistFirst: true);

        private void AutoRenameTitleArtist_Click(object sender, RoutedEventArgs e)
            => RunAutoRename(artistFirst: false);

        /// <summary>
        /// Auto-renames selected files to a canonical "Artist - Title.ext" or "Title - Artist.ext"
        /// using tag metadata as the source of truth (NOT the existing filename). This is robust to
        /// already-correct filenames (skipped untouched), filenames with leading track numbers
        /// (preserved), and filenames containing extra dashes (rebuilt cleanly from tags).
        /// Files without artist or title tags are skipped — never guessed.
        /// </summary>
        private void RunAutoRename(bool artistFirst)
        {
            var pathChanges = new List<(string Source, string Destination)>();
            var selected = FileGrid.SelectedItems.OfType<AudioFileInfo>().ToList();
            int renamed = 0, skipped = 0, failed = 0, cueKept = 0;
            var references = new CueReferenceIndex();
            foreach (var f in selected)
            {
                if (f.IsCueVirtualTrack) { skipped++; continue; }

                // Naming lives in Core (RenameNaming); null means missing tags or already
                // in the target form, both of which are skips.
                string? desiredFull = RenameNaming.AutoRenameFileName(f, artistFirst);
                if (desiredFull == null) { skipped++; continue; }
                if (references.Find(f.FilePath) != null) { cueKept++; continue; }

                string dir = IOPath.GetDirectoryName(f.FilePath) ?? "";
                string newPath = IOPath.Combine(dir, desiredFull);
                try
                {
                    // A different file already owning that name comes back as TargetExists.
                    if (FileRenamer.Rename(f.FilePath, newPath) != RenameOutcome.Renamed)
                    {
                        skipped++; continue;
                    }
                    pathChanges.Add(ApplyAudioPathChange(f, newPath));
                    renamed++;
                }
                catch { failed++; }
            }

            PersistAudioPathChanges(pathChanges);
            string note = artistFirst ? "Artist - Title" : "Title - Artist";
            StatusText.Text = (failed > 0
                ? $"Auto rename ({note}): {renamed} renamed, {skipped} skipped, {failed} failed."
                : $"Auto rename ({note}): {renamed} renamed, {skipped} skipped.") + CueKeptNote(cueKept);
        }

        private static string SanitizeForFilename(string s) => RenameNaming.SanitizeForFilename(s);

        internal (string Source, string Destination) ApplyAudioPathChange(AudioFileInfo file, string newPath)
        {
            string oldPath = file.FilePath;
            foreach (var queued in _queue)
            {
                if (!ReferenceEquals(queued, file) && string.Equals(queued.FilePath, oldPath, StringComparison.OrdinalIgnoreCase))
                    SetAudioPath(queued, newPath);
            }
            SetAudioPath(file, newPath);
            return (oldPath, newPath);
        }

        private static void SetAudioPath(AudioFileInfo file, string path)
        {
            file.FileName = IOPath.GetFileName(path);
            file.FolderPath = IOPath.GetDirectoryName(path) ?? file.FolderPath;
            file.FilePath = path;
        }

        private void PersistAudioPathChanges(List<(string Source, string Destination)> changes)
        {
            if (changes.Count == 0) return;
            FavoritesService.MigratePaths(changes);
            if (_mainWindowClosed) return;
            FavoritesService.Apply(_files);
            FavoritesService.Apply(_queue);
        }

        private bool _folderTransferRunning;

        private async void CopyToFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_folderTransferRunning) return;
            var selected = FileGrid.SelectedItems.OfType<AudioFileInfo>()
                               .Where(f => !f.IsCueVirtualTrack).Select(f => f.FilePath).ToArray();
            if (selected.Length == 0) return;
            var dlg = new OpenFolderDialog
            {
                Title = "Select destination folder",
                FolderName = ThemeManager.DefaultCopyFolder
            };
            if (dlg.ShowDialog() != true) return;
            string dest = dlg.FolderName;
            _folderTransferRunning = true;
            try
            {
                StatusText.Text = $"Copying {DisplayText.Count(selected.Length, "file")}...";
                IProgress<(int Done, string Name)> progress = new Progress<(int Done, string Name)>(item =>
                {
                    if (!_mainWindowClosed && _folderTransferRunning)
                        StatusText.Text = $"Copying {item.Done}/{selected.Length}: {item.Name}";
                });
                var (count, skipped, failed) = await Task.Run(() =>
                {
                    int copied = 0, existing = 0, errors = 0;
                    for (int i = 0; i < selected.Length; i++)
                    {
                        string source = selected[i];
                        string name = IOPath.GetFileName(source);
                        try
                        {
                            string target = IOPath.Combine(dest, name);
                            if (File.Exists(target)) existing++;
                            else
                            {
                                using var mutation = AudioFileMutationGuard.AcquireWrite(target);
                                if (FileRenamer.TryCopyWithoutOverwrite(source, target)) copied++;
                                else existing++;
                            }
                        }
                        catch { errors++; }
                        progress.Report((i + 1, name));
                    }
                    return (copied, existing, errors);
                });
                if (!_mainWindowClosed)
                    StatusText.Text = $"Copied {DisplayText.Count(count, "file")} to {dest}"
                        + (skipped > 0 ? $" ({skipped} already there)" : "")
                        + (failed > 0 ? $" ({failed} failed)" : "");
            }
            finally { _folderTransferRunning = false; }
        }

        private async void MoveToFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_folderTransferRunning) return;
            var candidates = FileGrid.SelectedItems.OfType<AudioFileInfo>()
                               .Where(f => !f.IsCueVirtualTrack).Select(file => (File: file, Source: file.FilePath)).ToArray();
            // A cue image moved without its sheet leaves the sheet and its tracks pointing at nothing.
            var references = new CueReferenceIndex();
            var selected = candidates.Where(item => references.Find(item.Source) == null).ToArray();
            int cueKept = candidates.Length - selected.Length;
            if (selected.Length == 0)
            {
                if (cueKept > 0) StatusText.Text = "Nothing moved." + CueKeptNote(cueKept);
                return;
            }
            var dlg = new OpenFolderDialog
            {
                Title = "Select destination folder",
                FolderName = ThemeManager.DefaultMoveFolder
            };
            if (dlg.ShowDialog() != true) return;
            string dest = dlg.FolderName;
            _folderTransferRunning = true;
            int count = 0, failed = 0, skipped = 0;
            var pathChanges = new List<(string Source, string Destination)>();
            try
            {
                StatusText.Text = $"Moving {DisplayText.Count(selected.Length, "file")}...";
                for (int i = 0; i < selected.Length && !_mainWindowClosed; i++)
                {
                    var (file, source) = selected[i];
                    string name = IOPath.GetFileName(source);
                    string target = IOPath.Combine(dest, name);
                    RenameOutcome outcome;
                    try { outcome = await Task.Run(() => MoveFileToFolder(source, target)); }
                    catch
                    {
                        failed++;
                        outcome = RenameOutcome.Unchanged;
                    }

                    if (outcome == RenameOutcome.Renamed)
                    {
                        count++;
                        pathChanges.Add(ApplyAudioPathChange(file, target));
                        if (!_mainWindowClosed) _files.Remove(file);
                    }
                    else if (outcome == RenameOutcome.TargetExists) skipped++;
                    if (!_mainWindowClosed) StatusText.Text = $"Moving {i + 1}/{selected.Length}: {name}";
                }
                if (!_mainWindowClosed)
                    StatusText.Text = $"Moved {DisplayText.Count(count, "file")} to {dest}"
                        + (skipped > 0 ? $" ({skipped} skipped — name already exists there)" : "")
                        + (failed > 0 ? $" ({failed} failed)" : "") + CueKeptNote(cueKept);
            }
            finally
            {
                _folderTransferRunning = false;
                PersistAudioPathChanges(pathChanges);
            }
        }

        internal static RenameOutcome MoveFileToFolder(string source, string target) =>
            FileRenamer.MoveToFolder(source, target);

        private void SaveToPlaylist_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileGrid.SelectedItems.OfType<AudioFileInfo>()
                               .Where(f => !f.IsCueVirtualTrack).ToList();
            if (selected.Count == 0)
                selected = _files.Where(f => !f.IsCueVirtualTrack).ToList();
            if (selected.Count == 0) return;

            var dlg = new SaveFileDialog
            {
                Title = "Save Playlist",
                Filter = "M3U Playlist|*.m3u|Extended M3U|*.m3u8",
                DefaultExt = "m3u"
            };
            if (!string.IsNullOrWhiteSpace(ThemeManager.DefaultPlaylistFolder) && Directory.Exists(ThemeManager.DefaultPlaylistFolder))
                dlg.InitialDirectory = ThemeManager.DefaultPlaylistFolder;
            if (dlg.ShowDialog() != true) return;

            var lines = new List<string> { "#EXTM3U" };
            foreach (var file in selected)
            {
                lines.Add($"#EXTINF:{(int)file.DurationSeconds},{file.Artist} - {file.Title}");
                lines.Add(file.FilePath);
            }
            try
            {
                Services.ExportService.WriteAllLines(dlg.FileName, lines,
                    selected.Select(f => f.FilePath), System.Text.Encoding.UTF8);
                StatusText.Text = $"Playlist saved: {dlg.FileName} ({selected.Count} tracks)";
            }
            catch (Exception ex)
            {
                ErrorDialog.Show("Save Error", $"Error saving playlist:\n{ex.Message}", this);
            }
        }

        // Animated waveform visualization (DrawWaveformBackground, Start/StopWaveformAnimation,
        // WaveformCanvas_SizeChanged, the render loop, and playbar-anim rendering) lives in
        // MainWindow.Waveform.cs.

        // ═══════════════════════════════════════════
        //  Animation Occlusion Pause
        // ═══════════════════════════════════════════
        // Window activate/deactivate/state-change handlers, the occlusion-check timer, the
        // other-app-fullscreen P/Invoke + structs, and IsAnotherAppFullscreen live in
        // MainWindow.WindowState.cs. PauseAnimations/ResumeAnimations stay here because they
        // bridge window-state, waveform, visualizer, and NP work.

        private void PauseAnimations(bool pauseNowPlayingWork = true)
        {
            EnsurePlaybarAnimRendering(false);
            if (pauseNowPlayingWork || !IsNowPlayingUiActive())
                SuspendVisualizer();
            StopWaveformAnimation();

            if (pauseNowPlayingWork && _npVisible)
            {
                NpSuspendVisibleWork(markPendingRefresh: true);
            }
        }

        private void ResumeAnimations(bool resumeNowPlayingWork = true)
        {
            if (_isResumingAnimations) return;
            _isResumingAnimations = true;
            try
            {
                if (resumeNowPlayingWork && IsNowPlayingUiActive())
                {
                    // Idempotent: if NP is already Active with its update timer running, there's
                    // nothing frozen to recover — skip the (expensive) lyric resync/rebuild.
                    bool alreadyRunning = _npLifecycleState == NpLifecycleState.Active
                        && _npUpdateTimer is { IsEnabled: true }
                        && !_npPendingVisibleRefresh;
                    if (!alreadyRunning)
                        NpResumeVisibleWork(forceReloadLyrics: _npPendingVisibleRefresh, forceLyricResync: true);
                }
                else
                {
                    FlushDeferredSpectrogram();
                    RenderPlaybarAnim();
                    if (!_npVisible && _visualizerMode && (_player.IsPlaying || _player.IsPaused))
                        StartVisualizer();
                    if (!_npVisible && _waveformData.Length > 0)
                        StartWaveformAnimation();
                }
            }
            finally
            {
                _isResumingAnimations = false;
            }
        }

        // IsAnotherAppFullscreen lives in MainWindow.WindowState.cs.
        // The waveform render loop (WaveformAnimation_Tick, RenderWaveformCanvas, GenerateWaveformData,
        // GetCurrentBassEnergy, the playbar-anim rendering, and waveform helpers) lives in
        // MainWindow.Waveform.cs.

        // Audio Visualizer + Spectrogram Scale - see Spectrogram.cs
        // ═══════════════════════════════════════════
        //  Export Results
        // ═══════════════════════════════════════════

        private void ExportDropdown_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button btn && btn.ContextMenu != null)
            {
                btn.ContextMenu.PlacementTarget = btn;
                btn.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                btn.ContextMenu.IsOpen = !btn.ContextMenu.IsOpen;
            }
        }

        private async void ExportResults_Click(object sender, RoutedEventArgs e)
            => await ExportResultsAsync(ExportScope.All);

        /// <summary>
        /// Extracts the current DataGrid column layout (order, visibility, header text, binding path).
        /// </summary>
        private List<ExportColumnInfo> GetCurrentColumnLayout()
        {
            var result = new List<ExportColumnInfo>();
            foreach (var col in FileGrid.Columns)
            {
                string header = "";
                string bindingPath = "";

                if (col.Header is string headerStr)
                    header = headerStr;

                // Extract binding path from the column
                if (col is DataGridBoundColumn boundCol && boundCol.Binding is Binding binding)
                {
                    bindingPath = binding.Path?.Path ?? "";
                }
                else if (col is DataGridTemplateColumn templateCol)
                {
                    // Use SortMemberPath for template columns
                    bindingPath = templateCol.SortMemberPath ?? "";
                    if (string.IsNullOrEmpty(bindingPath))
                        bindingPath = header; // fallback to header
                }

                if (string.IsNullOrEmpty(bindingPath))
                    bindingPath = header;

                result.Add(new ExportColumnInfo
                {
                    Header = header,
                    BindingPath = bindingPath,
                    DisplayIndex = col.DisplayIndex,
                    IsVisible = col.Visibility == Visibility.Visible
                });
            }
            return result;
        }

    }
}
