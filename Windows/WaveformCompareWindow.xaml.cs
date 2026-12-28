using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AudioQualityChecker.Services;
using WpfPath = System.Windows.Shapes.Path;

namespace AudioQualityChecker
{
    public partial class WaveformCompareWindow : Window
    {
        private readonly string _fileA;
        private readonly string _fileB;
        private WaveformStreamMeasurement? _measurement;
        private CancellationTokenSource? _loadCancellation;
        private CancellationTokenSource? _envelopeCancellation;
        private int _pendingWidth;
        private bool _closed;
        private static readonly SemaphoreSlim WaveformWorkers = new(1);

        private (double min, double max)[]? _envA;
        private (double min, double max)[]? _envB;

        private readonly DispatcherTimer _renderDebounce;

        public WaveformCompareWindow(string fileA, string fileB)
        {
            InitializeComponent();
            _fileA = fileA;
            _fileB = fileB;
            FileALabel.Text = System.IO.Path.GetFileName(fileA);
            FileBLabel.Text = System.IO.Path.GetFileName(fileB);

            _renderDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _renderDebounce.Tick += async (_, _) =>
            {
                _renderDebounce.Stop();
                await RenderLatestAsync();
            };

            Loaded += async (_, _) => await LoadAndRender();
            Closed += (_, _) =>
            {
                _closed = true;
                _renderDebounce.Stop();
                _loadCancellation?.Cancel();
                _envelopeCancellation?.Cancel();
            };
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2) return;
            this.SafeDragMove();
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
        private void Canvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if ((int)e.PreviousSize.Width != (int)e.NewSize.Width)
            {
                _envelopeCancellation?.Cancel();
                _envA = null;
                _envB = null;
            }
            _renderDebounce.Stop();
            _renderDebounce.Start();
        }

