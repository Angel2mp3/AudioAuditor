using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

/// <summary>
/// HDCD detection through FFmpeg's <c>hdcd</c> audio filter, run as a separate process and
/// discarding its output. The filter logs one summary line when it closes; that line is the
/// whole interface (libavfilter/af_hdcd.c, <c>uninit</c>).
/// </summary>
public static class HdcdDetector
{
    private static readonly Regex Summary = new(
        @"HDCD detected: (?<yes>yes|no)(?:, peak_extend: (?<pe>[^,]+), max_gain_adj: (?<gain>-?[0-9.]+) dB, transient_filter: (?<tf>detected|not detected), detectable errors: (?<err>\d+))?",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>HDCD only exists on 16-bit, 44.1 kHz stereo — the Red Book CD format.</summary>
    public static bool Eligible(AudioFileInfo info)
        => info.SampleRate == 44100 && info.BitsPerSample == 16 && info.Channels == 2
        && AudioAnalyzer.IsLosslessFile(info);

    public static HdcdResult Detect(string filePath, CancellationToken ct = default)
    {
        string? ffmpeg = AudioConversionService.FindFfmpeg();
        if (ffmpeg == null)
            return new HdcdResult { NotCheckedReason = "HDCD detection needs the extended formats (FFmpeg) to be enabled." };

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-hide_banner", "-nostats", "-nostdin", "-i", filePath, "-map", "0:a:0", "-af", "hdcd", "-f", "null", "-" })
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        process.Start();
        using var killOnCancel = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });
        // Drain both pipes so neither buffer can fill and stall FFmpeg.
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        string stderr = process.StandardError.ReadToEnd();
        stdout.Wait(CancellationToken.None);
        process.WaitForExit();
        ct.ThrowIfCancellationRequested();

        return Parse(stderr) ?? new HdcdResult { NotCheckedReason = "HDCD detection could not read this file." };
    }

    /// <summary>Reads FFmpeg's closing summary line; null when it is absent.</summary>
    internal static HdcdResult? Parse(string stderr)
    {
        var match = Summary.Match(stderr ?? "");
        if (!match.Success) return null;
        if (match.Groups["yes"].Value != "yes") return new HdcdResult();
        return new HdcdResult
        {
            Detected = true,
            PeakExtend = match.Groups["pe"].Value.Trim(),
            MaxGainAdjustmentDb = double.TryParse(match.Groups["gain"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var gain) ? gain : 0,
            TransientFilter = match.Groups["tf"].Value == "detected",
            DetectableErrors = int.TryParse(match.Groups["err"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var errors) ? errors : 0,
        };
    }
}
