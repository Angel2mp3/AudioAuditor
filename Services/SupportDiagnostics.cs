using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;

namespace AudioQualityChecker.Services;

internal static class SupportDiagnostics
{
    internal readonly record struct DisplayState(int RenderTier, GpuRenderMode RenderMode, int Workers, bool Offline,
        RenderMode? AppliedRenderMode = null);

    // Only these fields are exported. Component messages may contain paths and must never be copied.
    internal static string Build(DisplayState display, Func<bool>? ffmpegProbe = null,
        Func<AiDetectorPackStatus>? neuralProbe = null, Func<AiDetectorPackStatus>? c2paProbe = null)
    {
        var report = new StringBuilder();
        void Add(string name, string value) => report.Append(name).Append(": ").AppendLine(value);
        Add("AudioAuditor", typeof(SupportDiagnostics).Assembly.GetName().Version?.ToString(3) ?? "Unknown");
        Add("Runtime", RuntimeInformation.FrameworkDescription);
        Add("Windows", Environment.OSVersion.VersionString);
        Add("Process architecture", RuntimeInformation.ProcessArchitecture.ToString());
        Add("Render tier", display.RenderTier.ToString(CultureInfo.InvariantCulture));
        Add("Render mode", display.RenderMode.ToString());
        if (display.AppliedRenderMode is { } applied) Add("Active render policy", applied.ToString());
        Add("Analysis workers", display.Workers.ToString(CultureInfo.InvariantCulture));
        Add("Offline mode", display.Offline ? "On" : "Off");
        Add("Working set MiB", Safe(() => (Process.GetCurrentProcess().WorkingSet64 / 1048576).ToString(CultureInfo.InvariantCulture)));
        Add("NAudio", typeof(NAudio.Wave.WaveFileReader).Assembly.GetName().Version?.ToString() ?? "Unknown");
        Add("FFmpeg", Safe(() => (ffmpegProbe ?? (() => FfmpegDecoder.IsAvailable))() ? "Available" : "Not installed"));
        Add("xHE-AAC decoding", Safe(() => AudioCodecProfile.XheAacSupportSummary((ffmpegProbe ?? (() => FfmpegDecoder.IsAvailable))())));
        static string State(AiDetectorPackStatus status) => status.Available ? "Installed and verified" : "Not installed or not verified";
        Add("Local neural detector pack", Safe(() => State((neuralProbe ?? LocalNeuralDetectorPackService.GetStatus)())));
        Add("C2PA verifier", Safe(() => State((c2paProbe ?? C2paProvenanceDetector.GetToolStatus)())));
        return report.ToString();
    }

    private static string Safe(Func<string> probe)
    {
        try { return probe(); }
        catch { return "Unavailable"; }
    }
}
