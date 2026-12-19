using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using Microsoft.Win32;
using IOPath = System.IO.Path;

namespace AudioQualityChecker
{
    /// <summary>A surface whose owner paints it, for axes and overlays that change with the view.</summary>
    public sealed class SpectrogramSurface : FrameworkElement
    {
        public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(nameof(Foreground), typeof(Brush),
            typeof(SpectrogramSurface), new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>Set from a theme resource, this repaints the surface when the theme changes.</summary>
        public Brush Foreground
        {
            get => (Brush)GetValue(ForegroundProperty);
            set => SetValue(ForegroundProperty, value);
        }

        public Action<DrawingContext, Size>? Painter { get; set; }
        protected override void OnRender(DrawingContext drawingContext) => Painter?.Invoke(drawingContext, RenderSize);
    }

    public partial class SpectrogramViewWindow : Window
    {
        private const int ViewHeight = 800;
        private const int EndViewWidth = 2400;
        private const double EndZoomSeconds = 10;
        private const int MinimumRangeDb = 10;
        private const double MaximumDetailZoom = 4;

        private readonly AudioFileInfo _file;
        private readonly MainWindow _mainWindow;
        private SpectrogramData? _data;
        private BitmapSource? _bitmap;
        private CancellationTokenSource? _renderCts;
        private CancellationTokenSource? _recolorCts;
        private int _renderVersion;
        private int _recolorVersion;
        private int _fitVersion;
        private int _fitColumns;
        private readonly System.Windows.Threading.DispatcherTimer _fitTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
        private readonly System.Windows.Threading.DispatcherTimer _playbackTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
        private double? _playbackSeconds;

        private bool _linearScale;
        private SpectrogramChannel _channel;
        private bool _endZoom;
        private bool _requestedHiFi;
        private SpectrogramWindowFunction _requestedWindow;

        // The view is stored as fractions so it survives a window resize unchanged.
        private double _zoom = 1;
        private double _viewStart;
        private Point? _hover;
        private Rect? _restoreBounds;
        // Starts true: sliders raise ValueChanged while InitializeComponent is still creating their siblings.
        private bool _syncingControls = true;

        /// <summary>Opens on the saved view, or on the given one when continuing from the main window's strip.</summary>
        public SpectrogramViewWindow(AudioFileInfo file, MainWindow mainWindow, SpectrogramChannel? channel = null,
            bool? linearScale = null, bool endZoom = false)
        {
            InitializeComponent();
            this.EnableEdgeResize();
            _file = file;
            _mainWindow = mainWindow;
            Title = $"Spectrogram — {file.FileName}";

            _linearScale = linearScale ?? ThemeManager.SpectrogramLinearScale;
            _channel = channel ?? (ThemeManager.SpectrogramDifferenceChannel ? SpectrogramChannel.Difference : SpectrogramChannel.Mono);
            _endZoom = endZoom;

            BtnScale.IsChecked = _linearScale;
            BtnScale.Content = _linearScale ? "Linear" : "Log";
            BtnZoom.IsChecked = _endZoom;
            BtnZoom.Content = _endZoom ? "End" : "Full";
            BtnMarkers.IsChecked = ThemeManager.SpectrogramViewMarkers;
            BtnCutoff.IsChecked = ThemeManager.SpectrogramViewCutoff;
            BtnHiFi.IsChecked = ThemeManager.SpectrogramHiFiMode;
            foreach (var (value, name) in new[]
            {
                (SpectrogramChannel.Mono, "Mono"), (SpectrogramChannel.Left, "Left"),
                (SpectrogramChannel.Right, "Right"), (SpectrogramChannel.Difference, "L-R"),
            })
            {
                ChannelCombo.Items.Add(new ComboBoxItem { Content = name, Tag = value });
                if (value == _channel) ChannelCombo.SelectedIndex = ChannelCombo.Items.Count - 1;
            }
            SpectrogramLookOptions.FillColormaps(ColormapCombo, ThemeManager.SpectrogramColormap);
            SpectrogramLookOptions.FillWindows(WindowCombo, ThemeManager.SpectrogramWindowFunction);
            var options = ThemeManager.SpectrogramViewOptions;
            SetRange(options.FloorDb, options.CeilingDb);
            _syncingControls = false;

            FrequencyAxis.Painter = PaintFrequencyAxis;
            TimeAxis.Painter = PaintTimeAxis;
            LevelLegend.Painter = PaintLegend;
            PlotOverlay.Painter = PaintOverlay;

            _fitTimer.Tick += (_, _) =>
            {
                _fitTimer.Stop();
                MergeForScreenAsync().Observe(nameof(MergeForScreenAsync));
            };
            _playbackTimer.Tick += (_, _) => UpdatePlaybackPosition();
            Loaded += (_, _) => { StartRegenerate(); UpdatePlaybackPosition(); _playbackTimer.Start(); };
            Closed += (_, _) => { _renderVersion++; _recolorVersion++; _fitVersion++; _fitTimer.Stop(); _playbackTimer.Stop(); _renderCts?.Cancel(); _recolorCts?.Cancel(); };
        }

