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
    // Spectrogram save/export handlers: single, all, view window, and multi-file
    // folder export. Extracted verbatim from MainWindow.xaml.cs (2026-06-05 split).
    public partial class MainWindow
    {
        // ═══════════════════════════════════════════
        //  Save Spectrogram (single)
        // ═══════════════════════════════════════════

        private void SaveSpectrogram_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileGrid.SelectedItems.OfType<AudioFileInfo>()
                                .Where(f => f.Status != AudioStatus.Corrupt).ToList();
            if (selected.Count == 0) return;
            if (selected.Count == 1) { SaveSpectrogramForFile(selected[0]).Observe(nameof(SaveSpectrogramForFile)); return; }

            // Multiple files — pick a folder
            var dlg = new OpenFolderDialog { Title = "Select folder for spectrograms" };
            if (dlg.ShowDialog() == true)
                SaveSpectrogramsToFolderAsync(selected, dlg.FolderName).Observe(nameof(SaveSpectrogramsToFolderAsync));
        }

        private void SpectrogramImage_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2 && _currentSpectrogramFile != null)
            {
                e.Handled = true;
                ExpandSpectrogram_Click(sender, e);
            }
        }

        private async Task SaveSpectrogramForFile(AudioFileInfo file)
        {
            var token = SpectrogramExportToken;
            if (file.Status == AudioStatus.Corrupt) return;

            var dialog = new SaveFileDialog
            {
                Title = "Save Spectrogram",
                FileName = $"{SpectrogramFileStem(file)}_spectrogram.png",
                Filter = "PNG Image|*.png",
                DefaultExt = ".png"
            };

            if (dialog.ShowDialog() == true)
            {
                try
                {
                    int exportWidth  = Math.Clamp((int)(file.DurationSeconds * 60.0), 800, 16000);
                    int exportHeight = 800;
                    string audioPath = CueVirtualTracks.AudioPath(file);
                    var sources = SpectrogramSourcePaths().Append(audioPath).ToArray();
                    ExportService.ValidateDestination(dialog.FileName, sources);
                    bool linear = _spectrogramLinearScale, hiFi = ThemeManager.SpectrogramHiFiMode, end = _spectrogramEndZoom;
                    var options = ThemeManager.SpectrogramViewOptions.ForFile(file) with { Parallelism = ThemeManager.MaxConcurrency };
                    var channel = _spectrogramChannel;
                    var raw = await Task.Run(() => SpectrogramGenerator.GenerateChecked(audioPath, options, exportWidth, exportHeight,
                        linear, channel, end ? 10 : 0, hiFi, token), token);
                    if (_mainWindowClosed) return;
                    var bitmap = RenderSpectrogramWithLabels(file, exportWidth, exportHeight, raw);
                    if (bitmap != null)
                    {
                        await Task.Run(() => SpectrogramImageFile.Save(bitmap, dialog.FileName, sources, token), token);
                        if (!_mainWindowClosed) StatusText.Text = $"Spectrogram saved: {dialog.FileName}";
                    }
                    else
                    {
                        ErrorDialog.Show("Save Failed", "Could not generate spectrogram for this file.", this);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex, "Spectrogram save");
                    if (!_mainWindowClosed) ErrorDialog.Show("Save Error", $"Error saving spectrogram:\n{ex.Message}", this);
                }
            }
        }

        /// <summary>
        /// Renders a spectrogram with its title, axes and level legend baked into the image.
        /// If preGenerated is provided, uses it instead of generating a new spectrogram.
        /// </summary>
        private BitmapSource? RenderSpectrogramWithLabels(AudioFileInfo file, int spectWidth, int spectHeight,
            BitmapSource? preGenerated = null)
        {
            var rawBitmap = preGenerated ?? SpectrogramGenerator.GenerateChecked(CueVirtualTracks.AudioPath(file), ThemeManager.SpectrogramViewOptions.ForFile(file),
                spectWidth, spectHeight, _spectrogramLinearScale, _spectrogramChannel, _spectrogramEndZoom ? 10 : 0,
                ThemeManager.SpectrogramHiFiMode, default);
            if (rawBitmap == null) return null;

            var metadata = SpectrogramGenerator.GetMetadata(rawBitmap);
            if (metadata == null) return null;
            int leftMargin  = 70;   // Hz labels
            int rightMargin = 84;   // dB scale strip
            int topMargin   = 28;   // Title bar
            int bottomMargin = 24;  // Time axis

            int rawW = spectWidth;
            int rawH = rawBitmap.PixelHeight;

            int totalWidth  = leftMargin + rawW + rightMargin;
            int totalHeight = topMargin + rawH + bottomMargin;

            var dv = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.NearestNeighbor);
            using (var dc = dv.RenderOpen())
            {
                // Background
                dc.DrawRectangle(Brushes.Black, null, new System.Windows.Rect(0, 0, totalWidth, totalHeight));

                // Draw spectrogram
                dc.DrawImage(rawBitmap, new System.Windows.Rect(leftMargin, topMargin, rawW, rawH));

                // Title — include bitrate and encoder info
                string bitrateInfo = file.ReportedBitrate > 0 ? $"  —  {file.ReportedBitrate} kbps" : "";
                string realBrInfo  = file.ActualBitrate > 0 ? $" (Real: {file.ActualBitrate} kbps)" : "";
                var titleText = new FormattedText(
                    $"{file.FileName}  —  {metadata.SampleRate:N0} Hz / {file.BitsPerSampleDisplay}  —  {file.Duration}{bitrateInfo}{realBrInfo}  —  {file.Status}",
                    System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                    11, Brushes.White, 1);
                titleText.MaxTextWidth = Math.Max(1, rawW - 8);
                titleText.MaxLineCount = 1;
                titleText.Trimming = TextTrimming.CharacterEllipsis;
                dc.DrawText(titleText, new System.Windows.Point(leftMargin + 4, 6));

                var labelBrush = new SolidColorBrush(Color.FromRgb(180, 180, 180));
                labelBrush.Freeze();
                var plot = new Rect(leftMargin, topMargin, rawW, rawH);
                SpectrogramAxes.DrawFrequencyAxis(dc, metadata, new Rect(0, topMargin, leftMargin, rawH), labelBrush, 1);
                SpectrogramAxes.DrawTimeAxis(dc, new Rect(leftMargin, topMargin + rawH, rawW, bottomMargin),
                    metadata.TimeAt(0), metadata.TimeAt(1), labelBrush, 1);
                SpectrogramAxes.DrawLegend(dc, metadata, new Rect(leftMargin + rawW + 2, topMargin, rightMargin - 2, rawH), labelBrush, 1);
                var referenceText = SpectrogramAxes.Label(metadata.IsSilent ? "No signal" : "dBFS", 9, labelBrush, 1);
                dc.DrawText(referenceText, new Point(leftMargin + rawW + 2, 6));
                if (ThemeManager.SpectrogramViewMarkers)
                    SpectrogramAxes.DrawMarkers(dc, metadata, plot, 1);
                if (ThemeManager.SpectrogramViewCutoff)
                    SpectrogramAxes.DrawCutoff(dc, metadata, plot, file.EffectiveFrequency, file.CutoffDropDb, 1);
            }

            var rtb = new RenderTargetBitmap(totalWidth, totalHeight, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }

        // ═══════════════════════════════════════════
        //  Save All Spectrograms
        // ═══════════════════════════════════════════

        internal static Task RunSpectrogramExportWorkers(int total, int maxConcurrency, CancellationToken token,
            Func<int, CancellationToken, ValueTask> render)
            => Parallel.ForEachAsync(Enumerable.Range(0, total), new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, maxConcurrency / 2),
                CancellationToken = token
            }, render);

        private async void SaveAllSpectrograms_Click(object sender, RoutedEventArgs e)
        {
            var token = SpectrogramExportToken;
            bool renderLinear = _spectrogramLinearScale, renderEnd = _spectrogramEndZoom,
                renderHiFi = ThemeManager.SpectrogramHiFiMode;
            var renderOptions = ThemeManager.SpectrogramViewOptions;
            var renderChannel = _spectrogramChannel;
            var sources = SpectrogramSourcePaths();

            try
            {
                if (_files.Count == 0)
                {
                    ErrorDialog.Show("Nothing to Save", "No files loaded.", this);
                    return;
                }

                var dialog = new OpenFolderDialog
                {
                    Title = "Select folder to save spectrograms"
                };

                if (dialog.ShowDialog() != true) return;

                string folder = dialog.FolderName;
                var filesToProcess = _files.Where(f => f.Status != AudioStatus.Corrupt).ToList();
                int total = filesToProcess.Count;
                int completed = 0;
                int failed = 0;

                // Resolved up front, single-threaded. The old inline `while (File.Exists(...))`
                // loop only worked because the export accidentally ran one file at a time; two
                // workers checking the same name concurrently would both see it free and one
                // would overwrite the other.
                var outputPaths = ResolveSpectrogramOutputPaths(filesToProcess, folder);

                AnalysisProgressPanel.Visibility = Visibility.Visible;
                AnalysisProgress.Maximum = total;
                AnalysisProgress.Value = 0;
                AnalysisEtaText.Text = "";
                _analysisStartTime = DateTime.UtcNow;
                StatusText.Text = $"Saving spectrograms 0 / {total}...";

                await RunSpectrogramExportWorkers(total, ThemeManager.MaxConcurrency, token, async (index, workerToken) =>
                {
                    try
                    {
                        await ThemeManager.WaitForMemoryAsync(workerToken);

                        string savePath = outputPaths[index];
                        var file = filesToProcess[index];

                        BitmapSource? rawBitmap;
                        ThreadPriority priority = Thread.CurrentThread.Priority;
                        Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                        try
                        {
                            rawBitmap = SpectrogramGenerator.GenerateChecked(CueVirtualTracks.AudioPath(file), renderOptions.ForFile(file),
                                1800, 600, renderLinear, renderChannel, renderEnd ? 10 : 0, renderHiFi, workerToken);
                        }
                        finally { Thread.CurrentThread.Priority = priority; }

                        if (rawBitmap != null)
                        {
                            // DrawingVisual requires STA.
                            var bitmap = await Dispatcher.InvokeAsync(
                                () => RenderSpectrogramWithLabels(file, 1800, 600, rawBitmap), DispatcherPriority.Normal, workerToken)
                                .Task.ConfigureAwait(false);
                            if (bitmap != null)
                                SpectrogramImageFile.Save(bitmap, savePath, sources, workerToken);
                            else Interlocked.Increment(ref failed);
                        }
                        else Interlocked.Increment(ref failed);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex, "Spectrogram export");
                        Interlocked.Increment(ref failed);
                    }
                    Interlocked.Increment(ref completed);
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (token.IsCancellationRequested || _mainWindowClosed) return;
                        int c = Volatile.Read(ref completed);
                        AnalysisProgress.Value = c;
                        StatusText.Text = $"Saving spectrograms {c} / {total}...";
                        UpdateAnalysisEta(c, total);
                    });
                });

                if (token.IsCancellationRequested || _mainWindowClosed) return;

                AnalysisProgressPanel.Visibility = Visibility.Collapsed;
                AnalysisEtaText.Text = "";
                string msg = failed > 0
                    ? $"Saved {completed - failed} / {total} spectrograms to {folder} ({failed} failed)"
                    : $"Saved {completed} spectrograms to {folder}";
                StatusText.Text = msg;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SaveAllSpectrograms_Click] {ex}");
                if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex, "Spectrogram export");
                if (_mainWindowClosed) return;
                StatusText.Text = "Save failed: " + ex.Message;
                AnalysisProgressPanel.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>Public bridge used by SpectrogramViewWindow to render with labels.</summary>
        public BitmapSource? RenderSpectrogramForViewer(AudioFileInfo file, int w, int h,
            BitmapSource? preGenerated = null)
            => RenderSpectrogramWithLabels(file, w, h, preGenerated);

        public void ClearSpectrogramCache()
        {
            _spectrogramCache.Clear();
            _spectrogramCacheLru.Clear();
        }

        public int SpectrogramCacheCount => _spectrogramCache.Count;

        // ═══════════════════════════════════════════
        //  Spectrogram View Window
        // ═══════════════════════════════════════════

        private void ViewSpectrogram_Click(object sender, RoutedEventArgs e)
        {
            if (FileGrid.SelectedItem is AudioFileInfo file && file.Status != AudioStatus.Corrupt)
                SpectrogramViewWindow.ShowFor(file, this);
        }

        private void ExpandSpectrogram_Click(object sender, RoutedEventArgs e)
        {
            if (_currentSpectrogramFile is { Status: not AudioStatus.Corrupt } file)
                SpectrogramViewWindow.ShowFor(file, this, _spectrogramChannel, _spectrogramLinearScale, _spectrogramEndZoom);
        }

        // ═══════════════════════════════════════════
        //  Multi-file spectrogram export (folder)
        // ═══════════════════════════════════════════

        /// <summary>
        /// One output PNG path per input file, de-duplicated against both the folder's existing
        /// contents and the names already claimed earlier in this batch. Resolved single-threaded
        /// before any export starts, because <c>File.Exists</c> is not a reservation — under
        /// parallel export two workers see the same name free and one silently overwrites the other.
        /// </summary>
        private static List<string> ResolveSpectrogramOutputPaths(List<AudioFileInfo> files, string folder)
        {
            var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var paths = new List<string>(files.Count);

            foreach (var file in files)
            {
                string stem = SpectrogramFileStem(file);
                string candidate = IOPath.Combine(folder, $"{stem}_spectrogram.png");
                int n = 1;
                while (claimed.Contains(candidate) || File.Exists(candidate))
                    candidate = IOPath.Combine(folder, $"{stem}_spectrogram_{n++}.png");

                claimed.Add(candidate);
                paths.Add(candidate);
            }

            return paths;
        }

        private async Task SaveSpectrogramsToFolderAsync(List<AudioFileInfo> files, string folder)
        {
            var token = SpectrogramExportToken;
            bool renderLinear = _spectrogramLinearScale, renderEnd = _spectrogramEndZoom,
                renderHiFi = ThemeManager.SpectrogramHiFiMode;
            var renderOptions = ThemeManager.SpectrogramViewOptions;
            var renderChannel = _spectrogramChannel;
            var sources = SpectrogramSourcePaths();

            int total = files.Count;
            int completed = 0;
            int failed = 0;

            int maxParallel = Math.Max(1, ThemeManager.MaxConcurrency / 2);
            using var sem = new SemaphoreSlim(maxParallel);

            // This export has always run in parallel, so its inline File.Exists loop was a race:
            // two workers could pick the same free name and one would overwrite the other.
            var outputPaths = ResolveSpectrogramOutputPaths(files, folder);

            AnalysisProgressPanel.Visibility = Visibility.Visible;
            AnalysisProgress.Maximum = total;
            AnalysisProgress.Value = 0;
            _analysisStartTime = DateTime.UtcNow;
            StatusText.Text = $"Saving spectrograms 0 / {total}...";

            var tasks = files.Select(async (file, index) =>
            {
                await sem.WaitAsync(token);
                try
                {
                    await ThemeManager.WaitForMemoryAsync(token);
                    int exportWidth  = Math.Clamp((int)(file.DurationSeconds * 60.0), 800, 16000);
                    int exportHeight = 800;
                    string outPath = outputPaths[index];

                    var raw = await Task.Run(() => SpectrogramGenerator.GenerateChecked(
                        CueVirtualTracks.AudioPath(file), renderOptions.ForFile(file), exportWidth, exportHeight,
                        renderLinear, renderChannel,
                        renderEnd ? 10 : 0,
                        renderHiFi, token), token);

                    if (raw != null)
                    {
                        // DrawingVisual requires STA — marshal explicitly rather than assuming the
                        // await above resumed on the dispatcher.
                        var bitmap = await Dispatcher.InvokeAsync(() =>
                            RenderSpectrogramWithLabels(file, exportWidth, exportHeight, raw));
                        if (bitmap != null)
                        {
                            string save = outPath;
                            await Task.Run(() =>
                            {
                                SpectrogramImageFile.Save(bitmap, save, sources, token);
                            });
                        }
                        else Interlocked.Increment(ref failed);
                    }
                    else Interlocked.Increment(ref failed);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Interlocked.Increment(ref failed); if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex, "Spectrogram export"); }
                finally { sem.Release(); }

                int c = Interlocked.Increment(ref completed);
                await Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || _mainWindowClosed) return;
                    AnalysisProgress.Value = c;
                    StatusText.Text = $"Saving spectrograms {c} / {total}...";
                    UpdateAnalysisEta(c, total);
                });
            });

            await Task.WhenAll(tasks);
            if (token.IsCancellationRequested || _mainWindowClosed) return;
            AnalysisProgressPanel.Visibility = Visibility.Collapsed;
            AnalysisEtaText.Text = "";
            StatusText.Text = failed > 0
                ? $"Saved {total - failed} / {total} spectrograms to {folder} ({failed} failed)"
                : $"Saved {total} spectrograms to {folder}";
        }
    }
}
