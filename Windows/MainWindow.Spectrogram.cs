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
    // Spectrogram generation/preview within the main window (analysis view).
    // Extracted verbatim from MainWindow.xaml.cs (2026-06-05 large-file split).
    public partial class MainWindow
    {
        // ═══════════════════════════════════════════
        //  Spectrogram
        // ═══════════════════════════════════════════

        internal bool TryGetSpectrogramPlaybackPosition(AudioFileInfo file, out double seconds)
        {
            seconds = 0;
            if (!ReferenceEquals(_playbackTrack, file) || _playbackLoadCts != null || (!_player.IsPlaying && !_player.IsPaused)) return false;
            seconds = _player.CurrentPosition.TotalSeconds;
            return true;
        }

        internal bool TrySeekSpectrogram(AudioFileInfo file, double seconds)
        {
            if (!TryGetSpectrogramPlaybackPosition(file, out _)) return false;
            CommitPlayerSeek(Math.Clamp(seconds, 0, Math.Max(0, _player.TotalDuration.TotalSeconds)));
            return true;
        }

        // Spectrogram serialization to prevent concurrent file access issues
        private readonly SemaphoreSlim _spectrogramSemaphore = new(1, 1);

        // Monotonic id of the latest spectrogram request. A superseded/cancelled request
        // must never strand the "Generating…" spinner that a newer request now owns.
        private int _spectrogramRequestId;

        // Stops an in-flight request from painting over a state that no longer wants it (Clear All,
        // or a corrupt row's "Cannot generate" message); the reqId check drops its result.
        private void InvalidateSpectrogramRequest()
        {
            _spectrogramCts?.Cancel();
            _spectrogramRequestId++;
        }

        private async void FileGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
            => await RenderSelectedSpectrogramAsync(FileGrid.SelectedItem as AudioFileInfo, debounce: true);

        // A render asked for while the strip could not be seen, to run when it can.
        private bool _spectrogramRenderDeferred;

        // Now Playing covers the library, or the window is minimized or in the tray: nobody can see
        // the strip. Every track change selects a row, and each selection used to run a full spectrum
        // pass for an image no one was looking at.
        private bool IsSpectrogramStripHidden() =>
            !NowPlayingWorkCoordinator.CanRenderLibrarySpectrogram(CaptureNowPlayingWorkState());

        private void FlushDeferredSpectrogram()
        {
            if (!_spectrogramRenderDeferred || IsSpectrogramStripHidden()) return;
            _spectrogramRenderDeferred = false;
            ObserveUiTask(RenderSelectedSpectrogramAsync(FileGrid.SelectedItem as AudioFileInfo ?? _currentSpectrogramFile, debounce: false),
                nameof(RenderSelectedSpectrogramAsync));
        }

        private async Task RenderSelectedSpectrogramAsync(AudioFileInfo? selectedFile, bool debounce)
        {
            ClearStripDetail();
            if (selectedFile == null)
            {
                InvalidateSpectrogramRequest();
                SpectrogramPlaceholder.Text = "Select a file to view its spectrogram";
                SpectrogramPlaceholder.Visibility = Visibility.Visible;
                SpectrogramLoading.Visibility = Visibility.Collapsed;
                SpectrogramPanel.Visibility = Visibility.Collapsed;
                _currentSpectrogramFile = null;
                return;
            }

            if (!string.IsNullOrEmpty(selectedFile.ImportedReportPath) && selectedFile.ImportedAudioUnavailable)
            {
                InvalidateSpectrogramRequest();
                SpectrogramPlaceholder.Text = "Source audio is unavailable. Saved report results remain available.";
                SpectrogramPlaceholder.Visibility = Visibility.Visible;
                SpectrogramLoading.Visibility = Visibility.Collapsed;
                SpectrogramPanel.Visibility = Visibility.Collapsed;
                _currentSpectrogramFile = null;
                return;
            }

            if (selectedFile.Status == AudioStatus.Corrupt)
            {
                InvalidateSpectrogramRequest();
                SpectrogramPlaceholder.Text = $"Cannot generate spectrogram — {selectedFile.ErrorMessage}";
                SpectrogramPlaceholder.Visibility = Visibility.Visible;
                SpectrogramLoading.Visibility = Visibility.Collapsed;
                SpectrogramPanel.Visibility = Visibility.Collapsed;
                _currentSpectrogramFile = null;
                return;
            }

            _currentSpectrogramFile = selectedFile;
            object selectionAtRequest = FileGrid.SelectedItem;
            _spectrogramCts?.Cancel();
            _spectrogramCts = new CancellationTokenSource();
            var token = _spectrogramCts.Token;
            bool renderLinear = _spectrogramLinearScale, renderHiFi = ThemeManager.SpectrogramHiFiMode,
                renderEnd = _spectrogramEndZoom;
            var renderOptions = ThemeManager.SpectrogramStripOptions.ForFile(selectedFile) with { Parallelism = ThemeManager.MaxConcurrency };
            var renderChannel = _spectrogramChannel;
            string audioPath = CueVirtualTracks.AudioPath(selectedFile);
            int reqId = ++_spectrogramRequestId;

            SpectrogramPlaceholder.Visibility = Visibility.Collapsed;

            // Hidden strip: the request above already cancelled any render in flight. Remember the
            // selection and draw it when the strip is next visible.
            if (!_visualizerMode && IsSpectrogramStripHidden())
            {
                _spectrogramRenderDeferred = true;
                return;
            }

            // In visualizer mode, show visualizer immediately instead of "Generating spectrogram..."
            if (_visualizerMode)
            {
                SpectrogramLoading.Visibility = Visibility.Collapsed;
                SpectrogramPanel.Visibility = Visibility.Visible;
                SpectrogramImage.Visibility = Visibility.Collapsed;
                VisualizerCanvas.Visibility = Visibility.Visible;
                FreqLabelGrid.Visibility = Visibility.Collapsed;
                BtnVisualizerStyle.Visibility = Visibility.Visible;
                if ((_player.IsPlaying || _player.IsPaused) && _player.CurrentFile != null &&
                    string.Equals(selectedFile.FilePath, _player.CurrentFile, StringComparison.OrdinalIgnoreCase))
                {
                    if (_player.IsPlaying) StartVisualizer();
                }
                // Visualizer mode: only update title if selected file IS the playing file
                // (showing a different song's name while the visualizer plays another would be wrong)
                if (!_player.IsPlaying && !_player.IsPaused ||
                    _player.CurrentFile == null ||
                    string.Equals(selectedFile.FilePath, _player.CurrentFile, StringComparison.OrdinalIgnoreCase))
                {
                    SpectrogramTitle.Text = BuildSpectrogramTitle(selectedFile);
                    _currentSpectrogramFile = selectedFile;
                }
                return;
            }
            else
            {
                bool hasImage = SpectrogramImage.Source != null;
                SpectrogramLoading.Visibility = hasImage ? Visibility.Collapsed : Visibility.Visible;
                SpectrogramPanel.Visibility = hasImage ? Visibility.Visible : Visibility.Collapsed;
                SpectrogramImage.Opacity = 0.45;
                SpectrogramTitle.Text = "Generating spectrogram...";
            }

            // Debounce rapid selection changes. If the selection moved on during the delay, a
            // newer request is already running and owns the spectrogram UI, so just bail out.
            // (We intentionally no longer skip on double-click: playback starts on its own path,
            // and skipping here left the "Generating…" spinner stranded for every played file.)
            if (debounce) await Task.Delay(200);
            if (token.IsCancellationRequested || reqId != _spectrogramRequestId || FileGrid.SelectedItem != selectionAtRequest) return;

            try
            {
                // Check in-memory spectrogram cache first
                string spectCacheKey = await Task.Run(() => SpectrogramCacheKey(audioPath, renderLinear, renderChannel, renderEnd, renderHiFi, renderOptions), token);
                BitmapSource? bitmap;
                if (_spectrogramCache.TryGetValue(spectCacheKey, out var cachedBitmap))
                {
                    bitmap = cachedBitmap;
                    // Bump to most-recently-used
                    _spectrogramCacheLru.Remove(spectCacheKey);
                    _spectrogramCacheLru.AddLast(spectCacheKey);
                }
                else
                {
                    // Serialize spectrogram generation to prevent concurrent file access
                    await _spectrogramSemaphore.WaitAsync(token);
                    try
                    {
                        bitmap = await Task.Run(() =>
                            SpectrogramGenerator.GenerateChecked(audioPath, renderOptions, 1200, 400, renderLinear, renderChannel, renderEnd ? 10 : 0, renderHiFi, token), token);
                    }
                    finally
                    {
                        _spectrogramSemaphore.Release();
                    }
                    if (bitmap != null)
                    {
                        // Store in cache with LRU eviction
                        if (_spectrogramCacheLru.Count >= SpectrogramCacheMaxEntries)
                        {
                            string? oldest = _spectrogramCacheLru.First?.Value;
                            if (oldest != null) { _spectrogramCache.Remove(oldest); _spectrogramCacheLru.RemoveFirst(); }
                        }
                        _spectrogramCache[spectCacheKey] = bitmap;
                        _spectrogramCacheLru.AddLast(spectCacheKey);
                    }
                }

                if (token.IsCancellationRequested) return;
                if (reqId != _spectrogramRequestId) return; // a newer selection now owns the UI

                if (bitmap != null)
                {
                    SpectrogramImage.Source = bitmap;
                    SpectrogramImage.Opacity = 1;
                    _currentSpectrogramFile = selectedFile;
                    _spectrogramZoomLevel = 1.0;
                    UpdateZoomButton();
                    if (SpectrogramScrollViewer != null)
                    {
                        SpectrogramImage.Width = SpectrogramScrollViewer.ActualWidth;
                        SpectrogramImage.Height = SpectrogramScrollViewer.ActualHeight;
                        AlignStripHeight();
                        SpectrogramScrollViewer.ScrollToHorizontalOffset(0);
                    }

                    // Spectrogram mode: always show the selected file's info in the title.
                    // The spectrogram image already shows the selected file, so the title should match.
                    // Visualizer mode: only update title if selected file IS the playing file,
                    // since the visualizer always shows what's currently playing.
                    bool showSelectedInTitle = !_visualizerMode;
                    if (!showSelectedInTitle)
                    {
                        // In visualizer mode, allow update if nothing is playing or if selected == playing
                        if (!_player.IsPlaying && !_player.IsPaused ||
                            _player.CurrentFile == null ||
                            string.Equals(selectedFile.FilePath, _player.CurrentFile, StringComparison.OrdinalIgnoreCase))
                            showSelectedInTitle = true;
                    }

                    if (showSelectedInTitle)
                    {
                        SpectrogramTitle.Text = BuildSpectrogramTitle(selectedFile);
                    }

                    ApplySpectrogramLabels(bitmap);

                    SpectrogramLoading.Visibility = Visibility.Collapsed;
                    SpectrogramPanel.Visibility = Visibility.Visible;

                    // Apply visualizer mode
                    if (_visualizerMode)
                    {
                        SpectrogramImage.Visibility = Visibility.Collapsed;
                        VisualizerCanvas.Visibility = Visibility.Visible;
                        FreqLabelGrid.Visibility = Visibility.Collapsed;
                        BtnVisualizerStyle.Visibility = Visibility.Visible;
                        if (_player.IsPlaying) StartVisualizer();
                    }
                    else
                    {
                        SpectrogramImage.Visibility = Visibility.Visible;
                        VisualizerCanvas.Visibility = Visibility.Collapsed;
                        FreqLabelGrid.Visibility = Visibility.Visible;
                        BtnVisualizerStyle.Visibility = Visibility.Collapsed;
                    }
                }
                else
                {
                    SpectrogramLoading.Visibility = Visibility.Collapsed;

                    // In visualizer mode, don't show error text — keep visualizer visible
                    if (_visualizerMode)
                    {
                        SpectrogramPlaceholder.Visibility = Visibility.Collapsed;
                        SpectrogramPanel.Visibility = Visibility.Visible;
                        SpectrogramImage.Visibility = Visibility.Collapsed;
                        VisualizerCanvas.Visibility = Visibility.Visible;
                        FreqLabelGrid.Visibility = Visibility.Collapsed;
                        BtnVisualizerStyle.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        SpectrogramPlaceholder.Text = "Could not generate spectrogram for this file";
                        SpectrogramPlaceholder.Visibility = Visibility.Visible;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // If this is still the latest request (nothing superseded it), don't leave the
                // "Generating…" spinner up forever.
                if (reqId == _spectrogramRequestId && !_visualizerMode)
                {
                    SpectrogramLoading.Visibility = Visibility.Collapsed;
                    SpectrogramPlaceholder.Text = "Select a file to view its spectrogram";
                    SpectrogramPlaceholder.Visibility = Visibility.Visible;
                }
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested && reqId == _spectrogramRequestId)
                {
                    string? missingSource = MissingSpectrogramSourceMessage(audioPath);
                    SpectrogramFailed(ex, logError: missingSource == null);
                    SpectrogramLoading.Visibility = Visibility.Collapsed;

                    if (_visualizerMode)
                    {
                        SpectrogramPlaceholder.Visibility = Visibility.Collapsed;
                        SpectrogramPanel.Visibility = Visibility.Visible;
                        SpectrogramImage.Visibility = Visibility.Collapsed;
                        VisualizerCanvas.Visibility = Visibility.Visible;
                        FreqLabelGrid.Visibility = Visibility.Collapsed;
                        BtnVisualizerStyle.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        SpectrogramPlaceholder.Text = missingSource ?? "Could not generate spectrogram: " + ex.Message;
                        SpectrogramPlaceholder.Visibility = Visibility.Visible;
                    }
                }
            }
        }
    }
}
