using System.Globalization;
using System.Text.Json;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    private sealed record AudioToolOutcome(string SourcePath, string? OutputPath, string Outcome, string? Message,
        double? Gain = null, double? Peak = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] double? AlbumGain = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] double? AlbumPeak = null);

    static async Task<int> RunAudioTool(string[] args, bool convert)
    {
        string command = convert ? "convert" : "replaygain";
        if (args.Length == 0 || args.Contains("--help"))
        {
            WriteHelp(convert ? @"
USAGE: audioauditorcli convert <files/folders> --format <format> [options]
Formats: mp3, flac, wav, aac (m4a), ogg, opus, wma, aiff.
  --output, -o <dir>  Output folder (default: beside each source)
  --quality <n>       MP3 VBR 0-9 (default 2), or Vorbis 0-10 (default 6)
  --bitrate <kbps>    AAC, Opus or WMA bitrate (default 256)
  --no-metadata      Omit source tags and artwork
  --overwrite        Explicitly allow replacing existing output files
  --delete-original  Delete each original after its converted output is saved
                     (kept if the new file would be missing tags or artwork)
  --decode-hdcd      Decode HDCD in 16-bit sources (lossless targets become 24-bit)
Originals are kept by default. FFmpeg handles most formats. Raw TrueHD and MLP can convert directly to WAV.
Other input files are never destinations.
" : @"
USAGE: audioauditorcli replaygain <files/folders> [options]
Measures track loudness using gated BS.1770 and a -18 LUFS target.
Writes REPLAYGAIN_TRACK_GAIN and REPLAYGAIN_TRACK_PEAK; audio samples are unchanged.
Opus files get R128_TRACK_GAIN instead, as their format asks for.
Supports mono, stereo and standard WAVE-order 5.1 audio.
  --album-gain       Also measure and write one gain per album. Files belong together when
                     they share album, album artist and folder (CD 1 and CD 2 count as one),
                     so name every track of the album
  --no-backup        Disable the pre-write backup (backups are enabled by default)
Silent or sub-400-ms recordings without measurable gated loudness are reported as failures.
");
            Console.WriteLine(@"Common options:
  --dry-run          Preview only; write nothing
  --yes, -y          Apply without the confirmation prompt
  --json             Return structured per-file outcomes (preview/prompts on stderr)
  --threads <1-32>   Maximum concurrent files (default 2)
  --no-recursive     Do not recurse into subfolders
Archive contents and virtual CUE tracks are not writable targets.
Redirected input requires --yes to apply changes.");
            return 0;
        }
        if (ValidateOptionValues(args) is { } invalid) return Error(invalid);
        var paths = new List<string>();
        var options = new AudioConversionOptions();
        bool albums = false, dry = false, yes = false, json = false, recursive = true, backup = true, formatSet = false;
        int threads = 2; int? quality = null, bitrate = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--format" when convert:
                    string format = args[++i].ToLowerInvariant();
                    if (format == "m4a") format = "aac";
                    if (!Enum.TryParse(format, true, out AudioConversionFormat parsed) || !Enum.IsDefined(parsed)) return Error("Unsupported conversion format.");
                    options.TargetFormat = parsed; formatSet = true; break;
                case "--output" or "-o" when convert: options.OutputFolder = Path.GetFullPath(args[++i]); break;
                case "--quality" when convert:
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int q)) return Error("Invalid codec quality.");
                    quality = q; break;
                case "--bitrate" when convert:
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int b)) return Error("Invalid target bitrate.");
                    bitrate = b; break;
                case "--overwrite" when convert: options.Overwrite = true; break;
                case "--delete-original" when convert: options.DeleteOriginal = true; break;
                case "--no-metadata" when convert: options.KeepMetadata = false; break;
                case "--decode-hdcd" when convert: options.DecodeHdcd = true; break;
                case "--album-gain" when !convert: albums = true; break;
                case "--no-backup" when !convert: backup = false; break;
                case "--backup" when !convert: backup = true; break;
                case "--dry-run": dry = true; break;
                case "--yes" or "-y": yes = true; break;
                case "--json": json = true; break;
                case "--no-recursive": recursive = false; break;
                case "--recursive" or "-r": recursive = true; break;
                case "--threads":
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out threads) || threads is < 1 or > 32)
                        return Error("--threads must be between 1 and 32.");
                    break;
                default:
                    if (IsFlagToken(args[i])) return Error("Unknown or incomplete option: " + args[i]);
                    paths.Add(args[i]); break;
            }
        }
        if (convert && !formatSet) return Error("Conversion requires --format.");
        if (quality is int value)
        {
            if (options.TargetFormat == AudioConversionFormat.Mp3 && value is >= 0 and <= 9) options.Mp3Quality = value;
            else if (options.TargetFormat == AudioConversionFormat.Ogg && value is >= 0 and <= 10) options.OggQuality = value;
            else return Error("--quality is supported for MP3 (0-9) and Ogg Vorbis (0-10) only.");
        }
        if (bitrate is int kbps)
        {
            bool valid = options.TargetFormat switch { AudioConversionFormat.Aac => kbps is >= 32 and <= 512,
                AudioConversionFormat.Opus => kbps is >= 32 and <= 510, AudioConversionFormat.Wma => kbps is >= 32 and <= 384, _ => false };
            if (!valid) return Error("Unsupported bitrate for the selected codec (AAC 32-512, Opus 32-510, WMA 32-384 kbps).");
            options.BitrateKbps = kbps;
        }
        if (paths.Count == 0) return Error("No input path specified.");
        var files = CollectFiles(paths, recursive, out bool discoveryIncomplete, out _, allowArchives: false);
        if (files.Count == 0) return Error("No writable audio files found.");
        var outcomes = new List<AudioToolOutcome>();
        var measurements = new List<(string Path, TrackReplayGainMeasurement Measurement)>();
        IReadOnlyDictionary<string, (AlbumReplayGainMeasurement? Album, string? Reason)>? albumGains = null;
        AlbumReplayGainMeasurement? AlbumOf(string path) => albumGains != null && albumGains.TryGetValue(path, out var found) ? found.Album : null;
        string? NoteOf(string path) => albumGains != null && albumGains.TryGetValue(path, out var found) && found.Reason != null ? "no album gain: " + found.Reason : null;
        var models = new List<AudioFileInfo>();
        using var output = CheckedStdout.Open();
        var console = json ? Console.Error : output;
        var sync = new object();
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += cancel;
        void Record(AudioToolOutcome row, bool echo = true)
        {
            lock (sync)
            {
                outcomes.Add(row);
                if (!json && echo)
                    try { console.WriteLine($"{row.Outcome}: {row.SourcePath}" + (row.OutputPath == null ? "" : " -> " + row.OutputPath)
                        + (row.Message == null ? "" : " | " + row.Message)); }
                    catch { cts.Cancel(); throw; }
            }
        }
        void Finish() { if (json) output.WriteLine(JsonSerializer.Serialize(outcomes, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })); }
        try
        {
            await Task.Run(() =>
            {
                if (!convert)
                {
                    // Measuring decodes each whole file, so it honours --threads like the writes do.
                    var measured = new TrackReplayGainMeasurement?[files.Count];
                    var problems = new Exception?[files.Count];
                    try
                    {
                        Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = cts.Token }, i =>
                        {
                            try { measured[i] = AudioAnalyzer.MeasureTrackReplayGain(files[i], cts.Token); }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception e) { problems[i] = e; Record(new(files[i], null, "failed", e.Message)); }
                        });
                    }
                    // A broken output pipe surfaces from Record; report it as the sequential loop did.
                    catch (AggregateException error) when (error.InnerExceptions.Count > 0)
                    {
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.InnerExceptions[0]);
                    }
                    for (int i = 0; i < files.Count; i++)
                        if (measured[i] is { } measurement) measurements.Add((files[i], measurement));
                    if (albums) albumGains = TrackReplayGainService.MeasureAlbums(Enumerable.Range(0, files.Count)
                        .ToDictionary(i => files[i], i => (measured[i], problems[i])));
                    return;
                }
                foreach (string path in files)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    try
                    {
                        if (convert)
                        {
                            if (TrueHdAudio.IsRaw(path) || TrueHdAudio.IsContainer(path))
                            {
                                models.Add(new AudioFileInfo { FilePath = path, FileName = Path.GetFileName(path), BitsPerSample = 24 });
                                continue;
                            }
                            using var tags = TagLib.File.Create(path);
                            models.Add(new AudioFileInfo { FilePath = path, FileName = Path.GetFileName(path), BitsPerSample = tags.Properties.BitsPerSample });
                        }
                        else measurements.Add((path, AudioAnalyzer.MeasureTrackReplayGain(path, cts.Token)));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception e) { Record(new(path, null, "failed", e.Message)); }
                }
            });
            var preview = convert ? AudioConversionService.BuildPreview(models, options, files) : Array.Empty<AudioConversionFileResult>();
            if (options.DeleteOriginal && preview.Any(row => row.Outcome == "ready"))
                console.WriteLine("Originals will be deleted after successful conversion.");
            foreach (var row in preview)
            {
                console.WriteLine($"{row.Outcome}: {row.SourcePath} -> {row.OutputPath}" + (row.Error == null ? "" : " | " + row.Error));
                if (row.Outcome != "ready") Record(new(row.SourcePath, row.OutputPath, row.Outcome, row.Error), echo: false);
                else if (dry) Record(new(row.SourcePath, row.OutputPath, "planned", null), echo: false);
            }
            foreach (var (path, measurement) in measurements)
            {
                console.WriteLine(FormattableString.Invariant($"planned: {path} | gain {measurement.Gain:+0.00;-0.00;0.00} dB; peak {measurement.Peak:0.000000}")
                    + (AlbumOf(path) is { } album ? FormattableString.Invariant($" | album gain {album.Gain:+0.00;-0.00;0.00} dB; peak {album.Peak:0.000000}") : NoteOf(path) is { } note ? " | " + note : ""));
                if (dry) Record(new(path, null, "planned", NoteOf(path), measurement.Gain, measurement.Peak, AlbumOf(path)?.Gain, AlbumOf(path)?.Peak), echo: false);
            }
            bool hasWork = convert ? preview.Any(p => p.Outcome == "ready") : measurements.Count > 0;
            if (dry || !hasWork) { Finish(); return discoveryIncomplete || outcomes.Any(r => r.Outcome is "failed" or "conflict") ? 2 : 0; }
            if (convert && !AudioConversionService.IsAvailable && options.TargetFormat != AudioConversionFormat.Wav) return Error("Enable extended formats with: ffmpeg install");
            if (!yes)
            {
                if (Console.IsInputRedirected) return Error("Use --dry-run to preview or --yes to apply changes with redirected input.");
                Console.Error.Write("Apply these changes? [y/N] ");
                if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase)) { Finish(); return 130; }
            }
            if (convert)
            {
                options.MaxConcurrency = threads;
                var ready = preview.Where(p => p.Outcome == "ready").Select(p => p.SourcePath).ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                var service = new AudioConversionService();
                service.FileCompleted += row => Record(new(row.SourcePath, row.OutputPath, row.Outcome, row.Error));
                var result = await service.ConvertAsync(models.Where(m => ready.Contains(m.FilePath)).ToList(), options, ct: cts.Token);
                foreach (string path in ready.Except(result.FileResults.Select(r => r.SourcePath), OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
                    Record(new(path, null, "failed", result.Errors.FirstOrDefault() ?? "Conversion did not complete."));
            }
            else
            {
                await Parallel.ForEachAsync(measurements, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = cts.Token }, (item, token) =>
                {
                    try
                    {
                        var album = AlbumOf(item.Path);
                        TrackReplayGainService.Write(item.Path, item.Measurement, backup, token, album);
                        Record(new(item.Path, item.Path, "written", NoteOf(item.Path), item.Measurement.Gain, item.Measurement.Peak, album?.Gain, album?.Peak));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception e) { Record(new(item.Path, item.Path, "failed", e.Message)); }
                    return ValueTask.CompletedTask;
                });
            }
            Finish();
            return discoveryIncomplete || outcomes.Any(r => r.Outcome is "failed" or "conflict" or AudioConversionService.OriginalKeptOutcome) ? 2 : 0;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { Finish(); Console.Error.WriteLine("Cancelled. Completed changes were kept."); return 130; }
        finally { Console.CancelKeyPress -= cancel; }
    }
}
