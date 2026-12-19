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

namespace AudioQualityChecker
{
    public partial class SpectrogramCompareWindow : Window
    {
        private CancellationTokenSource? _renderCts;
        private CancellationTokenSource? _differenceCts;
        private int _differenceVersion;
        private bool _linearScale, _differenceChannel;
        private string _comparisonRange = "";
        private readonly AudioFileInfo _fileA;
        private readonly AudioFileInfo _fileB;
        private AlignedLevels? _levels;
        private double _floorDb;
        private BitmapSource? _imgA;
        private BitmapSource? _imgB;
        private int _imgAPixelWidth;
        private int _imgAPixelHeight;
        private int _imgBPixelWidth;
        private int _imgBPixelHeight;

        private WriteableBitmap? _diffBitmap;
        private int _diffPixelWidth;
        private int _diffPixelHeight;

        private bool _isFullZoom = false;

        // We support Stacked, Overlay and Wipe modes. Default is Stacked.
        private string _viewMode = "Stacked";

        public SpectrogramCompareWindow(string fileA, string fileB)
            : this(new AudioFileInfo { FilePath = fileA, FileName = System.IO.Path.GetFileName(fileA) },
                   new AudioFileInfo { FilePath = fileB, FileName = System.IO.Path.GetFileName(fileB) })
        {
        }

        public SpectrogramCompareWindow(AudioFileInfo fileA, AudioFileInfo fileB)
        {
            _fileA = fileA;
            _fileB = fileB;
            InitializeComponent();
            this.EnableEdgeResize();
            _linearScale = ThemeManager.SpectrogramLinearScale;
            _differenceChannel = ThemeManager.SpectrogramDifferenceChannel;
            BtnScale.IsChecked = _linearScale; BtnScale.Content = _linearScale ? "Linear" : "Log";
            BtnChannel.IsChecked = _differenceChannel; BtnChannel.Content = _differenceChannel ? "L-R" : "Mono";
            Loaded += OnLoaded;
            Closed += (_, _) => { _renderCts?.Cancel(); _differenceCts?.Cancel(); };
            // A panel reports its size once it is first shown, so switching to Overlay or Wipe fits too.
            StackedPanel.SizeChanged += (_, _) => UpdateLayout();
            OverlayPanel.SizeChanged += (_, _) => UpdateLayout();
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            _renderCts?.Cancel();
            _differenceCts?.Cancel();
            _differenceVersion++;
            using var source = new CancellationTokenSource();
            _renderCts = source;
            var token = source.Token;
            bool linear = _linearScale, hiFi = ThemeManager.SpectrogramHiFiMode;
            var options = ThemeManager.SpectrogramStripOptions with { RetainLevels = true, Parallelism = ThemeManager.MaxConcurrency };
            var channel = _differenceChannel ? SpectrogramChannel.Difference : SpectrogramChannel.Mono;
            StackedLabelA.Text = _fileA.FileName;
            StackedLabelB.Text = _fileB.FileName;
            _levels = null;
            _floorDb = options.FloorDb;
            StatsText.Text = "Rendering spectrograms...";
            _imgA = _imgB = null;
            ImageA.Source = ImageB.Source = StackedImageA.Source = StackedImageB.Source = null;
            DiffImage.Source = null;
            _diffBitmap = null;
            BtnOverlay.IsEnabled = BtnWipe.IsEnabled = false;
            // Generate spectrograms on background thread, using theme settings
            try
            {
                var dataA = await Task.Run(() => SpectrogramGenerator.GenerateData(CueVirtualTracks.AudioPath(_fileA), options.ForFile(_fileA), 1200, 400,
                    linear, channel, 0, hiFi, token), token);
                if (!IsLoaded || token.IsCancellationRequested) return;
                var dataB = await Task.Run(() => SpectrogramGenerator.GenerateData(CueVirtualTracks.AudioPath(_fileB), options.ForFile(_fileB), 1200, 400,
                    linear, channel, 0, hiFi, token), token);
                if (!IsLoaded || token.IsCancellationRequested) return;
                var bmpA = SpectrogramGenerator.ToBitmap(dataA);
                var bmpB = SpectrogramGenerator.ToBitmap(dataB);

                if (!IsLoaded) return;   // window closed while generating

                StackedImageA.Source = bmpA; StackedImageB.Source = bmpB;
                var aligned = AlignComparison(bmpA, bmpB);
                _imgA = aligned?.A ?? bmpA; _imgB = aligned?.B ?? bmpB;
                _levels = aligned == null ? null : await Task.Run(() => SpectrogramGenerator.AlignLevels(dataA, dataB, token), token);
                if (!IsLoaded || token.IsCancellationRequested) return;
                _comparisonRange = aligned?.Range ?? "No common time range; use Stacked view.";
                BtnOverlay.IsEnabled = BtnWipe.IsEnabled = aligned != null;
                if (aligned == null) _viewMode = "Stacked";
                _imgAPixelWidth = _imgA.PixelWidth; _imgAPixelHeight = _imgA.PixelHeight;
                _imgBPixelWidth = _imgB.PixelWidth; _imgBPixelHeight = _imgB.PixelHeight;
                ImageA.Source = _imgA; ImageB.Source = _imgB;
                if (aligned != null) await ComputeDiffBitmapAsync(token);
                if (!IsLoaded || token.IsCancellationRequested) return;
                UpdateViewMode();
                UpdateStats();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex, "Spectrogram comparison");
                if (IsLoaded && !token.IsCancellationRequested)
                {
                    StatsText.Text = "Could not generate spectrograms: " + ex.Message;
                    ErrorDialog.Show("Error", $"Failed to generate spectrograms:\n{ex.Message}", this);
                }
            }
            finally { if (ReferenceEquals(_renderCts, source)) _renderCts = null; }
        }

