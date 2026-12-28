using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using SkiaSharp;

namespace AudioQualityChecker.CLI;

partial class Program
{
    private const string SpectrogramHelp = """

USAGE: audioauditorcli spectrogram <path>... [options]
       audioauditorcli spectrogram --from-report <report> [options]

Generate spectrogram PNG images for one file, a set of files, or whole folders. Paths can be audio
files, folders, playlists, archives and .cue sheets. Each image has a title, axes, a dB legend,
lossy cutoff markers and, for scanned files, the measured cutoff.

CHOOSE FILES:
  --from-report <file>     Use the files listed in a saved scan report
  --allow-report-network   Let --from-report read network paths named in the report
  --scanned                Only files that already have saved scan results
  --unscanned              Only files without saved scan results
  --status <s>             Only this result: real, fake, unknown, corrupt, optimized
                           Files without a current result are scanned first
  --limit <n>              Stop after n files
  --random                 Pick at random instead of in path order
  --seed <n>               Repeat the same random pick
  --cue-tracks             Render each CUE track instead of the whole album image
                           Naming a .cue file does this for you
  --recursive, -r          Include subfolders (default)
  --no-recursive           Only the top folder
  --dry-run                List what would be saved without rendering
  --show                   Draw the spectrogram in this terminal (up to 4 files). Without
                           --output only those 4 are rendered and nothing is kept on disk

CHOOSE WHERE IMAGES GO:
  -o, --output <dir>       Output folder (default: current folder)
  --layout <mode>          flat: everything in the output folder (default)
                           mirror: copy the folder structure under each input folder
                           beside: next to each audio file (not with --output)
  --name <template>        File name, with optional subfolders. Default: {name}
                           Tokens: {name} {folder} {artist} {album} {title} {track} {status}
  --overwrite              Replace existing images instead of adding _1, _2 and so on

CHOOSE THE LOOK:
  --width <px>             Plot width, 200-8000 (default: 1200)
  --height <px>            Plot height, 100-4000 (default: 400)
  --raw                    Only the plot: no title, axes, legend or lines
  --linear                 Linear frequency scale (default: logarithmic)
  --channel <c>            mono (default), left, right, difference
  --difference             Same as --channel difference
  --end                    Only the last 10 seconds
  --end-seconds <n>        Only the last n seconds
  --start <sec>            Start this many seconds in (a CUE track counts from its own start)
  --duration <sec>         Show this many seconds (default: to the end)
  --hifi                   16384-point FFT: sharper frequency detail, slower
  --window <w>             kaiser (default), blackman-harris, hann
  --colormap <c>           classic (default), magma, inferno, viridis, grayscale
  --floor <dB>             Level shown as the darkest color, -200 to -10 (default: -130)
  --ceiling <dB>           Level shown as the brightest color, -190 to 0 (default: 0)
  --cutoff                 Scan files without saved results so the cutoff line always appears

PERFORMANCE AND RESULT:
  --threads <n>            Maximum threads, 1-32
  --cpu <mode>             CPU preset: auto, low (2), medium (4), high (8), max (16)
  --memory <mb>            Memory threshold in MB (512-8192), or preset: auto, low, medium, high, max
  --strict                 Exit with code 2 if any file or path failed

Exit codes: 0 finished, 1 nothing could be saved, 2 failures with --strict, 130 cancelled.

EXAMPLES:
  audioauditorcli spectrogram "song.flac"
  audioauditorcli spectrogram "C:\Music" -o "C:\Spectrograms" --hifi --colormap magma
  audioauditorcli spectrogram "C:\Music" --status fake --cutoff -o evidence
  audioauditorcli spectrogram "C:\Music" --random --limit 20 --seed 7 -o samples
  audioauditorcli spectrogram "C:\Music" --layout mirror -o "C:\Spectrograms"
  audioauditorcli spectrogram "C:\Music" --name "{status}/{artist}/{name}" -o sorted
  audioauditorcli spectrogram "album.cue" -o tracks
""";

    private static readonly Regex SpectrogramToken = new(@"\{([^{}]*)\}", RegexOptions.Compiled);
    private static readonly HashSet<string> SpectrogramTokens = new(StringComparer.OrdinalIgnoreCase)
        { "name", "folder", "artist", "album", "title", "track", "status" };
    private static readonly StringComparer SpectrogramPaths = SpectrogramPathComparer(OperatingSystem.IsWindows());
    private static readonly StringComparison SpectrogramPathComparison = SpectrogramPaths == StringComparer.Ordinal
        ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    internal static StringComparer SpectrogramPathComparer(bool isWindows) =>
        isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // A cue sheet doesn't say where its last track ends, and the render stops at the end of the file anyway.
    private const double UnknownAlbumSeconds = 30 * 24 * 3600;

    private sealed class SpectrogramTarget(AudioFileInfo file, bool scanned)
    {
        public AudioFileInfo File { get; } = file;
        public bool Scanned { get; } = scanned;
        public string Output { get; set; } = "";
    }

