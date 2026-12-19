using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class OnboardingWindow : Window
{
    private readonly GuidanceMode _mode;
    private readonly Dictionary<string, bool> _originalScans;
    private readonly bool _originalOffline, _originalStats, _originalCrash, _originalUpdates;
    private readonly bool _originalHiResUpsampling;
    private readonly string[] _steps;
    private int _step;
    private bool _configureOnline;
    public Dictionary<string, bool> ScanChoices { get; }
    public bool Offline { get; private set; }
    public bool Stats { get; private set; }
    public bool CrashLogging { get; private set; }
    public bool CheckForUpdates { get; private set; }
    public bool FlagHiResUpsamplingAsFake { get; set; }
    public bool StartTour { get; private set; }
    public string? RequestedSettingsCategory { get; private set; }

    public OnboardingWindow(GuidanceMode mode)
    {
        _mode = mode;
        InitializeComponent();
        WindowWorkArea.Attach(this);
        ThemedTitleBar.Attach(this);
        MaxWidth = Math.Max(320, SystemParameters.WorkArea.Width - 24);
        MaxHeight = Math.Max(320, SystemParameters.WorkArea.Height - 24);
        MinWidth = Math.Min(MinWidth, MaxWidth); MinHeight = Math.Min(MinHeight, MaxHeight);
        Width = Math.Min(Width, MaxWidth); Height = Math.Min(Height, MaxHeight);
        Title = mode == GuidanceMode.FirstRun ? "Welcome to AudioAuditor" : "What's new in AudioAuditor";
        SkipAllButton.Content = mode == GuidanceMode.FirstRun ? "Skip setup" : "Skip the tour";
        if (mode == GuidanceMode.Update) SkipStepButton.Content = "Skip this page";
        _steps = mode == GuidanceMode.FirstRun ? new[] { "Welcome", "Pick your checks", "Privacy", "All set" }
            : new[] { "Easier to get around", "Clearer results", "More to explore" };
        if (mode == GuidanceMode.FirstRun)
            _steps = _steps.Take(1).Concat(new[] { "Reading results" }).Concat(_steps.Skip(1)).ToArray();
        _originalScans = new[] { "Clipping", "Fake Stereo", "MQA", "Resolution", "BPM", "DR", "True Peak", "LUFS", "Silence", "8D", "HDCD", "AI", "Rip Log", "Integrity", "Audio Defects" }
            .ToDictionary(header => header, ThemeManager.IsAnalysisColumnEnabled);
        _originalScans["MDCT"] = ThemeManager.MdctAlignmentCheckEnabled;
        _originalScans["Experimental AI"] = ThemeManager.ExperimentalAiDetection;
        ScanChoices = new(_originalScans);
        Offline = _originalOffline = ThemeManager.OfflineModeEnabled;
        Stats = _originalStats = ThemeManager.StatsCollectionEnabled;
        CrashLogging = _originalCrash = ThemeManager.CrashLoggingEnabled;
        CheckForUpdates = _originalUpdates = ThemeManager.CheckForUpdates;
        FlagHiResUpsamplingAsFake = _originalHiResUpsampling = ThemeManager.FlagHiResUpsamplingAsFake;
        ShowStep();
    }

    private void ShowStep()
    {
        StepRail.Children.Clear(); StepContent.Children.Clear();
        for (int i = 0; i < _steps.Length; i++)
        {
            bool current = i == _step, done = i < _step;
            var number = new TextBlock { Text = done ? "✓" : (i + 1).ToString(), FontSize = 12, FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            number.SetResourceReference(TextBlock.ForegroundProperty, current || done ? "AccentColor" : "TextMuted");
            var badge = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Child = number,
                BorderThickness = new Thickness(current ? 2 : 1), VerticalAlignment = VerticalAlignment.Center };
            badge.SetResourceReference(Border.BorderBrushProperty, current || done ? "AccentColor" : "BorderColor");
            var label = new TextBlock { Text = _steps[i], FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0), FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal };
            label.SetResourceReference(TextBlock.ForegroundProperty, current ? "TextPrimary" : "TextMuted");
            var row = new DockPanel(); DockPanel.SetDock(badge, Dock.Left); row.Children.Add(badge); row.Children.Add(label);
            var item = new Border { Child = row, Padding = new Thickness(8, 9, 8, 9), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 0, 4) };
            if (current) item.SetResourceReference(Border.BackgroundProperty, "InputBg");
            StepRail.Children.Add(item);
        }
        StepCounter.Text = $"Step {_step + 1} of {_steps.Length}";
        StepProgress.Children.Clear();
        for (int i = 0; i < _steps.Length; i++)
        {
            var segment = new Border { Height = 4, Width = 36, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 6, 0) };
            segment.SetResourceReference(Border.BackgroundProperty, i <= _step ? "AccentColor" : "BorderColor");
            StepProgress.Children.Add(segment);
        }
        BackButton.IsEnabled = _step > 0;
        NextButton.Content = _step == _steps.Length - 1 ? (_mode == GuidanceMode.Update ? "Done" : "Finish") : "Next";
        if (_mode == GuidanceMode.FirstRun) ShowSetupStep(); else ShowUpdateStep();
        StepScroller.ScrollToTop();
    }

    private void SetText(string title, string description) { StepTitle.Text = title; StepDescription.Text = description; }
    private void Note(string title, string text)
    {
        var stack = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };
        stack.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var body = new TextBlock { Text = text, FontSize = 13.5, LineHeight = 22, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        body.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary"); stack.Children.Add(body);
        var bar = new Border { Width = 4, CornerRadius = new CornerRadius(7, 0, 0, 7) };
        bar.SetResourceReference(Border.BackgroundProperty, "AccentColor");
        var inner = new DockPanel(); DockPanel.SetDock(bar, Dock.Left); inner.Children.Add(bar); inner.Children.Add(stack);
        var panel = new Border { Child = inner, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 12) };
        panel.SetResourceReference(Border.BackgroundProperty, "InputBg");
        panel.SetResourceReference(Border.BorderBrushProperty, "BorderColor");
        StepContent.Children.Add(panel);
    }
    private CheckBox Choice(string label, bool selected, Action<bool> changed)
    {
        var check = new CheckBox { IsChecked = selected, Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap } };
        check.Checked += (_, _) => changed(true); check.Unchecked += (_, _) => changed(false); return check;
    }
    private void SettingsLink(string title, string category)
    {
        var button = new Button { Content = title, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 4) };
        button.Click += (_, _) => { RequestedSettingsCategory = category; DialogResult = false; };
        StepContent.Children.Add(button);
    }

    private void ScanGroup(string title, string description, params string[] keys)
    {
        Note(title, description);
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        foreach (string key in keys)
        {
            string label = key switch
            {
                "BPM" => "Detect BPM", "DR" => "Dynamic range", "LUFS" => "Integrated loudness (LUFS)",
                "True Peak" => "True peak", "AI" => "Local AI provenance detection",
                "Experimental AI" => "Aggressive AI detection (spectral, more false positives)",
                "Rip Log" => "CD rip log", "Integrity" => "Deep integrity verification",
                "MDCT" => "Deep transcode check (MDCT)", "Resolution" => "Bit depth and hi-res check",
                "8D" => "8D mix detection", "Fake Stereo" => "Fake stereo", "Audio Defects" => "Suspected audio defects (clicks, dropouts)", _ => key
            };
            if (AnalysisCostTable.Find(key == "Audio Defects" ? "Defects" : key) is { } cost)
                label += $"  ·  {AnalysisCostTable.TierLabel(cost.Tier).ToLowerInvariant()}";
            grid.Children.Add(Choice(label, ScanChoices[key], value => ScanChoices[key] = value));
        }
        StepContent.Children.Add(grid);
    }

    private void ShowSetupStep()
    {
        if (_step == 1) { ShowUnderstandingResults(); return; }
        switch (SetupContentStep)
        {
            case 0:
                SetText("Your first scan", "AudioAuditor checks the format of each track and looks for signs that it was converted from a lower-quality source.");
                Note("Add music", "Click Add in the toolbar, or drag files and folders into the window. Scanning starts as soon as supported audio is added.");
                Note("Setup options", "Choose which checks to run and which services can go online. Skip setup to keep your current settings.");
                break;
            case 1:
                SetText("Choose what to measure.", "Every scan checks quality and format. The labels show how much time each extra check usually adds. You can change these choices in Settings > Analysis.");
                ScanGroup("Quick checks", "These checks add little time and are on by default for new installations.", "Clipping", "Fake Stereo", "MQA", "Resolution");
                ScanGroup("Extra measurements", "Silence, dynamic range and 8D can share a pass through the track. Loudness and true peak take longer, and BPM is the slowest in this group. HDCD requires FFmpeg.", "BPM", "LUFS", "True Peak", "DR", "Silence", "8D", "HDCD");
                ScanGroup("Additional checks", "Integrity, audio defects and deep transcode checks can take a while. Local AI scan times depend on the installed models. If you skip slower checks during a large import, select the tracks later and click Refresh.", "Integrity", "Audio Defects", "MDCT", "AI", "Experimental AI", "Rip Log");
                Note("Strict hi-res verdict", "Likely 44.1/48 kHz upsampling in a hi-res lossless file is marked FAKE. Turn this off to keep it as separate Resolution evidence instead. This applies to new scans and reanalysis.");
                StepContent.Children.Add(Choice("Flag likely hi-res upsampling as FAKE", FlagHiResUpsamplingAsFake, value => FlagHiResUpsamplingAsFake = value));
                break;
            case 2:
                SetText("Keep control of your privacy.", "These are your current settings. You can change them any time in Settings.");
                StepContent.Children.Add(Choice("Use offline mode", Offline, value => Offline = value));
                StepContent.Children.Add(Choice("Check for updates", CheckForUpdates, value => CheckForUpdates = value));
                StepContent.Children.Add(Choice("Keep local listening and analysis stats", Stats, value => Stats = value));
                StepContent.Children.Add(Choice("Save local crash logs", CrashLogging, value => CrashLogging = value));
                Note("Online AI checks", "These are optional and off by default. Your audio stays on your computer unless you choose to connect one.");
                StepContent.Children.Add(Choice("Open online provider settings after setup", _configureOnline, value => _configureOnline = value));
                break;
            default:
                SetText("Save your choices", "Choose Finish to apply these settings. Skip setup leaves your previous settings in place.");
                Note("Reading BPM", "Reported BPM comes from the tags. Detected BPM follows the beat. If one is twice the other, try counting every other beat before changing the tag.");
                Note("Checking a result", "Right-click a track and choose Analyze / Identify > View Quality Details. Hover over Integrity to see which checks ran.");
                StepContent.Children.Add(Choice("Show me around the app", StartTour, value => StartTour = value));
                break;
        }
    }

    private void ShowUpdateStep()
    {
        switch (_step)
        {
            case 0:
                SetText("Finding your way around", "Your theme, columns and playback settings carry over.");
                Note("Keyboard shortcuts", "Use F6 or Shift+F6 to switch areas and Tab or Shift+Tab to move within one. Ctrl+O adds files, Ctrl+Shift+O adds a folder and Ctrl+, opens Settings. Custom file shortcuts take priority in the library.");
                Note("Add music", "Use Add to pick files or folders. When the window is narrow, extra toolbar buttons move into the More menu.");
                Note("Find your settings", "Now Playing, Performance and Keyboard Shortcuts each have their own page in Settings. Audio options are under Playback & Audio, and file options are under Files & Cache.");
                SettingsLink("Open Settings", "appearance");
                break;
            case 1:
                SetText("Reading scan results", "Reported BPM shows the tempo in the tags. Detected BPM shows the estimate from the audio. A question mark means the estimate is uncertain.");
                Note("Check for damaged files", "Turn on full-file integrity checks for new scans, or select files and choose Verify Integrity. Hover over a result to see which checks ran and what they can't tell you.");
                Note("Checking a flagged track", "Open Quality Details for the rule that triggered a label. Open AI Evidence to check for watermarks and other signs of AI generation.");
                Note("Strict hi-res verdict", "Likely 44.1/48 kHz upsampling is marked FAKE in Quality. Turn this off to keep it as separate Resolution evidence.");
                StepContent.Children.Add(Choice("Flag likely hi-res upsampling as FAKE", FlagHiResUpsamplingAsFake, value => FlagHiResUpsamplingAsFake = value));
                SettingsLink("Open Analysis settings", "analysis");
                break;
            default:
                SetText("Reports and audio formats", "Reopen a saved report to see earlier results. For tracks that need FFmpeg, go to Settings > Extended Formats.");
                Note("Folder results stay together", "A folder's summary stays next to its path as you scroll sideways through the results.");
                Note("Replaying setup", "Open Settings > About to replay this tour or the welcome setup.");
                var releases = new Button { Content = "Read release notes", HorizontalAlignment = HorizontalAlignment.Left };
                releases.Click += (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo("https://github.com/Angel2mp3/AudioAuditor/releases") { UseShellExecute = true }); }
                    catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not open release notes", MessageBoxButton.OK, MessageBoxImage.Warning); }
                };
                StepContent.Children.Add(releases);
                StepContent.Children.Add(Choice("Show me around the app", StartTour, value => StartTour = value));
                break;
        }
    }

    private void Next_Click(object sender, RoutedEventArgs args)
    {
        if (_step == _steps.Length - 1)
        {
            if (_mode == GuidanceMode.FirstRun && _configureOnline) RequestedSettingsCategory = "analysis";
            DialogResult = true; return;
        }
        _step++; ShowStep();
    }
    private void Back_Click(object sender, RoutedEventArgs args) { if (_step > 0) { _step--; ShowStep(); } }
    private void SkipStep_Click(object sender, RoutedEventArgs args)
    {
        if (_mode == GuidanceMode.FirstRun && SetupContentStep == 1 && _step != 1)
        {
            foreach (var pair in _originalScans) ScanChoices[pair.Key] = pair.Value;
            FlagHiResUpsamplingAsFake = _originalHiResUpsampling;
        }
        if (_mode == GuidanceMode.Update && _step == 1) FlagHiResUpsamplingAsFake = _originalHiResUpsampling;
        if (_mode == GuidanceMode.FirstRun && SetupContentStep == 2) { Offline = _originalOffline; Stats = _originalStats; CrashLogging = _originalCrash; CheckForUpdates = _originalUpdates; _configureOnline = false; }
        if (_step == _steps.Length - 1) StartTour = false;
        Next_Click(sender, args);
    }
    private void SkipAll_Click(object sender, RoutedEventArgs args) => DialogResult = false;
    private void Window_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        bool compact = ActualWidth < 700;
        RailBorder.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        RailColumn.Width = new GridLength(compact ? 0 : 190);
    }
    private void Window_PreviewKeyDown(object sender, KeyEventArgs args)
    { if (args.Key == Key.Escape) { args.Handled = true; DialogResult = false; } }
}
