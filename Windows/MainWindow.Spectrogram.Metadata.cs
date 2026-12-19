using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private readonly CancellationTokenSource _spectrogramExportCts = new();
    internal CancellationToken SpectrogramExportToken => _spectrogramExportCts.Token;
    internal string[] SpectrogramSourcePaths() => _files.Select(CueVirtualTracks.AudioPath).ToArray();

    /// <summary>The name an exported image starts with. A CUE track's title may hold any character, including '.'.</summary>
    internal static string SpectrogramFileStem(AudioFileInfo file) => file.IsCueVirtualTrack
        ? RenameNaming.SanitizeForFilename(file.FileName)
        : Path.GetFileNameWithoutExtension(file.FileName);

    private static string SpectrogramCacheKey(string path, bool linear, SpectrogramChannel channel, bool end, bool hiFi, SpectrogramOptions options)
    {
        var file = new FileInfo(path);
        return $"{path}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{linear}|{channel}|{end}|{hiFi}|{options.Window}|{options.Colormap}|{options.StartSeconds}|{options.EndSeconds}";
    }

    private void ApplySpectrogramLabels(BitmapSource bitmap)
    {
        var metadata = SpectrogramGenerator.GetMetadata(bitmap);
        if (metadata == null) return;
        // The gutter is as wide as its widest label; the picture starts 3 px after it.
        double gutter = SpectrogramAxes.FrequencyAxisWidth(metadata, System.Windows.Media.VisualTreeHelper.GetDpi(StripFrequencyAxis).PixelsPerDip);
        FreqLabelGrid.Width = gutter;
        SpectrogramScrollViewer.Margin = new Thickness(gutter + 3, 0, 0, 2);
        // The axis spans the image rather than the whole panel: a zoomed strip's scrollbar shortens it.
        StripFrequencyAxis.Painter = (dc, size) =>
        {
            double height = SpectrogramScrollViewer.ViewportHeight > 0 ? Math.Min(SpectrogramScrollViewer.ViewportHeight, size.Height) : size.Height;
            SpectrogramAxes.DrawFrequencyAxis(dc, metadata, new Rect(0, 0, size.Width, height), StripFrequencyAxis.Foreground,
                System.Windows.Media.VisualTreeHelper.GetDpi(StripFrequencyAxis).PixelsPerDip);
        };
        StripFrequencyAxis.InvalidateVisual();
        FreqLabelGrid.ToolTip = SpectrogramAxes.Describe(metadata);
    }

    /// <summary>Re-renders the strip after its colors or window changed elsewhere; the visualizer keeps its place.</summary>
    internal void ApplySpectrogramLook()
    {
        if (_visualizerMode || _mainWindowClosed) return;
        RenderSelectedSpectrogramAsync(FileGrid.SelectedItem as AudioFileInfo ?? _currentSpectrogramFile, debounce: true)
            .Observe(nameof(ApplySpectrogramLook), SpectrogramFailed);
    }

    /// <summary>
    /// The placeholder text when the selected row's audio is gone, or null for a real failure.
    /// A moved or deleted file, or a saved-report row with no file at all, is an expected state
    /// and must not fill the crash logs.
    /// </summary>
    internal static string? MissingSpectrogramSourceMessage(string? audioPath)
    {
        if (string.IsNullOrEmpty(audioPath)) return "No audio file is linked to this saved result.";
        // Decided by the file, not the exception type: a FileNotFoundException can also mean a
        // missing decoder or tool while the audio itself is fine, and that is a real failure.
        try { return File.Exists(audioPath) ? null : "This file was moved or deleted."; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private void SpectrogramFailed(Exception error) => SpectrogramFailed(error, logError: true);

    private void SpectrogramFailed(Exception error, bool logError)
    {
        if (logError && ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(error, "Spectrogram");
        if (_visualizerMode || _mainWindowClosed) return;
        SpectrogramLoading.Visibility = Visibility.Collapsed;
        SpectrogramPanel.Visibility = Visibility.Collapsed;
        SpectrogramPlaceholder.Text = "Could not generate spectrogram: " + error.Message;
        SpectrogramPlaceholder.Visibility = Visibility.Visible;
    }
}