        /// <summary>
        /// Brings an open viewer of this file to the front instead of rendering it again. With a view
        /// requested, only a viewer already showing that view counts, so two channels can sit side by side.
        /// </summary>
        internal static void ShowFor(AudioFileInfo file, MainWindow mainWindow, SpectrogramChannel? channel = null,
            bool? linearScale = null, bool endZoom = false)
        {
            bool anyView = channel == null && linearScale == null;
            var open = Application.Current.Windows.OfType<SpectrogramViewWindow>().FirstOrDefault(viewer =>
                string.Equals(viewer._file.FilePath, file.FilePath, StringComparison.OrdinalIgnoreCase)
                && (anyView || (viewer._channel == channel && viewer._linearScale == linearScale && viewer._endZoom == endZoom)));
            if (open == null)
            {
                new SpectrogramViewWindow(file, mainWindow, channel, linearScale, endZoom) { Owner = mainWindow }.Show();
                return;
            }
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
        }

        /// <summary>
        /// Regenerates in the background. A failure has to clear the loading panel — otherwise
        /// the window sits on "Rendering…" forever with the spectrogram hidden behind it.
        /// </summary>
        private void StartRegenerate()
        {
            RegenerateAsync().Observe(nameof(RegenerateAsync));
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2) { ToggleMaximize(); return; }
            this.SafeDragMove();
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

        /// <summary>
        /// Fills the current monitor's work area by hand: WindowState.Maximized on a borderless
        /// transparent window covers the taskbar.
        /// </summary>
        private void ToggleMaximize()
        {
            if (_restoreBounds is { } restore)
            {
                _restoreBounds = null;
                Left = restore.Left; Top = restore.Top; Width = restore.Width; Height = restore.Height;
                BtnMaximize.Content = "";
                return;
            }
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget == null) return;
            _restoreBounds = new Rect(Left, Top, ActualWidth, ActualHeight);
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var area = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
            var transform = source.CompositionTarget.TransformFromDevice;
            var topLeft = transform.Transform(new Point(area.Left, area.Top));
            var size = transform.Transform(new Vector(area.Width, area.Height));
            Left = topLeft.X; Top = topLeft.Y; Width = size.X; Height = size.Y;
            BtnMaximize.Content = "";
        }