        private void UpdateViewMode()
        {
            var accent = Application.Current.TryFindResource("AccentColor") as Brush;
            var btnBg = Application.Current.TryFindResource("ButtonBg") as Brush;
            DifferenceLegend.Visibility = _viewMode == "Overlay" ? Visibility.Visible : Visibility.Collapsed;
            var textPrimary = Application.Current.TryFindResource("TextPrimary") as Brush;
            var white = new SolidColorBrush(Colors.White);

            BtnStacked.Background = _viewMode == "Stacked" ? (accent ?? Brushes.CornflowerBlue) : (btnBg ?? Brushes.Gray);
            BtnStacked.Foreground = _viewMode == "Stacked" ? white : (textPrimary ?? Brushes.White);
            BtnOverlay.Background = _viewMode == "Overlay" ? (accent ?? Brushes.CornflowerBlue) : (btnBg ?? Brushes.Gray);
            BtnOverlay.Foreground = _viewMode == "Overlay" ? white : (textPrimary ?? Brushes.White);
            BtnWipe.Background = _viewMode == "Wipe" ? (accent ?? Brushes.CornflowerBlue) : (btnBg ?? Brushes.Gray);
            BtnWipe.Foreground = _viewMode == "Wipe" ? white : (textPrimary ?? Brushes.White);

            if (_viewMode == "Stacked")
            {
                StackedPanel.Visibility = Visibility.Visible;
                OverlayPanel.Visibility = Visibility.Collapsed;
                WipeSliderPanel.Visibility = Visibility.Collapsed;
                OffsetSliderPanel.Visibility = Visibility.Collapsed;
                MergeSliderPanel.Visibility = Visibility.Collapsed;
                UpdateStackedLayout();
            }
            else if (_viewMode == "Overlay")
            {
                StackedPanel.Visibility = Visibility.Collapsed;
                OverlayPanel.Visibility = Visibility.Visible;
                WipeSliderPanel.Visibility = Visibility.Collapsed;
                OffsetSliderPanel.Visibility = Visibility.Visible;
                MergeSliderPanel.Visibility = Visibility.Visible;

                if (_imgB != null)
                {
                    ImageB.Opacity = 1;
                    ImageB.RenderTransform = new TranslateTransform(0, 0);
                    ImageB.Clip = null;   // Wipe's clip must not carry over
                }
                if (_diffBitmap != null)
                {
                    DiffImage.Visibility = Visibility.Visible;
                    DiffImage.Opacity = 1;
                    DiffImage.Source = _diffBitmap;
                }
                WipeLine.Visibility = Visibility.Collapsed;
                UpdateLayout();
            }
            else // Wipe
            {
                StackedPanel.Visibility = Visibility.Collapsed;
                OverlayPanel.Visibility = Visibility.Visible;
                WipeSliderPanel.Visibility = Visibility.Visible;
                OffsetSliderPanel.Visibility = Visibility.Collapsed;
                MergeSliderPanel.Visibility = Visibility.Collapsed;

                if (_imgB != null)
                {
                    ImageB.Opacity = 1;
                    ImageB.RenderTransform = new TranslateTransform(0, 0);
                }
                DiffImage.Visibility = Visibility.Collapsed;
                WipeLine.Visibility = Visibility.Visible;
                UpdateLayout();
            }
        }