        private void MergeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (MergeLabel != null)
                MergeLabel.Text = $"{(int)MergeSlider.Value}%";
            _renderDebounce.Stop();
            _renderDebounce.Start();
        }

        private void OffsetSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (OffsetLabel != null)
                OffsetLabel.Text = $"{(int)OffsetSlider.Value} px";
            _renderDebounce.Stop();
            _renderDebounce.Start();
        }

        private async Task LoadAndRender()
        {
            if (_closed || _loadCancellation != null || _measurement != null) return;
            using var cancellation = new CancellationTokenSource();
            _loadCancellation = cancellation;
            StatsText.Text = "Loading waveforms...";
            try
            {
                var measurement = await RunWaveformWork(
                    token => WaveformStreamComparison.Align(_fileA, _fileB, token), cancellation.Token);
                if (_closed || cancellation.IsCancellationRequested) return;
                if (measurement.ComparedSamples == 0)
                {
                    StatsText.Text = "One or both files have no audio samples.";
                    return;
                }
                _measurement = measurement;
                StatsText.Text = $"Correlation: {measurement.Correlation:P1}  |  RMS Diff: {measurement.RmsDifference:F4}  |  Peak Diff: {measurement.PeakDifference:F4}  |  Samples: {measurement.ComparedSamples:N0}"
                    + (measurement.AlignmentNote.Length > 0 ? "\n" + measurement.AlignmentNote : "");
                await RenderLatestAsync();
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!_closed) StatsText.Text = $"Error: {ex.Message}";
            }
            finally { _loadCancellation = null; }
        }

        private async Task RenderLatestAsync()
        {
            if (_closed || _measurement is not { } measurement) return;
            int points = (int)WaveCanvas.ActualWidth;
            if (points < 10 || WaveCanvas.ActualHeight < 10) return;
            if (_envA?.Length == points && _envB?.Length == points)
            {
                RenderWaveforms();
                return;
            }
            if (_pendingWidth == points && _envelopeCancellation is { IsCancellationRequested: false }) return;

            _envelopeCancellation?.Cancel();
            using var cancellation = new CancellationTokenSource();
            _envelopeCancellation = cancellation;
            _pendingWidth = points;
            try
            {
                var (a, b) = await RunWaveformWork(token => (
                    WaveformStreamComparison.ReadEnvelope(_fileA, measurement.FramesA, points, token),
                    WaveformStreamComparison.ReadEnvelope(_fileB, measurement.FramesB, points, token)), cancellation.Token);
                if (_closed || cancellation.IsCancellationRequested || points != (int)WaveCanvas.ActualWidth) return;
                _envA = Array.ConvertAll(a, point => (point.Min, point.Max));
                _envB = Array.ConvertAll(b, point => (point.Min, point.Max));
                RenderWaveforms();
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!_closed && !cancellation.IsCancellationRequested) StatsText.Text = $"Error: {ex.Message}";
            }
            finally
            {
                if (ReferenceEquals(_envelopeCancellation, cancellation)) _envelopeCancellation = null;
            }
        }

        private static async Task<T> RunWaveformWork<T>(Func<CancellationToken, T> work, CancellationToken token)
        {
            await WaveformWorkers.WaitAsync(token).ConfigureAwait(false);
            try { return await Task.Run(() => work(token), token).ConfigureAwait(false); }
            finally { WaveformWorkers.Release(); }
        }

        /// <summary>
        /// Renders both waveforms on a single canvas.
        /// Merge slider (0-100%) controls vertical separation:
        ///   0% = File A in top quarter, File B in bottom quarter (fully apart)
        ///   100% = both drawn at center (fully overlapping)
        /// </summary>
        private void RenderWaveforms()
        {
            WaveCanvas.Children.Clear();
            if (_envA == null || _envB == null) return;

            double w = WaveCanvas.ActualWidth;
            double h = WaveCanvas.ActualHeight;
            if (w < 10 || h < 10) return;

            int points = (int)w;

            if (_envA.Length != points || _envB.Length != points) return;

            int offset = (int)OffsetSlider.Value;
            double merge = MergeSlider.Value / 100.0;

            // Vertical centers for each waveform
            // At merge=0: A center is at 25% height, B center is at 75%
            // At merge=1: both centers converge to 50%
            double centerA = h * (0.25 + 0.25 * merge);
            double centerB = h * (0.75 - 0.25 * merge);
            double waveHeight = h * 0.45; // available amplitude space for each waveform

            // Draw center reference line
            var centerLine = new System.Windows.Shapes.Line
            {
                X1 = 0, X2 = w,
                Y1 = h / 2, Y2 = h / 2,
                Stroke = new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)),
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 4, 4 },
                IsHitTestVisible = false
            };
            WaveCanvas.Children.Add(centerLine);

            // Draw File A waveform at centerA
            DrawWaveform(WaveCanvas, _envA, points, centerA, waveHeight, 0,
                Color.FromArgb(180, 91, 155, 213));

            // Draw File B waveform at centerB with horizontal offset
            if (_envB != null)
                DrawWaveform(WaveCanvas, _envB, points, centerB, waveHeight, offset,
                    Color.FromArgb(160, 229, 115, 115));

            // Draw difference waveform when waveforms are close enough (merge > 30%)
            if (merge > 0.3 && _envA != null && _envB != null)
            {
                double diffCenter = (centerA + centerB) / 2;
                byte diffAlpha = (byte)(120 * Math.Min(1.0, (merge - 0.3) / 0.7));
                DrawDifference(WaveCanvas, _envA, _envB, Math.Min(points, _envB.Length), diffCenter, waveHeight, offset,
                    Color.FromArgb(diffAlpha, 129, 199, 132));
            }
        }

        private static void DrawWaveform(Canvas canvas, (double min, double max)[] env, int points,
            double centerY, double height, int offset, Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                double scale = (height / 2) * 0.9;
                int firstIdx = Math.Max(0, -offset);
                int lastIdx = Math.Min(points, env.Length - offset);
                if (firstIdx >= lastIdx) return;

                ctx.BeginFigure(new Point(firstIdx, centerY - env[firstIdx + offset].max * scale), true, true);
                for (int i = firstIdx + 1; i < lastIdx; i++)
                {
                    int si = i + offset;
                    if (si < 0 || si >= env.Length) continue;
                    ctx.LineTo(new Point(i, centerY - env[si].max * scale), true, false);
                }
                for (int i = lastIdx - 1; i >= firstIdx; i--)
                {
                    int si = i + offset;
                    if (si < 0 || si >= env.Length) continue;
                    ctx.LineTo(new Point(i, centerY - env[si].min * scale), true, false);
                }
            }
            geometry.Freeze();

            canvas.Children.Add(new WpfPath
            {
                Data = geometry,
                Fill = brush,
                IsHitTestVisible = false
            });
        }

        private static void DrawDifference(Canvas canvas, (double min, double max)[] envA,
            (double min, double max)[] envB, int points, double centerY, double height,
            int offset, Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                double scale = (height / 2) * 0.9;
                int firstIdx = Math.Max(0, Math.Max(0, -offset));
                int lastIdx = Math.Min(points, Math.Min(envA.Length, envB.Length - offset));
                if (firstIdx >= lastIdx) return;

                int si0 = firstIdx + offset;
                double diffMax0 = envA[firstIdx].max - envB[si0].max;
                ctx.BeginFigure(new Point(firstIdx, centerY - diffMax0 * scale * 3), true, true);
                for (int i = firstIdx + 1; i < lastIdx; i++)
                {
                    int si = i + offset;
                    if (si < 0 || si >= envB.Length) continue;
                    double d = envA[i].max - envB[si].max;
                    ctx.LineTo(new Point(i, centerY - d * scale * 3), true, false);
                }
                for (int i = lastIdx - 1; i >= firstIdx; i--)
                {
                    int si = i + offset;
                    if (si < 0 || si >= envB.Length) continue;
                    double d = envA[i].min - envB[si].min;
                    ctx.LineTo(new Point(i, centerY - d * scale * 3), true, false);
                }
            }
            geometry.Freeze();

            canvas.Children.Add(new WpfPath
            {
                Data = geometry,
                Fill = brush,
                IsHitTestVisible = false
            });
        }
    }
}