        private async Task RegenerateAsync()
        {
            _renderCts?.Cancel();
            _recolorCts?.Cancel();
            _recolorVersion++;
            using var source = new CancellationTokenSource();
            _renderCts = source;
            int version = ++_renderVersion;
            bool linear = _linearScale, end = _endZoom, hiFi = ThemeManager.SpectrogramHiFiMode;
            var channel = _channel;
            _requestedHiFi = hiFi;
            _requestedWindow = ThemeManager.SpectrogramWindowFunction;
            string audioPath = CueVirtualTracks.AudioPath(_file);
            // Constructed here so its reports arrive on this thread.
            var progress = new Progress<double>(value =>
            {
                if (version != _renderVersion || !IsLoaded) return;
                LoadingProgress.IsIndeterminate = false;
                LoadingProgress.Value = value;
                LoadingText.Text = $"Rendering spectrogram... {value * 100:0}%";
            });
            var options = ThemeManager.SpectrogramViewOptions.ForFile(_file) with
            {
                RetainLevels = true,
                Parallelism = ThemeManager.MaxConcurrency,
                Progress = progress
            };
            LoadingPanel.Visibility = Visibility.Visible;
            PlotHost.Visibility = Visibility.Collapsed;
            LoadingText.Text = "Rendering spectrogram...";
            LoadingProgress.IsIndeterminate = true;
            _bitmap = null;
            _data = null;
            _hover = null;
            _fitVersion++;
            _fitTimer.Stop();
            SpectImage.Source = null;

            int viewWidth = end ? EndViewWidth : Math.Clamp((int)(_file.DurationSeconds * 60.0), 800, 16000);

            StatusLabel.Text = $"Rendering {viewWidth} × {ViewHeight} px...";

            double endZoomSeconds = end ? EndZoomSeconds : 0.0;
            try
            {
                var data = await Task.Run(() => SpectrogramGenerator.GenerateData(
                    audioPath, options, viewWidth, ViewHeight, linear, channel, endZoomSeconds, hiFi, source.Token), source.Token);
                var bitmap = await Task.Run(() => SpectrogramGenerator.ToBitmap(data), source.Token);
                if (!IsLoaded || source.IsCancellationRequested || version != _renderVersion) return;

                // The bitmap owns its copy of the pixels; only the levels are needed from here on.
                _data = data with { Pixels = Array.Empty<byte>() };
                _zoom = 1;
                _viewStart = 0;
                Publish(bitmap);
                LoadingPanel.Visibility = Visibility.Collapsed;
                PlotHost.Visibility = Visibility.Visible;

                // The range or colors may have moved while this was rendering.
                var current = ThemeManager.SpectrogramViewOptions;
                if (current.FloorDb != options.FloorDb || current.CeilingDb != options.CeilingDb || current.Colormap != options.Colormap)
                    RecolorAsync().Observe(nameof(RecolorAsync));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex, "Spectrogram viewer");
                if (IsLoaded && version == _renderVersion)
                {
                    LoadingText.Text = "Could not generate spectrogram: " + ex.Message;
                    StatusLabel.Text = "";
                }
            }
            finally { if (ReferenceEquals(_renderCts, source)) _renderCts = null; }
        }

        /// <summary>Repaints the retained levels with the current range and colors, without another FFT.</summary>
        private async Task RecolorAsync()
        {
            if (_data is not { } data) return;
            _recolorCts?.Cancel();
            var source = new CancellationTokenSource();
            _recolorCts = source;
            int version = ++_recolorVersion;
            var options = ThemeManager.SpectrogramViewOptions;
            try
            {
                var bitmap = await Task.Run(() => SpectrogramGenerator.ToBitmap(
                    SpectrogramGenerator.Colorize(data, options.FloorDb, options.CeilingDb, options.Colormap, source.Token)), source.Token);
                if (!IsLoaded || version != _recolorVersion || !ReferenceEquals(_data, data)) return;
                Publish(bitmap);
            }
            catch (OperationCanceledException) { }
        }

        private void Publish(BitmapSource bitmap)
        {
            _bitmap = bitmap;
            _fitColumns = 0;
            // A recolor keeps showing the previous merged image until its own is ready, which stops range drags flickering.
            if (SpectImage.Source == null) SpectImage.Source = bitmap;
            var metadata = SpectrogramGenerator.GetMetadata(bitmap)!;
            string channel = (ChannelCombo.SelectedItem as ComboBoxItem)?.Content as string ?? "";
            string? cutoff = SpectrogramAxes.CutoffLabel(metadata, _file.EffectiveFrequency, _file.CutoffDropDb);
            StatusLabel.Text = $"{bitmap.PixelWidth:N0} × {bitmap.PixelHeight:N0} px  •  {channel}  •  {BtnScale.Content}  •  {BtnZoom.Content}"
                + (metadata.IsSilent ? "  •  No signal" : $"  •  Loudest {metadata.PeakMagnitudeDb:0.0} dBFS")
                + (cutoff == null ? "" : $"  •  {cutoff}");
            StatusLabel.ToolTip = SpectrogramAxes.Describe(metadata);
            UpdateView();
        }

