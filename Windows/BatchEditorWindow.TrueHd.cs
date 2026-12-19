using System.Windows;
using System.Windows.Controls;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class BatchEditorWindow
{
    private void ConfigureExtendedFormats()
    {
        BtnFfmpegDownload.Content = "Enable extended formats…";
        BtnFfmpegDownload.Click -= FfmpegDownload_Click;
        BtnFfmpegDownload.Click += (_, _) => { new ExtendedFormatsWindow { Owner = this }.ShowDialog(); RefreshFfmpegAvailability(); };
        if (ConvertFfmpegWarning.Children.OfType<TextBlock>().FirstOrDefault() is { } message)
            message.Text = "Enable extended formats for conversion, or select an installed FFmpeg executable.";
    }

    private async Task ConvertManagedTrueHdAsync()
    {
        var options = BuildConvertOptions();
        string warning = options.DeleteOriginal ? "\n\nOriginals will be DELETED after a successful conversion." : "";
        if (!ErrorDialog.Confirm("Convert Files", $"Convert {_files.Count} files to WAV?{warning}", this,
                severity: options.DeleteOriginal ? AlertSeverity.Warning : AlertSeverity.Question)) return;
        _convertCts?.Cancel(); _convertCts?.Dispose(); _convertCts = new();
        var token = _convertCts.Token;
        SetBusy(true, "Converting…");
        try
        {
            var progress = new Progress<(int done, int total, string fileName)>(p => StatusText.Text = $"Converting {p.done}/{p.total}: {p.fileName}");
            var result = await Task.Run(() => new AudioConversionService().ConvertAsync(_files, options, progress, token), token);
            MetadataChanged |= result.Converted > 0;
            StatusText.Text = $"Converted {result.Converted} files; {result.Skipped} skipped; {result.Failed} failed.";
            if (result.Errors.Count > 0) StatusText.Text += " " + result.Errors[0];
            ShowRetainedConversionOriginals(result);
        }
        catch (OperationCanceledException) { StatusText.Text = "Conversion cancelled."; }
        catch (Exception e) { StatusText.Text = "Conversion failed: " + e.Message; }
        finally { SetBusy(false); }
    }

    private void ShowRetainedConversionOriginals(AudioConversionResult result)
    {
        var retained = result.FileResults.Where(row => row.Outcome == AudioConversionService.OriginalKeptOutcome).ToArray();
        if (retained.Length == 0) return;
        StatusText.Text += $" Originals kept: {retained.Length}.";
        ErrorDialog.ShowWarning("Original Files Kept",
            string.Join("\n", retained.Take(20).Select(row => $"{System.IO.Path.GetFileName(row.SourcePath)}: {row.Error}"))
                + (retained.Length > 20 ? $"\n… and {retained.Length - 20:N0} more files." : ""), this);
    }
}