        /// <summary>
        /// Builds the level difference overlay from both renders' dB values. Only the WriteableBitmap
        /// itself needs the UI thread.
        /// </summary>
        private async Task ComputeDiffBitmapAsync(CancellationToken token)
        {
            if (_levels is not { } levels) return;
            int version = ++_differenceVersion;
            int offsetX = (int)OffsetSlider.Value;
            int offsetY = (int)Math.Round(_imgAPixelHeight * (1 - MergeSlider.Value / 100));
            double floorDb = _floorDb;

            int w = levels.Width, h = levels.Height;
            _diffPixelWidth = w;
            _diffPixelHeight = h;

            var pixelsD = await Task.Run(() => SpectrogramGenerator.PaintLevelDifference(levels.A, levels.B, w, h, offsetX, offsetY, floorDb, token), token);

            if (token.IsCancellationRequested || !IsLoaded || version != _differenceVersion) return;
            _diffBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Rgb24, null);
            _diffBitmap.WritePixels(new Int32Rect(0, 0, w, h), pixelsD, w * 3, 0);
        }

        private void UpdateStackedLayout()
        {
            if (_imgA == null) return;

            // Two stacked images always overflow vertically, so the vertical scroll bar takes its width.
            double available = Math.Max(StackedPanel.ActualWidth - SystemParameters.VerticalScrollBarWidth - 4, 100);
            void Size(Image target)
            {
                if (target.Source is not BitmapSource bitmap) return;
                double scale = _isFullZoom ? 1 : Math.Min(available / bitmap.PixelWidth, 1);
                target.Width = bitmap.PixelWidth * scale; target.Height = bitmap.PixelHeight * scale;
            }
            Size(StackedImageA); Size(StackedImageB);
        }

        private new void UpdateLayout()
        {
            if (_imgA == null) return;
            if (_viewMode == "Stacked")
            {
                UpdateStackedLayout();
                return;
            }

            // The canvas is sized from the images below, so the space to fit into is the panel's.
            // Leave room for the vertical scroll bar that appears while B sits below A.
            double containerW = OverlayPanel.ActualWidth - SystemParameters.VerticalScrollBarWidth;
            double containerH = OverlayPanel.ActualHeight;
            double imgW = _imgAPixelWidth;
            double imgH = _imgAPixelHeight;

            double scale = 1;
            if (!_isFullZoom)
            {
                if (containerW <= 0 || containerH <= 0) return;
                scale = Math.Min(containerW / imgW, containerH / imgH);
                if (double.IsNaN(scale) || scale <= 0) scale = 1;
            }
            ImageA.Width = imgW * scale;
            ImageA.Height = imgH * scale;
            if (_imgB != null)
            {
                ImageB.Width = _imgBPixelWidth * scale;
                ImageB.Height = _imgBPixelHeight * scale;
            }
            if (_diffBitmap != null)
            {
                DiffImage.Width = _diffPixelWidth * scale;
                DiffImage.Height = _diffPixelHeight * scale;
            }
            SpectCanvas.Width = Math.Max(ImageA.Width, ImageB.Width);
            SpectCanvas.Height = Math.Max(ImageA.Height, ImageB.Height);

            if (_viewMode == "Overlay")
            {
                ApplyMerge();
                ApplyOffset();
            }
            else UpdateWipe();
        }

        private void ApplyMerge()
        {
            if (_viewMode != "Overlay" || _imgB == null || _imgA == null) return;

            double merge = MergeSlider.Value / 100.0;
            double scale = ImageA.Height / _imgAPixelHeight;
            if (double.IsNaN(scale)) return;   // not laid out yet
            double totalH = ImageA.Height;

            // 0% = fully below A, 100% = fully overlapping A
            double bY = Math.Round(_imgAPixelHeight * (1.0 - merge)) * scale;

            var ttB = (TranslateTransform)ImageB.RenderTransform;
            ttB.Y = bY;
            // The transform does not take part in layout: grow the canvas so B can be scrolled to.
            SpectCanvas.Height = Math.Max(totalH, bY + ImageB.Height);

            // Update diff image: same position as B, clipped to overlap region. Clips are in the
            // element's own (scaled) units, not bitmap pixels.
            if (_diffBitmap != null && !double.IsNaN(DiffImage.Width))
            {
                var ttD = (TranslateTransform)DiffImage.RenderTransform;
                ttD.Y = bY;

                double overlapH = Math.Max(0, totalH - bY);
                DiffImage.Clip = new RectangleGeometry(new Rect(0, 0, DiffImage.Width, Math.Min(DiffImage.Height, overlapH)));
            }
        }

        private void ApplyOffset()
        {
            if (_viewMode != "Overlay" || _imgB == null) return;

            int offset = (int)OffsetSlider.Value;
            double scale = ImageA.Width / _imgAPixelWidth;
            if (double.IsNaN(scale)) return;
            double visualOffset = offset * scale;

            var ttB = (TranslateTransform)ImageB.RenderTransform;
            ttB.X = visualOffset;

            if (_diffBitmap != null)
            {
                var ttD = (TranslateTransform)DiffImage.RenderTransform;
                ttD.X = visualOffset;
            }
        }

        private async Task RecomputeDifferenceAsync()
        {
            if (_imgA == null || _imgB == null || !BtnOverlay.IsEnabled) return;
            _differenceCts?.Cancel();
            using var source = new CancellationTokenSource();
            _differenceCts = source;
            DiffImage.Source = null;
            try
            {
                await Task.Delay(50, source.Token);
                await ComputeDiffBitmapAsync(source.Token);
                if (!IsLoaded || source.IsCancellationRequested) return;
                DiffImage.Source = _diffBitmap;
                ApplyMerge(); ApplyOffset();
            }
            catch (OperationCanceledException) { }
            finally { if (ReferenceEquals(_differenceCts, source)) _differenceCts = null; }
        }

        private void UpdateWipe()
        {
            if (_viewMode != "Wipe" || _imgB == null) return;

            if (double.IsNaN(ImageB.Width)) return;   // not laid out yet
            double pct = WipeSlider.Value / 100.0;
            // Clip and line share the element's scaled units, so the edge sits on the line.
            double visualWipe = ImageB.Width * pct;

            ImageB.Clip = new RectangleGeometry(new Rect(0, 0, visualWipe, ImageB.Height));

            WipeLine.Height = ImageB.Height;
            Canvas.SetLeft(WipeLine, visualWipe);
            Canvas.SetTop(WipeLine, 0);
        }

        private void UpdateStats()
        {
            string Describe(Image image)
            {
                if (image.Source is not BitmapSource bitmap) return "Unavailable";
                var metadata = SpectrogramGenerator.GetMetadata(bitmap)!;
                return $"{metadata.SampleRate:N0} Hz, {(double)metadata.FrameCount / metadata.SampleRate:N2} s";
            }
            StatsText.Text = $"A: {Describe(StackedImageA)} | B: {Describe(StackedImageB)} | {_comparisonRange}";
            StatsText.ToolTip = "dB difference shows file A minus file B, reaching full color at 30 dB. "
                + "Stacked view retains each full recording. " + (_linearScale ? "Linear frequency scale." : "Logarithmic frequency scale.");
        }

        // ─── Event Handlers ───

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
                this.SafeDragMove();
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void ViewMode_Click(object sender, RoutedEventArgs e)
        {
            if (sender == BtnStacked)
                _viewMode = "Stacked";
            else if (sender == BtnOverlay)
                _viewMode = "Overlay";
            else if (sender == BtnWipe)
                _viewMode = "Wipe";
            UpdateViewMode();
        }

        private void Channel_Click(object sender, RoutedEventArgs e)
        {
            _differenceChannel = BtnChannel.IsChecked == true;
            BtnChannel.Content = _differenceChannel ? "L-R" : "Mono";
            if (IsLoaded) OnLoaded(this, e);
        }

        private void Scale_Click(object sender, RoutedEventArgs e)
        {
            _linearScale = BtnScale.IsChecked == true;
            BtnScale.Content = _linearScale ? "Linear" : "Log";
            if (IsLoaded) OnLoaded(this, e);
        }

        private void Zoom_Click(object sender, RoutedEventArgs e)
        {
            _isFullZoom = BtnZoom.IsChecked ?? false;
            BtnZoom.Content = _isFullZoom ? "Full" : "Fit";
            UpdateLayout();
        }

        private void MergeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_imgB == null) return;
            MergeLabel.Text = $"{(int)e.NewValue}%";
            ApplyMerge();
            RecomputeDifferenceAsync().Observe(nameof(RecomputeDifferenceAsync));
        }

        private void OffsetSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_imgB == null) return;
            OffsetLabel.Text = $"{(int)e.NewValue} px";
            ApplyOffset();
            RecomputeDifferenceAsync().Observe(nameof(RecomputeDifferenceAsync));
        }

        private void WipeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_imgB == null) return;
            WipeLabel.Text = $"{(int)e.NewValue}%";
            UpdateWipe();
        }

    }
}