        // ─── View ───

        private double PlotWidth => Math.Max(1, Plot.ActualWidth);
        private double PlotHeight => Math.Max(1, Plot.ActualHeight);
        private double MaximumZoom => _bitmap == null ? 1
            : Math.Max(1, _bitmap.PixelWidth / PlotWidth * MaximumDetailZoom);

        private void UpdateView()
        {
            _zoom = Math.Clamp(_zoom, 1, MaximumZoom);
            _viewStart = Math.Clamp(_viewStart, 0, 1 - 1 / _zoom);
            double contentWidth = PlotWidth * _zoom;
            SpectImage.Width = contentWidth;
            SpectImage.Height = PlotHeight;
            Canvas.SetLeft(SpectImage, -_viewStart * contentWidth);
            bool magnified = _bitmap != null && contentWidth >= _bitmap.PixelWidth && PlotHeight >= _bitmap.PixelHeight;
            RenderOptions.SetBitmapScalingMode(SpectImage, magnified ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
            PanBar.Visibility = _zoom > 1 ? Visibility.Visible : Visibility.Collapsed;
            PanBar.Maximum = 1 - 1 / _zoom;
            PanBar.ViewportSize = 1 / _zoom;
            PanBar.LargeChange = 1 / _zoom;
            PanBar.SmallChange = .1 / _zoom;
            PanBar.Value = _viewStart;
            ScheduleFit();
            FrequencyAxis.InvalidateVisual();
            TimeAxis.InvalidateVisual();
            LevelLegend.InvalidateVisual();
            PlotOverlay.InvalidateVisual();
        }

        private int ScreenColumns => (int)Math.Ceiling(PlotWidth * _zoom * VisualTreeHelper.GetDpi(this).DpiScaleX);

        /// <summary>
        /// Shows fewer columns than the render holds by merging them on their peaks, so a short click
        /// stays as bright as it is at full size. <see cref="_bitmap"/> stays the full render.
        /// </summary>
        private void ScheduleFit()
        {
            if (_bitmap == null || Plot.ActualWidth <= 0) return;
            if (ScreenColumns >= _bitmap.PixelWidth)
            {
                _fitVersion++;
                _fitColumns = 0;
                _fitTimer.Stop();
                if (!ReferenceEquals(SpectImage.Source, _bitmap)) SpectImage.Source = _bitmap;
                return;
            }
            if (ScreenColumns == _fitColumns) return;
            _fitTimer.Stop();
            _fitTimer.Start();
        }

        private async Task MergeForScreenAsync()
        {
            if (_bitmap is not { } bitmap || _data is not { } data || Metadata is not { } metadata) return;
            int columns = ScreenColumns;
            if (columns >= bitmap.PixelWidth) return;
            _fitColumns = columns;
            int version = ++_fitVersion;
            var merged = await Task.Run(() => SpectrogramGenerator.ToBitmap(
                SpectrogramGenerator.MergeColumns(data, columns, metadata.FloorDb, metadata.CeilingDb, metadata.Colormap)));
            if (IsLoaded && version == _fitVersion && ReferenceEquals(bitmap, _bitmap)) SpectImage.Source = merged;
        }

        private Brush AxisBrush => TryFindResource("TextSecondary") as Brush ?? Brushes.LightGray;
        private double PixelsPerDip => VisualTreeHelper.GetDpi(this).PixelsPerDip;

        private void PaintFrequencyAxis(DrawingContext dc, Size size)
        {
            if (Metadata is { } metadata)
                SpectrogramAxes.DrawFrequencyAxis(dc, metadata, new Rect(size), AxisBrush, PixelsPerDip);
        }

        private void PaintTimeAxis(DrawingContext dc, Size size)
        {
            if (Metadata is { } metadata)
                SpectrogramAxes.DrawTimeAxis(dc, new Rect(size), metadata.TimeAt(_viewStart), metadata.TimeAt(_viewStart + 1 / _zoom), AxisBrush, PixelsPerDip);
        }

        private void PaintLegend(DrawingContext dc, Size size)
        {
            if (Metadata is { } metadata)
                SpectrogramAxes.DrawLegend(dc, metadata, new Rect(4, 0, Math.Max(0, size.Width - 4), size.Height), AxisBrush, PixelsPerDip);
        }

        private void UpdatePlaybackPosition()
        {
            double? seconds = _mainWindow.TryGetSpectrogramPlaybackPosition(_file, out double position) ? position : null;
            if (_playbackSeconds == seconds) return;
            _playbackSeconds = seconds;
            PlotOverlay.InvalidateVisual();
        }

        private void PaintOverlay(DrawingContext dc, Size size)
        {
            if (Metadata is not { } metadata || _data is not { } data) return;
            if (ThemeManager.SpectrogramViewMarkers) SpectrogramAxes.DrawMarkers(dc, metadata, new Rect(size), PixelsPerDip);
            if (ThemeManager.SpectrogramViewCutoff) SpectrogramAxes.DrawCutoff(dc, metadata, new Rect(size), _file.EffectiveFrequency, _file.CutoffDropDb, PixelsPerDip);
            if (_playbackSeconds is { } playbackPosition)
            {
                double playheadX = (metadata.FractionAtTime(playbackPosition) - _viewStart) * _zoom * size.Width;
                if (playheadX >= 0 && playheadX <= size.Width)
                {
                    var playheadPen = new Pen(TryFindResource("AccentColor") as Brush ?? Brushes.White, 2);
                    playheadPen.Freeze();
                    dc.DrawLine(playheadPen, new Point(playheadX, 0), new Point(playheadX, size.Height));
                }
            }
            if (_hover is not { } point) return;

            var pen = new Pen(new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)), 1);
            pen.Freeze();
            dc.DrawLine(pen, new Point(point.X, 0), new Point(point.X, size.Height));
            dc.DrawLine(pen, new Point(0, point.Y), new Point(size.Width, point.Y));

