using System.Text;
using System.Text.Json;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    private sealed record FileCommandOutcome(string SourcePath, string OutputPath, string Outcome, string? Error = null);

    static int RunFiles(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help"))
        {
            WriteHelp("""
USAGE: audioauditorcli files copy|move|playlist <paths> -o <destination> [--dry-run] [--yes] [--json] [--no-recursive]
Copy/move destinations are folders. Existing files are never replaced.
Playlist destinations must end in .m3u or .m3u8; --overwrite permits replacing an existing playlist.
Preview first, then confirm once or use --yes. Archive entries and virtual CUE tracks cannot be moved or copied.
A complete CUE group keeps its sheet and relative subfolders. Partial moves are blocked.
""");
            return 0;
        }
        if (ValidateOptionValues(args) is { } invalid) return Error(invalid);
        string action = args[0].ToLowerInvariant();
        if (action is not ("copy" or "move" or "playlist")) return Error("Choose files copy, move or playlist.");
        var paths = new List<string>(); string? output = null;
        bool dryRun = false, yes = false, json = false, recursive = true, overwrite = false;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "-o" or "--output": output = Path.GetFullPath(args[++i]); break;
                case "--dry-run": dryRun = true; break;
                case "--yes" or "-y": yes = true; break;
                case "--json": json = true; break;
                case "--no-recursive": recursive = false; break;
                case "--recursive" or "-r": recursive = true; break;
                case "--overwrite" when action == "playlist": overwrite = true; break;
                default:
                    if (IsFlagToken(args[i])) return Error("Unknown files option: " + args[i]);
                    paths.Add(args[i]); break;
            }
        }
        if (output == null) return Error("Specify --output.");
        if (action == "playlist" && Path.GetExtension(output).ToLowerInvariant() is not (".m3u" or ".m3u8")) return Error("Use an .m3u or .m3u8 playlist destination.");
        if (paths.Count == 0 && Console.IsInputRedirected && !ReadStdinPaths(paths)) return Error("Too many input paths.");
        if (paths.Count == 0) return Error("Specify input files or folders.");
        var files = CollectFiles(paths, recursive, out bool incomplete, out var sources, allowArchives: false);
        if (files.Count == 0) return NoWritableAudio(paths, incomplete);
        if (files.Any(p => IsExtractedScanPath(p) || !File.Exists(p) || p.Contains('\n') || p.Contains('\r')))
            return Error("Use original audio files with valid playlist paths.");
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var groups = new Dictionary<string, CueTransfer>(comparer);
        var blocked = new HashSet<string>(comparer);
        var completeSheets = new Dictionary<string, CueSheet>(comparer);
        if (action != "playlist")
        {
            var selected = new HashSet<string>(files, comparer);
            var references = new CueReferenceIndex();
            var seen = new HashSet<string>(comparer);
            foreach (var audio in files)
            foreach (var (path, sheet) in references.References(audio))
            {
                if (sheet == null)
                {
                    if (action == "move") blocked.Add(audio);
                    continue;
                }
                if (!seen.Add(path)) continue;
                var members = sheet.AudioFilePaths.ToArray();
                if (!members.All(selected.Contains))
                {
                    if (action == "move") blocked.UnionWith(members.Where(selected.Contains));
                    continue;
                }

                var group = new CueTransfer(Path.GetDirectoryName(path)!, comparer);
                foreach (string source in members.Append(path))
                {
                    if (groups.TryGetValue(source, out var previous) && previous != group)
                    {
                        group.Merge(previous);
                        foreach (string prior in previous.Stamps.Keys) groups[prior] = group;
                    }
                    groups[source] = group;
                    group.Stamps[source] = AudioFileStamp.Capture(source);
                }
                group.Sheets.Add(path);
                completeSheets.Add(path, sheet);
            }
            files.AddRange(groups.Values.Distinct().SelectMany(group => group.Sheets));
        }
        var preview = files.Select(path => new FileCommandOutcome(path,
            action == "playlist" ? output : Path.Combine(output, groups.TryGetValue(path, out var group)
                ? Path.GetRelativePath(group.Root, path) : Path.GetFileName(path)), "ready")).ToList();
        if (action == "playlist")
        {
            ExportService.ValidateDestination(output, sources.Concat(files));
            if (File.Exists(output) && !overwrite) return Error("The playlist already exists. Use --overwrite to replace it.");
        }
        else
        {
            var duplicates = preview.GroupBy(p => p.OutputPath, comparer).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(comparer);
            var conflicts = preview.Where(row => File.Exists(row.OutputPath) || Directory.Exists(row.OutputPath)
                    || duplicates.Contains(row.OutputPath) || UnsafeParent(output, row.OutputPath))
                .Select(row => row.SourcePath).ToHashSet(comparer);
            var planned = preview.Select(row => row.OutputPath).ToHashSet(comparer);
            foreach (var group in groups.Values.Distinct())
            {
                if (group.Stamps.Any(pair => pair.Value == null || blocked.Contains(pair.Key) || conflicts.Contains(pair.Key))
                    || group.Sheets.Any(path => !CueSheetParser.CanTransferTo(completeSheets[path],
                        Path.Combine(output, Path.GetRelativePath(group.Root, path)), planned)))
                    blocked.UnionWith(group.Stamps.Keys);
            }
            preview = preview.Select(row => blocked.Contains(row.SourcePath)
                ? row with { Outcome = "conflict", Error = "Cannot safely transfer the complete CUE sheet and its recordings. Check references, selection and destinations." }
                : conflicts.Contains(row.SourcePath)
                ? row with { Outcome = "conflict", Error = "A destination is unavailable, or several inputs have the same name." } : row).ToList();
        }
        using var stdout = json ? CheckedStdout.Open() : null;
        var outcomes = new List<FileCommandOutcome>();
        void Print(IEnumerable<FileCommandOutcome> rows)
        {
            if (json) stdout!.WriteLine(JsonSerializer.Serialize(rows, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            else foreach (var row in rows) Console.WriteLine($"{row.Outcome}: "
                + (row.SourcePath.Length == 0 ? row.OutputPath : $"{row.SourcePath} -> {row.OutputPath}")
                + (row.Error == null ? "" : " | " + row.Error));
        }
        if (dryRun) { Print(preview); return incomplete || preview.Any(p => p.Outcome == "conflict") ? 2 : 0; }
        if (!yes)
        {
            if (Console.IsInputRedirected) return Error("Use --dry-run to preview or --yes to apply with redirected input.");
            if (!json) Print(preview);
            Console.Error.Write("Apply these file operations? [y/N] ");
            if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase)) return 130;
        }
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            if (action == "playlist")
            {
                WriteCliArtifact(output, sources.Concat(files), temporary =>
                    File.WriteAllLines(temporary, new[] { "#EXTM3U" }.Concat(files), new UTF8Encoding(false)), cts.Token, overwrite);
                outcomes.Add(new("", output, "written"));
            }
            else foreach (var row in preview)
            {
                cts.Token.ThrowIfCancellationRequested();
                if (row.Outcome != "ready") { outcomes.Add(row); continue; }
                if (groups.TryGetValue(row.SourcePath, out var group))
                {
                    if (!group.Started)
                    {
                        group.Started = true;
                        var batch = preview.Where(item => group.Stamps.ContainsKey(item.SourcePath)).ToList();
                        TransferCueGroup(group, batch, output, action == "move", outcomes, cts.Token);
                    }
                    continue;
                }
                try
                {
                    Directory.CreateDirectory(output);
                    if (action == "move")
                    {
                        var renamed = FileRenamer.MoveToFolder(row.SourcePath, row.OutputPath);
                        outcomes.Add(row with { Outcome = renamed == RenameOutcome.Renamed ? "moved" : "failed", Error = renamed == RenameOutcome.Renamed ? null : renamed.ToString() });
                    }
                    else
                    {
                        using var mutation = AudioFileMutationGuard.AcquireWrite(row.OutputPath);
                        var sourceStamp = AudioFileStamp.Capture(row.SourcePath)
                            ?? throw new IOException("The source file could not be identified before the copy.");
                        WriteCliArtifact(row.OutputPath, sources.Concat(files),
                            temporary => CopyVerifiedSource(row.SourcePath, temporary, sourceStamp, cts.Token),
                            cts.Token, overwrite: false);
                        outcomes.Add(row with { Outcome = "copied" });
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { outcomes.Add(row with { Outcome = "failed", Error = ex.Message }); }
            }
            Print(outcomes);
            return incomplete || outcomes.Any(p => p.Outcome is "failed" or "conflict") ? 2 : 0;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { Print(outcomes); Console.Error.WriteLine("Cancelled. Completed file operations were kept."); return 130; }
        finally
        {
            Console.CancelKeyPress -= cancel;
            FavoritesService.MigratePaths(outcomes.Where(row => row.Outcome == "moved")
                .Select(row => (row.SourcePath, row.OutputPath)).ToArray());
        }
    }

    private sealed class CueTransfer(string root, StringComparer comparer)
    {
        public string Root { get; private set; } = root;
        public Dictionary<string, AudioFileStamp?> Stamps { get; } = new(comparer);
        public HashSet<string> Sheets { get; } = new(comparer);
        public bool Started { get; set; }

        public void Merge(CueTransfer other)
        {
            // Shared recordings imply nested or identical sheet directories.
            if (other.Root.Length < Root.Length) Root = other.Root;
            foreach (var pair in other.Stamps) Stamps[pair.Key] = pair.Value;
            Sheets.UnionWith(other.Sheets);
        }
    }

    private static bool UnsafeParent(string output, string target)
    {
        for (string? folder = Path.GetDirectoryName(target); folder != null; folder = Path.GetDirectoryName(folder))
        {
            if (File.Exists(folder)) return true;
            if (folder == Path.TrimEndingDirectorySeparator(output)) return false;
            if (new DirectoryInfo(folder).LinkTarget != null) return true;
        }
        return true;
    }

    private static void TransferCueGroup(CueTransfer group, List<FileCommandOutcome> rows, string output,
        bool move, List<FileCommandOutcome> outcomes, CancellationToken token)
    {
        var destinations = rows.ToDictionary(r => r.SourcePath, r => r.OutputPath, group.Stamps.Comparer);
        var published = new List<AudioFileStamp>();
        bool verified = false;
        void ValidateSources()
        {
            var index = new CueReferenceIndex();
            foreach (var (path, stamp) in group.Stamps)
            {
                if (stamp?.IsCurrent() != true || (move && !group.Sheets.Contains(path) &&
                    index.References(path).Any(item => item.Sheet == null || !group.Sheets.Contains(item.Path))))
                    throw new IOException("The CUE group changed. Preview the transfer again.");
            }
        }
        try
        {
            using var lease = AudioFileMutationGuard.AcquireWrite(destinations.Values.Concat(move ? destinations.Keys : Enumerable.Empty<string>()).ToArray());
            ValidateSources();
            foreach (var row in rows.OrderBy(r => group.Sheets.Contains(r.SourcePath)))
            {
                token.ThrowIfCancellationRequested();
                if (UnsafeParent(output, row.OutputPath)) throw new IOException("The destination folder changed.");
                var stamp = group.Stamps[row.SourcePath]!.Value;
                WriteCliArtifact(row.OutputPath, group.Stamps.Keys, tmp => CopyVerifiedSource(row.SourcePath, tmp, stamp, token), token);
                var copied = AudioFileStamp.Capture(row.OutputPath);
                if (copied == null || copied.Value.Length != stamp.Length) throw new IOException("The destination could not be verified.");
                published.Add(copied.Value);
            }
            foreach (var sheet in group.Sheets)
            {
                var source = CueSheetParser.Parse(sheet);
                var copy = CueSheetParser.Parse(destinations[sheet]);
                if (source == null || copy == null || source.AudioFilePaths.Any(p => !destinations.ContainsKey(p))
                    || !source.Tracks.Select(t => destinations[t.AudioFilePath])
                    .SequenceEqual(copy.Tracks.Select(t => t.AudioFilePath), group.Stamps.Comparer))
                    throw new IOException("The copied CUE sheet does not resolve to the copied recordings.");
            }
            ValidateSources();
            token.ThrowIfCancellationRequested();
            if (published.Any(s => !s.IsCurrent())) throw new IOException("The destination changed.");
            verified = true;
            // After this point keep the complete verified copy even if source cleanup fails.
            // Remove sheets first so no remaining sheet is stranded without its audio.
            foreach (var row in rows.OrderByDescending(r => group.Sheets.Contains(r.SourcePath)))
            {
                if (move)
                {
                    if (group.Stamps[row.SourcePath]?.IsCurrent() != true) throw new IOException("The source changed during the move.");
                    File.Delete(row.SourcePath);
                }
                outcomes.Add(row with { Outcome = move ? "moved" : "copied" });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var row in rows.Where(r => !outcomes.Any(done => done.SourcePath == r.SourcePath)))
                outcomes.Add(row with { Outcome = "failed", Error = verified ? "The destination was preserved. " + ex.Message : ex.Message });
        }
        finally
        {
            if (!verified)
                foreach (var item in published.AsEnumerable().Reverse())
                    try { if (item.IsCurrent()) File.Delete(item.Path); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(ex.Message); }
        }
    }

    static void WriteCliArtifact(string destination, IEnumerable<string> protectedPaths, Action<string> write,
        CancellationToken cancellationToken, bool overwrite = true)
    {
        destination = Path.GetFullPath(destination);
        ExportService.ValidateDestination(destination, protectedPaths);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string temporary = destination + ".aa-tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            write(temporary);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    /// <summary>
    /// Copies <paramref name="source"/> into a staging file, then confirms the source still matches
    /// <paramref name="stamp"/>. A writer that already had the source open could otherwise leave a
    /// copy that mixes two versions; throwing here stops the staging file from being published.
    /// </summary>
    static void CopyVerifiedSource(string source, string temporary, AudioFileStamp stamp, CancellationToken cancellationToken)
    {
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            input.CopyToAsync(output, cancellationToken).GetAwaiter().GetResult();
        if (!stamp.IsCurrent())
            throw new IOException("The source changed during the copy. The original file was preserved.");
    }

    static int RunCompare(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help"))
        {
            WriteHelp("""
USAGE: audioauditorcli compare <first-file> <second-file> [--exact] [--json]
  --spectrogram -o <png> [--width 1200] [--height 400] [--linear] [--difference]
Both files are mixed to mono, brought to the lower of their sample rates and lined up, up to 10 seconds apart.
  --exact  Compare sample by sample from the start, without resampling or lining up.
Spectrogram images place the first file above the second, with the same frequency scale and a separate duration for each file.
""");
            return 0;
        }
        if (ValidateOptionValues(args) is { } invalid) return Error(invalid);
        var paths = new List<string>(); bool json = false, spectrogram = false, linear = false, difference = false, exact = false;
        string? output = null; int width = 1200, height = 400;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--json": json = true; break;
                case "--spectrogram": spectrogram = true; break;
                case "--exact": exact = true; break;
                case "--linear": linear = true; break;
                case "--difference": difference = true; break;
                case "-o" or "--output": output = args[++i]; break;
                case "--width": if (!int.TryParse(args[++i], out width) || width is < 64 or > 4096) return Error("Width must be between 64 and 4096."); break;
                case "--height": if (!int.TryParse(args[++i], out height) || height is < 64 or > 2048) return Error("Height must be between 64 and 2048."); break;
                default: if (IsFlagToken(args[i])) return Error("Unknown compare option: " + args[i]); paths.Add(Path.GetFullPath(args[i])); break;
            }
        }
        if (paths.Count != 2 || paths.Any(p => !File.Exists(p))) return Error("Specify two existing audio files.");
        if (spectrogram != (output != null)) return Error("Use --spectrogram with --output <png>.");
        if (spectrogram && !Path.GetExtension(output!).Equals(".png", StringComparison.OrdinalIgnoreCase)) return Error("Spectrogram comparison output must be PNG.");
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            object result;
            WaveformStreamMeasurement? comparison = null;
            if (spectrogram)
            {
                ExportService.ValidateDestination(output!, paths);
                var channel = difference ? SpectrogramChannel.Difference : SpectrogramChannel.Mono;
                var first = SpectrogramGenerator.GenerateRawPixels(paths[0], width, height, linear, channel, ct: cts.Token);
                var second = SpectrogramGenerator.GenerateRawPixels(paths[1], width, height, linear, channel, ct: cts.Token);
                if (first == null || second == null) return Error("Could not decode both spectrograms.");
                int combinedHeight = height * 2 + 8;
                var pixels = new byte[width * combinedHeight * 3];
                Array.Copy(first.Value.pixels, 0, pixels, 0, first.Value.pixels.Length);
                Array.Copy(second.Value.pixels, 0, pixels, width * (height + 8) * 3, second.Value.pixels.Length);
                WriteCliArtifact(output!, paths, temporary => SaveRgb24AsPng(pixels, width, combinedHeight, temporary), cts.Token);
                result = new { top = paths[0], bottom = paths[1], output, width, height = combinedHeight };
            }
            else
            {
                WaveformStreamMeasurement? measured = null;
                try { measured = exact ? WaveformStreamComparison.Measure(paths[0], paths[1], cts.Token) : WaveformStreamComparison.Align(paths[0], paths[1], cts.Token); }
                catch (IOException) { }
                if (measured is not { ComparedSamples: > 0 }) return Error("Could not decode both waveforms.");
                comparison = measured;
                result = new { measured.Correlation, measured.RmsDifference, measured.PeakDifference, measured.ComparedSamples,
                    offsetSeconds = Math.Round(measured.OffsetSeconds, 6), sampleRate = measured.SampleRate, resampled = measured.Resampled };
            }
            using var stdout = CheckedStdout.Open();
            if (json)
                stdout.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            else if (comparison is { } c)
            {
                stdout.WriteLine($"Correlation:     {c.Correlation:F4}  (1 = identical, 0 = unrelated, -1 = inverted)");
                stdout.WriteLine($"RMS difference:  {c.RmsDifference:F4}");
                stdout.WriteLine($"Peak difference: {c.PeakDifference:F4}");
                stdout.WriteLine($"Samples compared: {c.ComparedSamples:N0}");
                if (c.AlignmentNote.Length > 0) stdout.WriteLine(c.AlignmentNote.Replace("  |  ", Environment.NewLine));
            }
            else
                stdout.WriteLine($"Saved {TerminalFrame.HumanText(output!)} ({width} × {height * 2 + 8} px): top {TerminalFrame.HumanText(Path.GetFileName(paths[0]))}, bottom {TerminalFrame.HumanText(Path.GetFileName(paths[1]))}");
            return 0;
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    static int RunLookup(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help"))
        {
            WriteHelp("USAGE: audioauditorcli lookup <audio-file> [--service Spotify] [--region us] [--region-aware] [--custom-url <https-url>] [--json]\nBuild a music-service search link using the same URL rules as the desktop buttons. No browser is opened.");
            return 0;
        }
        if (ValidateOptionValues(args) is { } invalid) return Error(invalid);
        string? path = null, custom = null; string service = "Spotify", region = "us"; bool aware = false, json = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--service": service = args[++i]; break;
                case "--region": region = args[++i]; break;
                case "--region-aware": aware = true; break;
                case "--custom-url": custom = args[++i]; break;
                case "--json": json = true; break;
                default: if (IsFlagToken(args[i]) || path != null) return Error("Unknown lookup option: " + args[i]); path = Path.GetFullPath(args[i]); break;
            }
        }
        if (path == null || !File.Exists(path)) return Error("Specify an existing audio file.");
        var errors = new List<string>();
        var file = ReadMetadataRows(new[] { path }, errors, CancellationToken.None).SingleOrDefault();
        if (file == null) return Error(errors.FirstOrDefault() ?? "Could not read track metadata.");
        string query = !string.IsNullOrWhiteSpace(file.Artist) && !string.IsNullOrWhiteSpace(file.Title)
            ? file.Artist + " " + file.Title : Path.GetFileNameWithoutExtension(path);
        string? url = custom == null ? MusicServiceUrls.Build(service, query, region, aware) : MusicServiceUrls.BuildCustom(custom, query);
        if (url == null) return Error("A custom service URL must use HTTP or HTTPS.");
        using var stdout = CheckedStdout.Open();
        stdout.WriteLine(json ? JsonSerializer.Serialize(new { service = custom == null ? service : "Custom", query, url }) : url);
        return 0;
    }

    static async Task<int> RunSheetMusic(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help"))
        {
            WriteHelp("USAGE: audioauditorcli sheetmusic <audio-file> [--json]\nSearch IMSLP’s public-domain/classical catalog using track tags. Results include page links and a web-search fallback; no browser is opened.");
            return 0;
        }
        string? path = null; bool json = false;
        foreach (string arg in args)
        {
            if (arg == "--json") json = true;
            else if (IsFlagToken(arg) || path != null) return Error("Unknown sheetmusic option: " + arg);
            else path = Path.GetFullPath(arg);
        }
        if (path == null || !File.Exists(path)) return Error("Specify an existing audio file.");
        if (AudioAuditorSettings.OfflineMode) return Error("Sheet-music lookup is disabled in offline mode.");
        var errors = new List<string>();
        var row = ReadMetadataRows(new[] { path }, errors, CancellationToken.None).SingleOrDefault();
        if (row == null) return Error(errors.FirstOrDefault() ?? "Could not read track metadata.");
        string title = string.IsNullOrWhiteSpace(row.Title) ? Path.GetFileNameWithoutExtension(path) : row.Title;
        string query = string.IsNullOrWhiteSpace(row.Artist) ? title : row.Artist + " " + title;
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            var matches = await SheetMusicLookupService.SearchImslpAsync(row.Artist, title, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            using var stdout = CheckedStdout.Open();
            stdout.WriteLine(JsonSerializer.Serialize(new { query, matches, webSearchUrl = "https://www.google.com/search?q=" + Uri.EscapeDataString(query + " sheet music") },
                new JsonSerializerOptions { WriteIndented = !json, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return 0;
        }
        finally { Console.CancelKeyPress -= cancel; }
    }
}
