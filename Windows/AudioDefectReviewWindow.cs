using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

internal sealed class AudioDefectReviewWindow : Window
{
    private readonly AudioFileInfo _row;
    private readonly Func<bool> _canRead;
    private readonly Action<AudioDefectFinding> _listen;
    private readonly Func<AudioDefectSensitivity, CancellationToken, Task> _scan;
    private readonly CancellationTokenSource _closed = new();
    private CancellationTokenSource? _operation;
    private CancellationTokenSource? _waveformCancellation;
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
    private readonly TextBlock _evidence = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private readonly DataGrid _findings = new() { AutoGenerateColumns = false, IsReadOnly = true,
        SelectionMode = DataGridSelectionMode.Single, CanUserAddRows = false, MinHeight = 100 };
    private readonly DefectWaveform _waveform = new() { Height = 180, Margin = new Thickness(0, 8, 0, 12) };
    private readonly Button _listenButton, _replayButton, _scanButton, _sensitiveButton, _cancelButton;
    private bool _busy;

    internal AudioDefectReviewWindow(AudioFileInfo row, Func<bool> canRead, Action<AudioDefectFinding> listen,
        Func<AudioDefectSensitivity, CancellationToken, Task> scan, AudioDefectFinding? selected = null)
    {
        _row = row; _canRead = canRead; _listen = listen; _scan = scan;
        Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri("/AudioAuditor;component/Windows/AudioDefectReviewStyles.xaml", UriKind.Relative) });
        Title = "Audio Defects — " + row.FileName;
        Width = 980; Height = 700; MinWidth = 620; MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ThemedTitleBar.Attach(this);
        SetResourceReference(BackgroundProperty, "WindowBg"); SetResourceReference(ForegroundProperty, "TextPrimary");
        SetResourceReference(FontFamilyProperty, "AppFontFamily");
        var panel = new DockPanel { Margin = new Thickness(20) };
        var top = new StackPanel(); DockPanel.SetDock(top, Dock.Top);
        top.Children.Add(_summary); top.Children.Add(_waveform);
        var buttons = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        Button Add(string text, Action action)
        {
            var button = new Button { Content = text, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 6) };
            button.Style = (Style)FindResource("DefectButton");
            button.Click += (_, _) => action(); buttons.Children.Add(button); return button;
        }
        Add("Previous", () => Move(-1)); Add("Next", () => Move(1));
        _listenButton = Add("Listen", Listen); _replayButton = Add("Replay", Listen);
        _scanButton = Add("Scan / rescan", () => StartScan(ThemeManager.AudioDefectSensitivity));
        _sensitiveButton = Add("Sensitive rescan", () => StartScan(AudioDefectSensitivity.Sensitive));
        _cancelButton = Add("Cancel scan", () => _operation?.Cancel());
        top.Children.Add(buttons); top.Children.Add(_evidence); panel.Children.Add(top);
        foreach (var (label, property, width) in new[] { ("Time", "TimeDisplay", 115d), ("Finding", "Label", 210d),
            ("Duration", "DurationDisplay", 110d), ("Channels", "ChannelDisplay", 85d), ("Evidence", "Evidence", 320d) })
            _findings.Columns.Add(new DataGridTextColumn { Header = label, Binding = new Binding(property), Width = width });
        _findings.SetResourceReference(BackgroundProperty, "InputBg"); _findings.SetResourceReference(ForegroundProperty, "TextPrimary");
        _findings.SelectionChanged += (_, _) => SelectionChanged();
        _waveform.Selected += finding => { _findings.SelectedItem = finding; _findings.ScrollIntoView(finding); };
        panel.Children.Add(_findings); Content = panel;
        Refresh(selected);
        Loaded += async (_, _) => await LoadWaveform();
        Activated += (_, _) => UpdateButtons();
        Closed += (_, _) => { _closed.Cancel(); _operation?.Cancel(); _waveformCancellation?.Cancel(); };
    }

    private void Refresh(AudioDefectFinding? selected = null)
    {
        var result = _row.AudioDefects;
        _summary.Text = _row.AudioDefectsDisplay + (result == null ? "" : string.Create(CultureInfo.InvariantCulture,
            $" · {result.Sensitivity} · {result.CoverageSeconds:0.###} seconds analyzed")) + "\n" + _row.AudioDefectsDetails;
        _findings.ItemsSource = result?.Findings ?? [];
        _waveform.Findings = result?.Findings ?? [];
        _waveform.Duration = result?.CoverageSeconds ?? _row.DurationSeconds;
        _findings.SelectedItem = selected ?? result?.Findings.FirstOrDefault();
        SelectionChanged(); _waveform.InvalidateVisual(); UpdateButtons();
    }

    private void SelectionChanged()
    {
        var finding = _findings.SelectedItem as AudioDefectFinding;
        _evidence.Text = finding == null ? "Select a marker or finding. Listen starts one second before it and continues until paused."
            : finding.TimeDisplay + " — " + finding.Label + "\n" + finding.Evidence;
        _waveform.Highlight = finding; _waveform.InvalidateVisual(); UpdateButtons();
    }

    private void UpdateButtons()
    {
        bool accessible = _canRead();
        bool current = accessible && AudioDefectScanner.IsCurrent(_row);
        _listenButton.IsEnabled = _replayButton.IsEnabled = !_busy && current && _findings.SelectedItem is AudioDefectFinding;
        _scanButton.IsEnabled = _sensitiveButton.IsEnabled = !_busy && accessible;
        _cancelButton.IsEnabled = _busy;
        if (accessible && _row.AudioDefects != null && !current)
            _evidence.Text = "The source or selected audio stream changed. Rescan before listening to these saved findings.";
    }

    private void Move(int delta)
    {
        if (_findings.Items.Count == 0) return;
        _findings.SelectedIndex = Math.Clamp(_findings.SelectedIndex + delta, 0, _findings.Items.Count - 1);
        _findings.ScrollIntoView(_findings.SelectedItem);
    }

    private void Listen()
    {
        UpdateButtons();
        if (_listenButton.IsEnabled && _findings.SelectedItem is AudioDefectFinding finding) _listen(finding);
    }

    private async void StartScan(AudioDefectSensitivity sensitivity)
    {
        if (_busy || !_canRead()) return;
        _waveformCancellation?.Cancel();
        _busy = true;
        _operation = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        UpdateButtons(); _summary.Text = "Scanning the complete decoded audio…";
        try
        {
            await _scan(sensitivity, _operation.Token);
            if (_closed.IsCancellationRequested) return;
            Refresh(); await LoadWaveform();
        }
        catch (OperationCanceledException) { if (!_closed.IsCancellationRequested) { Refresh(); _summary.Text += "\nScan canceled; previous findings were retained."; } }
        catch (Exception ex) { if (!_closed.IsCancellationRequested) _summary.Text = ex.Message; }
        finally { _operation.Dispose(); _operation = null; _busy = false; if (!_closed.IsCancellationRequested) UpdateButtons(); }
    }

    private async Task LoadWaveform()
    {
        if (!_canRead()) { _evidence.Text = "Source audio is unavailable. Saved findings remain available."; return; }
        _waveformCancellation?.Cancel();
        using var loading = _operation == null ? CancellationTokenSource.CreateLinkedTokenSource(_closed.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, _operation.Token);
        _waveformCancellation = loading;
        var token = loading.Token;
        var row = _row.CreateReportCopy();
        try
        {
            var overview = await Task.Run(() => AudioDefectScanner.ReadWaveform(row, token), token);
            if (token.IsCancellationRequested) return;
            _waveform.Overview = overview; _waveform.Duration = overview.DurationSeconds; _waveform.InvalidateVisual();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed.IsCancellationRequested) _evidence.Text = "Waveform unavailable: " + ex.Message; }
        finally { if (ReferenceEquals(_waveformCancellation, loading)) _waveformCancellation = null; }
    }

    private sealed class DefectWaveform : FrameworkElement
    {
        internal AudioWaveformOverview? Overview;
        internal AudioDefectFinding[] Findings = [];
        internal AudioDefectFinding? Highlight;
        internal double Duration;
        internal event Action<AudioDefectFinding>? Selected;
        internal DefectWaveform()
        {
            Cursor = Cursors.Hand;
            MouseLeftButtonDown += (_, e) => { if (Hit(e.GetPosition(this).X) is { } finding) Selected?.Invoke(finding); };
            MouseMove += (_, e) => { var f = Hit(e.GetPosition(this).X); ToolTip = f == null ? "Decoded waveform overview" : f.TimeDisplay + " — " + f.Label; };
        }
        private AudioDefectFinding? Hit(double x) => Duration <= 0 || ActualWidth <= 0 ? null : Findings
            .OrderBy(f => Math.Abs(f.StartSeconds / Duration * ActualWidth - x))
            .FirstOrDefault(f => Math.Abs(f.StartSeconds / Duration * ActualWidth - x) <= 8);
        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            dc.DrawRectangle(TryFindResource("InputBg") as Brush ?? Brushes.Black, null, new Rect(RenderSize));
            double middle = ActualHeight / 2;
            var wavePen = new Pen(TryFindResource("AccentColor") as Brush ?? Brushes.SteelBlue, 1);
            if (Overview is { } data && data.Minimum.Length > 0 && ActualWidth > 0)
                for (int pixel = 0; pixel < (int)ActualWidth; pixel++)
                {
                    int from = (int)(pixel / ActualWidth * data.Minimum.Length);
                    int to = Math.Min(data.Minimum.Length, Math.Max(from + 1, (int)((pixel + 1) / ActualWidth * data.Minimum.Length)));
                    float low = 0, high = 0;
                    for (int bin = from; bin < to; bin++) { low = Math.Min(low, data.Minimum[bin]); high = Math.Max(high, data.Maximum[bin]); }
                    dc.DrawLine(wavePen, new Point(pixel, middle - high * middle * .9), new Point(pixel, middle - low * middle * .9));
                }
            if (Duration <= 0) return;
            foreach (var finding in Findings)
            {
                double x = Math.Clamp(finding.StartSeconds / Duration, 0, 1) * ActualWidth;
                bool selected = ReferenceEquals(finding, Highlight);
                var brush = selected ? Brushes.Gold : Brushes.DarkOrange;
                dc.DrawLine(new Pen(brush, selected ? 3 : 1), new Point(x, 0), new Point(x, ActualHeight));
                dc.DrawRectangle(brush, null, new Rect(Math.Max(0, x - 3), 0, 6, 8));
            }
        }
    }
}