            var (seconds, hertz, level) = SpectrogramAxes.ReadAt(data, _viewStart + point.X / size.Width / _zoom, point.Y / size.Height);
            var text = SpectrogramAxes.Label($"{SpectrogramAxes.FormatTime(seconds, .1)}  ·  {hertz:N0} Hz  ·  {SpectrogramAxes.FormatLevel(level)}",
                12, Brushes.White, PixelsPerDip);
            // Stay beside the cursor, flipping to the other side near the right and bottom edges.
            double x = point.X + 12 + text.Width + 8 > size.Width ? point.X - 12 - text.Width - 8 : point.X + 12;
            double y = point.Y + 12 + text.Height + 4 > size.Height ? point.Y - 12 - text.Height - 4 : point.Y + 12;
            var background = new SolidColorBrush(Color.FromArgb(200, 0, 0, 0));
            background.Freeze();
            dc.DrawRoundedRectangle(background, null, new Rect(x, y, text.Width + 8, text.Height + 4), 3, 3);
            dc.DrawText(text, new Point(x + 4, y + 2));
        }

        private SpectrogramMetadata? Metadata => _bitmap == null ? null : SpectrogramGenerator.GetMetadata(_bitmap);

        private void Plot_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateView();

        private void Plot_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (Metadata is not { } metadata) return;
            double fraction = _viewStart + Math.Clamp(e.GetPosition(Plot).X / PlotWidth, 0, 1) / _zoom;
            if (!_mainWindow.TrySeekSpectrogram(_file, metadata.TimeAt(fraction))) return;
            e.Handled = true;
            UpdatePlaybackPosition();
        }

        private void Plot_MouseMove(object sender, MouseEventArgs e)
        {
            _hover = e.GetPosition(Plot);
            PlotOverlay.InvalidateVisual();
        }

        private void Plot_MouseLeave(object sender, MouseEventArgs e)
        {
            _hover = null;
            PlotOverlay.InvalidateVisual();
        }

        private void Plot_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_bitmap == null) return;
            e.Handled = true;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                // Keep the time under the cursor where it is.
                double cursor = e.GetPosition(Plot).X / PlotWidth;
                double anchor = _viewStart + cursor / _zoom;
                _zoom = Math.Clamp(_zoom * Math.Pow(1.25, e.Delta / 120.0), 1, MaximumZoom);
                _viewStart = anchor - cursor / _zoom;
            }
            else _viewStart -= e.Delta / 120.0 * .1 / _zoom;
            UpdateView();
        }

        private void PanBar_Scroll(object sender, ScrollEventArgs e)
        {
            _viewStart = e.NewValue;
            UpdateView();
        }

        private void Fit_Click(object sender, RoutedEventArgs e)
        {
            _zoom = 1;
            _viewStart = 0;
            UpdateView();
        }

        private void ActualSize_Click(object sender, RoutedEventArgs e)
        {
            if (_bitmap == null) return;
            double center = _viewStart + .5 / _zoom;
            _zoom = Math.Max(1, _bitmap.PixelWidth / PlotWidth);
            _viewStart = center - .5 / _zoom;
            UpdateView();
        }

        // ─── Options ───

        private void ChannelCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingControls) return;
            if (ChannelCombo.SelectedItem is ComboBoxItem { Tag: SpectrogramChannel channel }) _channel = channel;
            StartRegenerate();
        }

        // Toggles use Checked/Unchecked rather than Click, which UI Automation clients such as screen readers don't raise.
        private void Scale_Toggled(object sender, RoutedEventArgs e)
        {
            if (_syncingControls) return;
            _linearScale = BtnScale.IsChecked == true;
            BtnScale.Content = _linearScale ? "Linear" : "Log";
            StartRegenerate();
        }

        private void Zoom_Toggled(object sender, RoutedEventArgs e)
        {
            if (_syncingControls) return;
            _endZoom = BtnZoom.IsChecked == true;
            BtnZoom.Content = _endZoom ? "End" : "Full";
            StartRegenerate();
        }

        private void ColormapCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingControls) return;
            ThemeManager.SpectrogramColormap = SpectrogramLookOptions.Selected(ColormapCombo, ThemeManager.SpectrogramColormap);
            ThemeManager.SavePlayOptionsDebounced();
            RecolorAsync().Observe(nameof(RecolorAsync));
            _mainWindow.ApplySpectrogramLook();
        }

        private void WindowCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingControls) return;
            ThemeManager.SpectrogramWindowFunction = SpectrogramLookOptions.Selected(WindowCombo, ThemeManager.SpectrogramWindowFunction);
            ThemeManager.SavePlayOptionsDebounced();
            StartRegenerate();
            _mainWindow.ApplySpectrogramLook();
        }

        private void Markers_Toggled(object sender, RoutedEventArgs e)
        {
            if (_syncingControls) return;
            ThemeManager.SpectrogramViewMarkers = BtnMarkers.IsChecked == true;
            ThemeManager.SavePlayOptionsDebounced();
            PlotOverlay.InvalidateVisual();
        }

        private void Cutoff_Toggled(object sender, RoutedEventArgs e)
        {
            if (_syncingControls) return;
            ThemeManager.SpectrogramViewCutoff = BtnCutoff.IsChecked == true;
            ThemeManager.SavePlayOptionsDebounced();
            PlotOverlay.InvalidateVisual();
        }

        private void HiFi_Toggled(object sender, RoutedEventArgs e)
        {
            if (_syncingControls) return;
            ThemeManager.SpectrogramHiFiMode = BtnHiFi.IsChecked == true;
            ThemeManager.SavePlayOptionsDebounced();
            RefreshOpenViewers();
            _mainWindow.ApplySpectrogramLook();
        }

        /// <summary>Brings every open viewer in line after the saved HiFi, color or window choice changed.</summary>
        internal static void RefreshOpenViewers()
        {
            foreach (var viewer in Application.Current.Windows.OfType<SpectrogramViewWindow>().ToList())
                viewer.ApplySavedLook();
        }

        private void ApplySavedLook()
        {
            _syncingControls = true;
            BtnHiFi.IsChecked = ThemeManager.SpectrogramHiFiMode;
            SpectrogramLookOptions.FillColormaps(ColormapCombo, ThemeManager.SpectrogramColormap);
            SpectrogramLookOptions.FillWindows(WindowCombo, ThemeManager.SpectrogramWindowFunction);
            _syncingControls = false;
            if (_requestedHiFi != ThemeManager.SpectrogramHiFiMode || _requestedWindow != ThemeManager.SpectrogramWindowFunction)
                StartRegenerate();
            else
                RecolorAsync().Observe(nameof(RecolorAsync));
        }

        private void Range_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_syncingControls) return;
            int floor = (int)Math.Round(FloorSlider.Value), ceiling = (int)Math.Round(CeilingSlider.Value);
            // Dragging one slider into the other pushes it along rather than emptying the range.
            if (ceiling - floor < MinimumRangeDb)
            {
                if (ReferenceEquals(sender, FloorSlider)) ceiling = floor + MinimumRangeDb;
                else floor = ceiling - MinimumRangeDb;
            }
            ApplyRange(floor, ceiling);
        }

        private void AutoRange_Click(object sender, RoutedEventArgs e)
        {
            if (_bitmap == null || Metadata is not { IsSilent: false } metadata) return;
            int ceiling = (int)Math.Clamp(Math.Ceiling(metadata.PeakMagnitudeDb), CeilingSlider.Minimum, CeilingSlider.Maximum);
            ApplyRange((int)Math.Max(FloorSlider.Minimum, ceiling - SpectrogramMetadata.DynamicRangeDb), ceiling);
        }

        private void ResetRange_Click(object sender, RoutedEventArgs e)
            => ApplyRange((int)SpectrogramMetadata.DefaultFloorDb, (int)SpectrogramMetadata.DefaultCeilingDb);

        private void ApplyRange(int floor, int ceiling)
        {
            SetRange(floor, ceiling);
            ThemeManager.SpectrogramViewFloorDb = floor;
            ThemeManager.SpectrogramViewCeilingDb = ceiling;
            ThemeManager.SavePlayOptionsDebounced();
            RecolorAsync().Observe(nameof(RecolorAsync));
        }

        private void SetRange(double floor, double ceiling)
        {
            bool wasSyncing = _syncingControls;
            _syncingControls = true;
            FloorSlider.Value = floor;
            CeilingSlider.Value = ceiling;
            FloorText.Text = $"{floor:0} dBFS";
            CeilingText.Text = $"{ceiling:0} dBFS";
            _syncingControls = wasSyncing;
        }

        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_bitmap == null) return;

            var dlg = new SaveFileDialog
            {
                Title = "Save Spectrogram",
                FileName = $"{MainWindow.SpectrogramFileStem(_file)}_spectrogram.png",
                Filter = "PNG Image|*.png",
                DefaultExt = ".png"
            };
            if (dlg.ShowDialog() != true) return;

            try
            {
                var bitmap = _mainWindow.RenderSpectrogramForViewer(_file, _bitmap.PixelWidth, _bitmap.PixelHeight, _bitmap);
                if (bitmap == null)
                {
                    ErrorDialog.Show("Save Error", "Could not render the spectrogram image.", this);
                    return;
                }
                var sources = _mainWindow.SpectrogramSourcePaths().Concat(new[] { CueVirtualTracks.AudioPath(_file) }).ToArray();
                var token = _mainWindow.SpectrogramExportToken;
                await Task.Run(() => SpectrogramImageFile.Save(bitmap, dlg.FileName, sources, token), token);
                if (IsLoaded) StatusLabel.Text = $"Saved: {dlg.FileName}";
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex, "Spectrogram save");
                if (IsLoaded) ErrorDialog.Show("Save Error", $"Error saving:\n{ex.Message}", this);
            }
        }
    }
}