    static int RunSpectrogram(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help"))
        {
            WriteHelp(SpectrogramHelp);
            return 0;
        }
        if (ValidateOptionValues(args) is { } optionError) return Error(optionError);

        var flags = CommonFlags.Default();
        string outputDir = ".", layout = "flat", template = "{name}";
        string? report = null;
        bool outputGiven = false, allowNetwork = false, scannedOnly = false, unscannedOnly = false, random = false, cueTracks = false,
            dryRun = false, overwrite = false, raw = false, linear = false, hiFi = false, wantCutoff = false, show = false;
        int width = 1200, height = 400, floor = (int)SpectrogramMetadata.DefaultFloorDb, ceiling = (int)SpectrogramMetadata.DefaultCeilingDb;
        int? limit = null, seed = null;
        double endSeconds = 0, startSeconds = 0, durationSeconds = 0;
        var channel = SpectrogramChannel.Mono;
        var window = SpectrogramWindowFunction.Kaiser;
        var colormap = SpectrogramColormap.Default;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "-o" or "--output": outputDir = args[++i]; outputGiven = true; break;
                case "--width":
                    if (int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int w)) width = Math.Clamp(w, 200, 8000);
                    else return Error($"Invalid value for --width: {args[i]}");
                    break;
                case "--height":
                    if (int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)) height = Math.Clamp(h, 100, 4000);
                    else return Error($"Invalid value for --height: {args[i]}");
                    break;
                case "--linear": linear = true; break;
                case "--difference": channel = SpectrogramChannel.Difference; break;
                case "--all": break;
                case "--channel":
                    switch (args[++i].ToLowerInvariant())
                    {
                        case "mono": channel = SpectrogramChannel.Mono; break;
                        case "left": channel = SpectrogramChannel.Left; break;
                        case "right": channel = SpectrogramChannel.Right; break;
                        case "difference" or "l-r": channel = SpectrogramChannel.Difference; break;
                        default: return Error($"Unknown channel: {args[i]}");
                    }
                    break;
                case "--window":
                    switch (args[++i].ToLowerInvariant())
                    {
                        case "kaiser": window = SpectrogramWindowFunction.Kaiser; break;
                        case "blackman-harris" or "blackmanharris": window = SpectrogramWindowFunction.BlackmanHarris; break;
                        case "hann": window = SpectrogramWindowFunction.Hann; break;
                        default: return Error($"Unknown window: {args[i]}");
                    }
                    break;
                case "--colormap":
                    switch (args[++i].ToLowerInvariant())
                    {
                        case "classic" or "default": colormap = SpectrogramColormap.Default; break;
                        case "magma": colormap = SpectrogramColormap.Magma; break;
                        case "inferno": colormap = SpectrogramColormap.Inferno; break;
                        case "viridis": colormap = SpectrogramColormap.Viridis; break;
                        case "grayscale" or "greyscale": colormap = SpectrogramColormap.Grayscale; break;
                        default: return Error($"Unknown colormap: {args[i]}");
                    }
                    break;
                case "--floor":
                    if (!int.TryParse(args[++i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out floor) || floor is < -200 or > -10)
                        return Error("--floor must be between -200 and -10.");
                    break;
                case "--ceiling":
                    if (!int.TryParse(args[++i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ceiling) || ceiling is < -190 or > 0)
                        return Error("--ceiling must be between -190 and 0.");
                    break;
                case "--end": endSeconds = 10; break;
                case "--end-seconds":
                    if (!double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out endSeconds) || !double.IsFinite(endSeconds) || endSeconds <= 0)
                        return Error("--end-seconds must be a positive number.");
                    break;
                case "--start":
                    if (!double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out startSeconds) || !double.IsFinite(startSeconds) || startSeconds < 0)
                        return Error("--start must be zero or a positive number of seconds.");
                    break;
                case "--duration":
                    if (!double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out durationSeconds) || !double.IsFinite(durationSeconds) || durationSeconds <= 0)
                        return Error("--duration must be a positive number of seconds.");
                    break;
                case "--hifi": hiFi = true; break;
                case "--raw": raw = true; break;
                case "--cutoff": wantCutoff = true; break;
                case "--from-report": report = args[++i]; break;
                case "--allow-report-network": allowNetwork = true; break;
                case "--scanned": scannedOnly = true; break;
                case "--unscanned": unscannedOnly = true; break;
                case "--limit":
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLimit) || parsedLimit < 1)
                        return Error("--limit must be a positive whole number.");
                    limit = parsedLimit;
                    break;
                case "--random": random = true; break;
                case "--seed":
                    if (!int.TryParse(args[++i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int parsedSeed))
                        return Error("--seed must be a whole number.");
                    seed = parsedSeed;
                    break;
                case "--cue-tracks": cueTracks = true; break;
                case "--dry-run": dryRun = true; break;
                case "--show": show = true; break;
                case "--overwrite": overwrite = true; break;
                case "--layout":
                    layout = args[++i].ToLowerInvariant();
                    if (layout is not ("flat" or "mirror" or "beside")) return Error($"Unknown layout: {args[i]}");
                    break;
                case "--name": template = args[++i]; break;
                default:
                    if (TryParseCommonFlag(args, ref i, ref flags, out var commonError))
                    {
                        if (commonError != null) return Error(commonError);
                        break;
                    }
                    return Error($"Unknown or incomplete option: {args[i]}");
            }
        }

        if (ceiling <= floor) return Error("--ceiling must be above --floor.");
        if (endSeconds > 0 && (startSeconds > 0 || durationSeconds > 0))
            return Error("--end and --end-seconds show the tail, so they can't be combined with --start or --duration.");
        if (scannedOnly && unscannedOnly) return Error("Use --scanned or --unscanned, not both.");
        if (!_cliCacheEnabled && report == null && (scannedOnly || unscannedOnly))
            return Error("--scanned and --unscanned need the scan cache. Add --cache for this command, or use --from-report.");
        if (raw && wantCutoff) return Error("--cutoff draws on the labelled image, so it can't be combined with --raw.");
        if (layout == "beside" && outputGiven) return Error("--layout beside saves next to each audio file, so it can't be combined with --output.");
        if (report != null && flags.Paths.Count > 0) return Error("Use input paths or --from-report, not both.");
        if (report == null && flags.Paths.Count == 0) return Error("No input path specified.");
        if (ValidateSpectrogramTemplate(template) is { } templateError) return Error(templateError);
        // Viewing only: render into a scratch folder that is removed afterwards.
        string? viewFolder = null;
        if (show && !outputGiven && layout != "beside" && !dryRun)
        {
            viewFolder = Path.Combine(Path.GetTempPath(), "AudioAuditor-spectrograms", Guid.NewGuid().ToString("N")[..8]);
            outputDir = viewFolder;
        }

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            var targets = CollectSpectrogramTargets(flags, report, allowNetwork, cueTracks, scannedOnly, unscannedOnly, wantCutoff,
                useSavedResults: !raw || template.Contains("{status}", StringComparison.OrdinalIgnoreCase), cts.Token, out bool incomplete, out var collectError);
            if (collectError != null) return Error(collectError);
            if (targets.Count == 0)
            {
                Console.WriteLine("No files matched.");
                return incomplete ? flags.Strict ? 2 : 1 : 0;
            }

            targets.Sort((a, b) => string.Compare(a.File.FilePath, b.File.FilePath, SpectrogramPathComparison));
            if (random) new Random(seed ?? Random.Shared.Next()).Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(targets));
            if (limit is { } most && targets.Count > most) targets.RemoveRange(most, targets.Count - most);
            int matched = targets.Count;
            // Viewing only: render no more than can be shown.
            if (viewFolder != null && targets.Count > ShowLimit) targets.RemoveRange(ShowLimit, targets.Count - ShowLimit);

            string fullOutputDir = Path.GetFullPath(outputDir);
            var roots = flags.Paths.Where(Directory.Exists).Select(Path.GetFullPath).ToList();
            if (layout == "beside" && targets.FirstOrDefault(t => IsExtractedAudio(CueVirtualTracks.AudioPath(t.File))) is { } extracted)
                return Error($"--layout beside can't save next to archive contents ({extracted.File.FileName}). Use --output.");
            if (ResolveSpectrogramOutputs(targets, fullOutputDir, layout, template, overwrite, roots) is { } outputError) return Error(outputError);

            if (dryRun)
            {
                foreach (var target in targets) Console.WriteLine($"{target.File.FilePath} -> {target.Output}");
                Console.WriteLine($"Would save {targets.Count} image(s).");
                return flags.Strict && incomplete ? 2 : 0;
            }

            bool canShow = show && AnsiSupported();
            if (show && !canShow)
            {
                string why = Console.IsOutputRedirected ? "output is redirected"
                    : _noColor ? "colour is off (--no-color or the NO_COLOR variable)"
                    : "this terminal cannot draw colour images";
                if (viewFolder != null) return Error($"--show draws in the terminal, but {why}. Add --output to save the images instead.");
                Console.Error.WriteLine($"--show draws in the terminal, but {why}, so the images are only saved.");
            }

            if (!raw)
            {
                using var typeface = SpectrogramTypeface();
                using var probe = new SKPaint { Typeface = typeface, TextSize = 11 };
                if (probe.MeasureText("0") <= 0)
                    Console.Error.WriteLine("Warning: No fonts are installed, so images will have axes without text. Install a font package such as fonts-dejavu-core.");
            }

            var options = new SpectrogramOptions(window, colormap, floor, ceiling);
            Console.WriteLine($"Generating spectrograms for {targets.Count:N0} {Noun(targets.Count, "file")}...");
            if (layout != "beside" && viewFolder == null) Console.WriteLine($"Output: {fullOutputDir}");
            Console.WriteLine($"Size: {width} x {height}  Scale: {(linear ? "Linear" : "Logarithmic")}  Channel: {channel}{(hiFi ? "  HiFi" : "")}");
            Console.WriteLine();

            int filesAtOnce = Math.Clamp(targets.Count, 1, flags.Threads);
            int threadsPerFile = Math.Max(1, flags.Threads / filesAtOnce);
            var sources = targets.Select(t => CueVirtualTracks.AudioPath(t.File)).Distinct(SpectrogramPaths).ToArray();
            object consoleLock = new();
            int saved = 0, failed = 0, finished = 0;
            var shown = new SpectrogramData?[canShow ? Math.Min(ShowLimit, targets.Count) : 0];

            Parallel.ForEach(targets, new ParallelOptions { MaxDegreeOfParallelism = filesAtOnce, CancellationToken = cts.Token }, (target, _, index) =>
            {
                string? error = null;
                try
                {
                    if (OverMemoryLimit(flags.MemoryLimitMb))
                        GC.Collect(0, GCCollectionMode.Optimized, false);
                    var data = SpectrogramGenerator.GenerateData(CueVirtualTracks.AudioPath(target.File),
                        WithTimeWindow(options.ForFile(target.File), startSeconds, durationSeconds) with { Parallelism = threadsPerFile }, width, height, linear, channel, endSeconds, hiFi, cts.Token);
                    WriteCliArtifact(target.Output, sources, temporary =>
                    {
                        if (raw) SaveRgb24AsPng(data.Pixels, data.Width, data.Height, temporary);
                        else SaveLabelledSpectrogram(data, target.File, target.Scanned, temporary);
                    }, cts.Token, overwrite);
                    if (index < shown.Length) shown[index] = data;
                    Interlocked.Increment(ref saved);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { error = ex.Message; Interlocked.Increment(ref failed); }
                int done = Interlocked.Increment(ref finished);
                lock (consoleLock)
                {
                    if (error == null) Console.WriteLine($"  [{done}/{targets.Count}] {target.File.FileName}{(viewFolder == null ? " -> " + target.Output : "")}");
                    else Console.Error.WriteLine($"  [{done}/{targets.Count}] {target.File.FilePath}: {error}");
                }
            });

            Console.WriteLine();
            Console.WriteLine(viewFolder == null ? $"Done: {saved} saved, {failed} failed." : $"Done: {saved} rendered, {failed} failed.");
            if (canShow && saved > 0)
            {
                ShowSpectrogramsInTerminal(targets.Take(shown.Length).Zip(shown).Where(p => p.Second != null).Select(p => (p.First, p.Second!)).ToList(), raw);
                if (matched > shown.Length)
                    Console.WriteLine(Environment.NewLine + (viewFolder != null
                        ? $"Showed the first {shown.Length} of {matched} files. Add --output to save them all."
                        : $"Showed the first {shown.Length} of {matched} saved images."));
            }
            if (saved == 0) return 1;
            return flags.Strict && (failed > 0 || incomplete) ? 2 : 0;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Console.Error.WriteLine("Cancelled. Images already saved were kept.");
            return 130;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
            CleanupTempDirs();
            if (viewFolder != null) try { Directory.Delete(viewFolder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    const int ShowLimit = 4;

    /// <summary>
    /// Draws rendered spectrograms in the terminal. Image-capable terminals get the saved picture;
    /// others get half blocks with the title and axes as real text, so the labels stay sharp.
    /// </summary>
    static void ShowSpectrogramsInTerminal(IReadOnlyList<(SpectrogramTarget Target, SpectrogramData Data)> items, bool raw)
    {
        bool trueColor = UseTrueColor();
        var mode = TerminalImage.Detect(Environment.GetEnvironmentVariable, trueColor);
        if (mode.Protocol == TerminalImage.Protocol.None) return;
        int columns, rows;
        try { (columns, rows) = (Console.WindowWidth, Console.WindowHeight); } catch (IOException) { (columns, rows) = (100, 30); }
        if (columns <= 0) columns = 100;
        if (rows <= 0) rows = 30;
        foreach (var (target, data) in items)
        {
            Console.WriteLine();
            if (mode.IsBlocks)
            {
                Console.Write(SpectrogramAsBlocks(data, raw ? null : SpectrogramTitle(data, target.File, target.Scanned, " · "),
                    columns, Math.Max(8, rows - 6), trueColor));
                continue;
            }
            int maxWidth = (columns - 1) * (mode.CellWidth > 0 ? mode.CellWidth : 8);
            using var bitmap = raw ? SKBitmap.Decode(target.Output) : LabelledSpectrogramToFit(data, target.File, target.Scanned, maxWidth);
            if (bitmap == null) continue;
            if (raw) Console.WriteLine(TerminalFrame.HumanText(target.File.FileName));
            TerminalImage.Write(Console.Out, bitmap, mode, columns);
        }
        Console.Out.Flush();
    }

    static string SpectrogramTitle(SpectrogramData data, AudioFileInfo file, bool scanned, string separator)
    {
        var metadata = data.Metadata;
        double seconds = (double)metadata.FrameCount / metadata.SampleRate;
        return string.Join(separator, new[] { TerminalFrame.HumanText(file.FileName), $"{metadata.SampleRate:N0} Hz", SpectrogramAxes.FormatTime(seconds) }
            .Concat(scanned ? new[] { file.Status.ToString() } : Array.Empty<string>()));
    }

    /// <summary>
    /// The spectrogram as half blocks sized to the terminal, with frequency labels on the left
    /// and times underneath. A null <paramref name="title"/> draws the plot alone (--raw).
    /// </summary>
    internal static string SpectrogramAsBlocks(SpectrogramData data, string? title, int columns, int maxRows, bool trueColor)
    {
        var metadata = data.Metadata;
        bool axes = title != null;
        string dim = trueColor ? "\x1b[38;2;150;150;150m" : "\x1b[38;5;246m", reset = "\x1b[0m";

        var frequencyLabels = axes ? SpectrogramAxes.FrequencyTicks(metadata, 8).Select(hz => (Hz: hz, Text: SpectrogramAxes.FormatFrequency(hz))).ToList() : new();
        int gutter = axes ? frequencyLabels.Select(l => l.Text.Length).DefaultIfEmpty(0).Max() + 2 : 0;
        int plotColumns = Math.Clamp(columns - gutter - 1, 10, data.Width);
        // Half blocks are square on a 1:2 cell, so this keeps the image's own proportions.
        int plotRows = Math.Clamp((int)Math.Round(plotColumns * (double)data.Height / data.Width / 2), 4, Math.Max(4, maxRows));

        using var source = Rgb24Bitmap(data.Pixels, data.Width, data.Height);
        using var scaled = TerminalImage.Resize(source, plotColumns, plotRows * 2, halfBlocks: true);
        var lines = TerminalImage.HalfBlocks(scaled, trueColor).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        var sb = new StringBuilder();
        if (!axes)
        {
            foreach (string line in lines) sb.Append(line).Append('\n');
            return sb.ToString();
        }

        string heading = title!.Length > columns - 1 ? title[..Math.Max(0, columns - 2)] + "…" : title;
        sb.Append(' ', gutter).Append("\x1b[1m").Append(heading).Append(reset).Append('\n');

        // Each frequency label sits on the row whose centre is nearest; labels keep a free row between them.
        var labelAt = new Dictionary<int, string>();
        int lastRow = -2;
        foreach (var (hz, text) in frequencyLabels.OrderByDescending(l => l.Hz))
        {
            int row = Math.Clamp((int)Math.Round((1 - metadata.FractionOf(hz)) * plotRows - 0.5), 0, lines.Length - 1);
            if (row - lastRow < 2) continue;
            labelAt[row] = text;
            lastRow = row;
        }
        for (int row = 0; row < lines.Length; row++)
        {
            sb.Append(dim);
            if (labelAt.TryGetValue(row, out var label)) sb.Append(label.PadLeft(gutter - 2)).Append(" ┤");
            else sb.Append(' ', gutter - 1).Append('│');
            sb.Append(reset).Append(lines[row]).Append('\n');
        }

        double start = metadata.TimeAt(0), end = metadata.TimeAt(1);
        var axis = new StringBuilder(new string('─', plotColumns));
        var times = new StringBuilder(new string(' ', plotColumns + 1));
        if (end > start)
        {
            var ticks = SpectrogramAxes.TimeTicks(start, end, Math.Max(2, plotColumns / 12));
            double precision = ticks.Count > 1 ? ticks[1] - ticks[0] : end - start;
            int free = 0;
            foreach (double seconds in ticks)
            {
                int column = Math.Clamp((int)Math.Round((seconds - start) / (end - start) * (plotColumns - 1)), 0, plotColumns - 1);
                axis[column] = '┬';
                string text = SpectrogramAxes.FormatTime(seconds, precision);
                int at = Math.Clamp(column - text.Length / 2, 0, Math.Max(0, plotColumns - text.Length));
                if (at < free) continue;
                for (int i = 0; i < text.Length && at + i < times.Length; i++) times[at + i] = text[i];
                free = at + text.Length + 1;
            }
        }
        sb.Append(dim).Append(' ', gutter - 1).Append('└').Append(axis).Append('\n')
          .Append(' ', gutter).Append(times.ToString().TrimEnd()).Append(reset).Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// Narrows a render to --start/--duration. Offsets count from the range the options already
    /// hold, so a CUE track's window starts at the track, and the window never runs past its end.
    /// </summary>
    internal static SpectrogramOptions WithTimeWindow(SpectrogramOptions options, double start, double duration)
    {
        if (start <= 0 && duration <= 0) return options;
        double from = options.StartSeconds + start;
        double limit = options.EndSeconds; // 0 means the end of the file
        double to = duration > 0 ? from + duration : limit;
        if (limit > 0)
        {
            if (from >= limit) throw new InvalidDataException("--start is past the end of this track.");
            to = to <= 0 ? limit : Math.Min(to, limit);
        }
        return options with { StartSeconds = from, EndSeconds = to };
    }

    /// <summary>Finds the files to render, applies the saved-result filters and expands CUE tracks.</summary>
    private static List<SpectrogramTarget> CollectSpectrogramTargets(CommonFlags flags, string? report, bool allowNetwork, bool cueTracks,
        bool scannedOnly, bool unscannedOnly, bool wantCutoff, bool useSavedResults, CancellationToken ct, out bool incomplete, out string? error)
    {
        error = null;
        incomplete = false;
        AudioStatus? status = flags.StatusFilter == null ? null : ParseStatus(flags.StatusFilter);
        var targets = new List<SpectrogramTarget>();

        if (report != null)
        {
            var access = new ReportAudioAccess(allowNetwork);
            var imported = ReportImportService.Read(report, ct, access);
            foreach (string warning in imported.Warnings) Console.Error.WriteLine(warning);
            foreach (var row in imported.Rows)
            {
                if (status != null && row.Status != status) continue;
                if (unscannedOnly) continue;
                if (ReportImportService.CanReadAudio(row, access)) targets.Add(new SpectrogramTarget(row, true));
                else
                {
                    incomplete = true;
                    Console.Error.WriteLine($"Warning: Skipped {TerminalFrame.HumanText(row.FilePath)}: source audio is unavailable");
                }
            }
            return targets;
        }

        bool expandCue = cueTracks || flags.Paths.Any(p => Path.GetExtension(p).Equals(".cue", StringComparison.OrdinalIgnoreCase));
        var files = CollectFiles(flags.Paths, flags.Recursive, out incomplete, out _, allowArchives: true, allowCue: expandCue);
        if (files.Count == 0)
        {
            error = "No supported audio files found.";
            return targets;
        }

        bool needsSavedResults = useSavedResults || scannedOnly || unscannedOnly || status != null || wantCutoff;
        if (needsSavedResults) LoadCliCache();
        var settings = CreateAnalysisSettingsSnapshot();
        string cacheFingerprint = settings.CacheFingerprint;
        // A null row is a file rendered without saved results.
        var rows = new Dictionary<string, AudioFileInfo?>(SpectrogramPaths);
        var pending = new List<string>();
        foreach (string path in files)
        {
            var info = new FileInfo(path);
            AudioFileInfo? saved = null;
            bool found = _cliCacheEnabled && needsSavedResults && info.Exists && (status != null
                ? ScanCacheService.TryGet(path, info.Length, info.LastWriteTimeUtc, cacheFingerprint, out saved)
                : ScanCacheService.TryGet(path, info.Length, info.LastWriteTimeUtc, out saved));
            if ((scannedOnly && !found) || (unscannedOnly && found)) continue;
            if (found && saved != null) rows[path] = saved;
            else if (status != null || wantCutoff) pending.Add(path);
            else rows[path] = null;
        }

        if (pending.Count > 0)
        {
            Console.Error.WriteLine($"Scanning {pending.Count:N0} {Noun(pending.Count, "file")} without saved results...");
            object rowsLock = new();
            bool analysisIncomplete = false;
            Parallel.ForEach(pending, new ParallelOptions { MaxDegreeOfParallelism = flags.Threads, CancellationToken = ct }, path =>
            {
                var result = AnalyzeFileWithTimeout(path, settings, ct, out bool completed);
                if (_cliCacheEnabled && completed) { try { ScanCacheService.Set(result, cacheFingerprint); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
                lock (rowsLock)
                {
                    if (!completed || !string.IsNullOrEmpty(result.ErrorMessage)) analysisIncomplete = true;
                    rows[path] = result;
                }
            });
            incomplete |= analysisIncomplete;
            SaveCliCache();
        }

        foreach (var (path, row) in rows)
        {
            if (status != null && row?.Status != status) continue;
            bool scanned = row != null;
            var file = row ?? new AudioFileInfo { FilePath = path, FileName = Path.GetFileName(path), FolderPath = Path.GetDirectoryName(path) ?? "" };
            var sheets = expandCue ? _cliCueSheets.Where(s => s.ReferencesAudioFile(path)).ToList() : new();
            if (sheets.Count == 0) { targets.Add(new SpectrogramTarget(file, scanned)); continue; }
            if (file.DurationSeconds <= 0) file.DurationSeconds = UnknownAlbumSeconds;
            foreach (var sheet in sheets)
                foreach (var track in CueVirtualTracks.Build(sheet, file))
                    targets.Add(new SpectrogramTarget(track, scanned));
        }
        return targets;
    }

    private static bool IsExtractedAudio(string path)
    {
        lock (_tempDirs)
            return _tempDirs.Any(dir => path.StartsWith(dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, SpectrogramPathComparison));
    }

    internal static string? ValidateSpectrogramTemplate(string template)
    {
        if (string.IsNullOrWhiteSpace(template)) return "--name can't be empty.";
        if (Path.IsPathRooted(template)) return "--name must be relative to the output folder.";
        foreach (Match token in SpectrogramToken.Matches(template))
            if (!SpectrogramTokens.Contains(token.Groups[1].Value)) return $"Unknown --name token: {token.Value}";
        foreach (string segment in template.Split('/', '\\'))
            if (segment.Length == 0 || segment.Trim().Trim('.').Length == 0) return "--name can't contain empty or dot-only folders.";
        return null;
    }

    /// <summary>
    /// Turns a template into a relative path. Values come from file tags and cue sheets, so each is
    /// sanitized as one path segment and can't add folders or climb out of the output folder.
    /// </summary>
    internal static string ExpandSpectrogramTemplate(string template, Func<string, string> value)
    {
        var segments = template.Split('/', '\\').Select(segment =>
        {
            string expanded = SpectrogramToken.Replace(segment, token => RenameNaming.SanitizeForFilename(value(token.Groups[1].Value.ToLowerInvariant()).Replace('/', '_').Replace('\\', '_')));
            expanded = RenameNaming.SanitizeForFilename(expanded).TrimEnd('.', ' ');
            return expanded.Trim('.').Length == 0 ? "_" : expanded;
        });
        return Path.Combine(segments.ToArray());
    }

    private static string? ResolveSpectrogramOutputs(List<SpectrogramTarget> targets, string outputDir, string layout, string template, bool overwrite, List<string> roots)
    {
        var comparer = SpectrogramPaths;
        var claimed = new HashSet<string>(comparer);
        bool needsTags = Regex.IsMatch(template, @"\{(artist|album|title|track)\}", RegexOptions.IgnoreCase);
        foreach (var target in targets)
        {
            string audioPath = CueVirtualTracks.AudioPath(target.File);
            string audioFolder = Path.GetDirectoryName(audioPath) ?? "";
            string baseDir = outputDir;
            if (layout == "beside") baseDir = audioFolder;
            else if (layout == "mirror" && roots.Where(root => audioFolder.Equals(root, SpectrogramPathComparison)
                    || audioFolder.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, SpectrogramPathComparison))
                .OrderByDescending(root => root.Length).FirstOrDefault() is { } root)
                baseDir = Path.Combine(outputDir, Path.GetRelativePath(root, audioFolder));

            var tags = needsTags ? SpectrogramTags(target.File, audioPath) : default;
            string relative = ExpandSpectrogramTemplate(template, token => token switch
            {
                "name" => target.File.IsCueVirtualTrack ? target.File.FileName : Path.GetFileNameWithoutExtension(target.File.FileName),
                "folder" => Path.GetFileName(audioFolder.TrimEnd(Path.DirectorySeparatorChar)),
                "artist" => tags.Artist,
                "album" => tags.Album,
                "title" => tags.Title,
                "track" => tags.Track,
                "status" => target.Scanned ? target.File.Status.ToString() : "Unscanned",
                _ => ""
            });
            if (relative.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) relative = relative[..^4];

            string stem = Path.GetFullPath(Path.Combine(baseDir, relative));
            string fullBase = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!stem.StartsWith(fullBase, comparer == StringComparer.Ordinal ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                return $"--name would save outside the output folder for {target.File.FileName}.";
            string candidate = stem + ".png";
            for (int n = 1; claimed.Contains(candidate) || (!overwrite && File.Exists(candidate)); n++)
                candidate = $"{stem}_{n}.png";
            claimed.Add(candidate);
            target.Output = candidate;
        }
        return null;
    }

    private static (string Artist, string Album, string Title, string Track) SpectrogramTags(AudioFileInfo file, string audioPath)
    {
        string artist = "", album = "", title = "", track = "";
        try
        {
            using var tags = TagLib.File.Create(audioPath);
            var tag = TagFields.Of(tags);
            artist = TagFields.Artist(tag);
            album = tag.Album ?? "";
            title = tag.Title ?? "";
            track = tag.Track > 0 ? tag.Track.ToString("D2", CultureInfo.InvariantCulture) : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TagLib.UnsupportedFormatException or TagLib.CorruptFileException) { }
        if (file.IsCueVirtualTrack)
        {
            if (!string.IsNullOrEmpty(file.Artist)) artist = file.Artist;
            if (!string.IsNullOrEmpty(file.Title)) title = file.Title;
            track = file.CueTrackNumber.ToString("D2", CultureInfo.InvariantCulture);
        }
        static string Named(string value) => string.IsNullOrWhiteSpace(value) ? "Unknown" : value;
        return (Named(artist), Named(album), Named(title), Named(track));
    }

    /// <summary>Draws the same title, axes, legend and lines as the desktop app's exported images.</summary>
    private static void SaveLabelledSpectrogram(SpectrogramData data, AudioFileInfo file, bool scanned, string outputPath)
    {
        using var image = RenderLabelledSpectrogram(data, file, scanned);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write);
        encoded.SaveTo(stream);
    }

    /// <summary>Space the labelled image adds around the plot, left plus right.</summary>
    const int LabelledMarginWidth = 70 + 84;

    private static SKImage RenderLabelledSpectrogram(SpectrogramData data, AudioFileInfo file, bool scanned)
    {
        const int Left = 70, Right = 84, Top = 28, Bottom = 24;
        const float TickLength = (float)SpectrogramAxes.TickLength;
        var metadata = data.Metadata;
        int plotWidth = data.Width, plotHeight = data.Height;

        using var surface = SKSurface.Create(new SKImageInfo(Left + plotWidth + Right, Top + plotHeight + Bottom, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Black);
        using (var plot = Rgb24Bitmap(data.Pixels, plotWidth, plotHeight))
            canvas.DrawBitmap(plot, Left, Top);

        var labelColor = new SKColor(180, 180, 180);
        using var typeface = SpectrogramTypeface();
        using var linePaint = new SKPaint { Color = labelColor, StrokeWidth = 1, IsAntialias = false };
        SKPaint TextPaint(float size, SKColor color, bool bold = false) => new()
        {
            Typeface = typeface, TextSize = size, Color = color, IsAntialias = true, FakeBoldText = bold
        };
        static float Height(SKPaint paint) => paint.FontMetrics.Descent - paint.FontMetrics.Ascent;
        static void Text(SKCanvas target, string text, float x, float top, SKPaint paint) => target.DrawText(text, x, top - paint.FontMetrics.Ascent, paint);

        // Title
        using (var paint = TextPaint(11, SKColors.White, bold: true))
        {
            double seconds = (double)metadata.FrameCount / metadata.SampleRate;
            string title = $"{file.FileName}  —  {metadata.SampleRate:N0} Hz  —  {SpectrogramAxes.FormatTime(seconds)}" + (scanned ? $"  —  {file.Status}" : "");
            float room = Math.Max(1, plotWidth - 8);
            if (paint.MeasureText(title) > room)
            {
                long fits = paint.BreakText(title, room - paint.MeasureText("..."));
                title = title[..(int)Math.Min(fits, title.Length)] + "...";
            }
            Text(canvas, title, Left + 4, 6, paint);
        }

        using var axisPaint = TextPaint(11, labelColor);
        float axisHeight = Height(axisPaint);

        // Frequency axis
        int linearTicks = Math.Max(2, (int)(plotHeight / (SpectrogramAxes.MinimumLabelGap * 2)));
        float lastLabelY = float.PositiveInfinity;
        foreach (double hz in SpectrogramAxes.FrequencyTicks(metadata, linearTicks))
        {
            float y = Top + plotHeight - (float)metadata.FractionOf(hz) * plotHeight;
            canvas.DrawLine(Left - TickLength, y, Left, y, linePaint);
            if (lastLabelY - y < SpectrogramAxes.MinimumLabelGap) continue;
            string label = SpectrogramAxes.FormatFrequency(hz);
            Text(canvas, label, Left - TickLength - 3 - axisPaint.MeasureText(label), Math.Clamp(y - axisHeight / 2, Top, Math.Max(Top, Top + plotHeight - axisHeight)), axisPaint);
            lastLabelY = y;
        }

        // Time axis
        double start = metadata.TimeAt(0), end = metadata.TimeAt(1);
        if (end > start)
        {
            var ticks = SpectrogramAxes.TimeTicks(start, end, Math.Max(1, plotWidth / 80));
            double precision = ticks.Count > 1 ? ticks[1] - ticks[0] : end - start;
            foreach (double seconds in ticks)
            {
                float x = Left + (float)((seconds - start) / (end - start)) * plotWidth;
                canvas.DrawLine(x, Top + plotHeight, x, Top + plotHeight + TickLength, linePaint);
                string label = SpectrogramAxes.FormatTime(seconds, precision);
                float textWidth = axisPaint.MeasureText(label);
                Text(canvas, label, Math.Clamp(x - textWidth / 2, Left, Math.Max(Left, Left + plotWidth - textWidth)), Top + plotHeight + TickLength, axisPaint);
            }
        }

        // Level legend
        const float StripWidth = 8;
        float legendX = Left + plotWidth + 2;
        using (var rowPaint = new SKPaint { IsAntialias = false })
            for (int row = 0; row < plotHeight; row++)
            {
                var color = SpectrogramGenerator.GetColor(1 - row / Math.Max(1.0, plotHeight - 1), metadata.Colormap);
                rowPaint.Color = new SKColor(color.R, color.G, color.B);
                canvas.DrawRect(legendX, Top + row, StripWidth, 1, rowPaint);
            }
        using (var legendPaint = TextPaint(9, labelColor))
        {
            double range = metadata.CeilingDb - metadata.FloorDb;
            double step = SpectrogramAxes.RoundStep(range / Math.Max(1, Math.Min(6, plotHeight / 40)));
            var levels = new List<double> { metadata.CeilingDb };
            for (double level = (Math.Ceiling(metadata.CeilingDb / step) - 1) * step; level > metadata.FloorDb; level -= step) levels.Add(level);
            levels.Add(metadata.FloorDb);
            float legendText = Height(legendPaint), lastY = float.NegativeInfinity;
            foreach (double level in levels)
            {
                float y = Top + (float)((metadata.CeilingDb - level) / range) * Math.Max(0, plotHeight - 1);
                float top = Math.Clamp(y - legendText / 2, Top, Math.Max(Top, Top + plotHeight - legendText));
                if (level != metadata.FloorDb && top - lastY < legendText) continue;
                Text(canvas, level.ToString("0", CultureInfo.CurrentCulture), legendX + StripWidth + 2, top, legendPaint);
                lastY = top;
            }
            Text(canvas, metadata.IsSilent ? "No signal" : "dBFS", legendX, 6, legendPaint);
        }

        // Common lossy cutoffs, with labels moving left where the log scale crowds them.
        using (var markerLine = new SKPaint { Color = new SKColor(255, 255, 255, 120), StrokeWidth = 1 })
        using (var markerText = TextPaint(9, new SKColor(255, 255, 255, 180)))
        {
            float right = Left + plotWidth - 2, lastY = float.PositiveInfinity, markerHeight = Height(markerText);
            foreach (double hz in SpectrogramAxes.MarkerFrequencies)
            {
                if (hz >= metadata.MaximumFrequency) continue;
                float y = Top + plotHeight - (float)metadata.FractionOf(hz) * plotHeight;
                canvas.DrawLine(Left, y, Left + plotWidth, y, markerLine);
                string label = $"{hz / 1000:0}k";
                float textWidth = markerText.MeasureText(label);
                right = lastY - y < markerHeight ? right : Left + plotWidth - 2;
                Text(canvas, label, right - textWidth, y - markerHeight - 1, markerText);
                right -= textWidth + 4;
                lastY = y;
            }
        }

        // The scan's measured frequency, labelled on the left to stay clear of the markers.
        if (SpectrogramAxes.CutoffLabel(metadata, file.EffectiveFrequency, file.CutoffDropDb) is { } cutoff)
        {
            var cutoffColor = new SKColor(0, 229, 255);
            float y = Top + plotHeight - (float)metadata.FractionOf(file.EffectiveFrequency) * plotHeight;
            using var dash = SKPathEffect.CreateDash(new[] { 6f, 4f }, 0);
            using var cutoffLine = new SKPaint { Color = cutoffColor, StrokeWidth = 1.5f, PathEffect = dash, Style = SKPaintStyle.Stroke };
            canvas.DrawLine(Left, y, Left + plotWidth, y, cutoffLine);
            using var cutoffText = TextPaint(11, cutoffColor);
            float textHeight = Height(cutoffText), top = y - textHeight - 4 >= Top ? y - textHeight - 4 : y + 2;
            using var background = new SKPaint { Color = new SKColor(0, 0, 0, 200), IsAntialias = true };
            canvas.DrawRoundRect(new SKRect(Left + 4, top, Left + 12 + cutoffText.MeasureText(cutoff), top + textHeight + 2), 3, 3, background);
            Text(canvas, cutoff, Left + 8, top + 1, cutoffText);
        }

        return surface.Snapshot();
    }

    /// <summary>
    /// The labelled image redrawn so it is at most <paramref name="maxWidth"/> pixels wide. Only
    /// the plot shrinks; the text keeps its size, which shrinking the finished picture would not.
    /// </summary>
    static SKBitmap LabelledSpectrogramToFit(SpectrogramData data, AudioFileInfo file, bool scanned, int maxWidth)
    {
        int plotWidth = Math.Clamp(maxWidth - LabelledMarginWidth, Math.Min(data.Width, 160), data.Width);
        if (plotWidth < data.Width)
        {
            int plotHeight = Math.Max(60, (int)Math.Round(data.Height * (double)plotWidth / data.Width));
            using var source = Rgb24Bitmap(data.Pixels, data.Width, data.Height);
            using var plot = TerminalImage.Resize(source, plotWidth, plotHeight);
            var pixels = new byte[plotWidth * plotHeight * 3];
            var colours = plot.Pixels;
            for (int i = 0; i < colours.Length; i++)
                (pixels[i * 3], pixels[i * 3 + 1], pixels[i * 3 + 2]) = (colours[i].Red, colours[i].Green, colours[i].Blue);
            data = data with { Pixels = pixels, Width = plotWidth, Height = plotHeight };
        }
        using var image = RenderLabelledSpectrogram(data, file, scanned);
        return SKBitmap.FromImage(image);
    }

    private static SKTypeface SpectrogramTypeface() => SKTypeface.FromFamilyName("Segoe UI") ?? SKTypeface.Default;
}
