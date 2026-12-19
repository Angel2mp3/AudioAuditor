using System.Globalization;
using System.Text.Json;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    static IDisposable ParseTrueHdOptions(ref string[] args)
    {
        int? track = null, presentation = null;
        var remaining = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is "--truehd-track" or "--truehd-presentation")
            {
                string option = args[i];
                if (++i == args.Length || !int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out int value)
                    || value < 0 || (option == "--truehd-presentation" && value > 3))
                    throw new ArgumentException(option + (option == "--truehd-track" ? " requires a nonnegative track index." : " requires a presentation from 0 to 3."));
                if (option == "--truehd-track") track = value; else presentation = value;
            }
            else remaining.Add(args[i]);
        }
        args = remaining.ToArray();
        return TrueHdAudio.BeginScope(track, presentation);
    }

    static async Task<int> RunTrueHd(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help"))
        {
            WriteHelp("""
USAGE: audioauditorcli truehd tracks|verify <file> [options]

  tracks                    List TrueHD/MLP container tracks
  verify                    Verify the selected stream and print its results
  --truehd-track <n>         Select a container track by stream index
  --truehd-presentation <n>  Select presentation 0–3 (default: highest available)
  --help                    Show this help

Raw .thd, .truehd and .mlp streams use the managed decoder.
Container inputs require the optional extended-format tools.
""");
            return 0;
        }
        if (args.Length > 0) args[0] = args[0].ToLowerInvariant();
        if (args.Length != 2 || args[0] is not ("tracks" or "verify")) return Error("Usage: truehd tracks|verify <file> [--truehd-track index] [--truehd-presentation 0..3]");
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            if (args[0] == "tracks")
            {
                var tracks = await TrueHdAudio.GetTracksAsync(args[1], cancellation.Token);
                Console.WriteLine(JsonSerializer.Serialize(tracks, new JsonSerializerOptions { WriteIndented = true })); return 0;
            }
            using var scope = TrueHdAudio.BeginScope();
            var stream = await Task.Run(() => TrueHdAudio.TryOpen(args[1], out var opened, cancellation.Token) ? opened : null, cancellation.Token);
            using (stream)
            {
                if (stream == null) return Error("No TrueHD/MLP audio track was found. Container input requires extended formats.");
                Console.WriteLine(JsonSerializer.Serialize(stream.Report, new JsonSerializerOptions { WriteIndented = true }));
                return stream.Report.CanConvert && stream.Report.Conformance != "Failed" ? 0 : 2;
            }
        }
        catch (OperationCanceledException) { return 130; }
        finally { Console.CancelKeyPress -= cancel; }
    }

    static async Task<int> RunFfmpeg(string[] args)
    {
        if (args.Contains("--help"))
        {
            WriteHelp("""
USAGE: audioauditorcli ffmpeg [status|install|remove]

  status   Show optional extended-format tool availability (default)
  install  Download and verify the managed FFmpeg package
  remove   Remove the managed package; other installations are preserved
  --help   Show this help

Installation requires an internet connection and Offline Mode must be off.
""");
            return 0;
        }
        if (args.Length == 0) args = new[] { "status" };
        args[0] = args[0].ToLowerInvariant();
        if (args.Length != 1 || args[0] is not ("status" or "install" or "remove")) return Error("Usage: ffmpeg status|install|remove");
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            if (args[0] == "install")
            {
                if (AudioAuditorSettings.OfflineMode) return Error("Turn off offline mode before downloading extended formats.");
                await FfmpegToolService.InstallAsync(new Progress<FfmpegInstallProgress>(p => Console.Error.WriteLine(p.Message)), cancellation.Token);
            }
            if (args[0] == "remove") FfmpegToolService.RemoveManagedInstallation();
            var status = FfmpegToolService.GetStatus();
            Console.WriteLine(status.Message);
            if (status.Path != null) Console.WriteLine(status.Path);
            return status.Available || args[0] == "remove" ? 0 : 2;
        }
        catch (OperationCanceledException) { return 130; }
        finally { Console.CancelKeyPress -= cancel; }
    }
}
