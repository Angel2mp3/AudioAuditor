using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI
{
    partial class Program
    {
        // ═══════════════════════════════════════════
        //  Rename (batch / smart rename from tags)
        // ═══════════════════════════════════════════

        static int RunRename(string[] args)
        {
            if (args.Length == 0 || args.Contains("--help"))
            {
                WriteHelp(@"
USAGE: audioauditorcli rename <path> [options]

Batch-rename files from their tags. Shows a preview first; nothing is renamed
without your confirmation (or --dry-run to only preview).

OPTIONS:
  --style <s>         AlbumSafe (default), ArtistTitle, TitleArtist,
                      TrackArtistTitle, AlbumArtistTitle, Custom
                      From the scan result instead of tags (adds a suffix):
                      status-bitrate   ""song [REAL 320kbps].flac"" (detected bitrate)
                      status-both      ""song [FAKE 1036kbps 320kbps].flac"" (reported, detected)
                      fake-bitrate     ""song [FAKE 1036kbps].flac"", FAKE files only
  --pattern <p>       Custom name pattern, e.g. ""{artist} - {title}"" (sets --style Custom)
  --folder-mode <m>   KeepCurrent (default), ArtistAlbum, Album, Custom
  --folder-pattern <p> Custom folder pattern, e.g. ""{artist}/{album}"" (sets folder-mode Custom)
  --no-track-numbers  Don't prefix track numbers
  --rename-clean      Also rename files that are already clean
  --name-case <mode>  none, lower, upper, title
  --spaces <mode>     keep, underscores, spaces
  --strip-featuring   Remove featuring segments from generated names
  --track-padding <n> Pad track numbers to 1-8 digits
  --find <text>       Find text in generated names (case-insensitive)
  --replace <text>    Replacement text (default: empty)
  --conflict <c>      On name clash: skip (default) or number
  --include-review    Also apply lower-confidence ('Review') matches
  --dry-run           Preview only, never rename
  -y, --yes           Apply without the confirmation prompt
  --no-recursive      Do not recurse into subfolders

EXIT CODES: 0 complete, 1 invalid input, 2 incomplete, 130 cancelled.

EXAMPLES:
  audioauditorcli rename ""C:\Music\album"" --dry-run
  audioauditorcli rename ""C:\Music"" --style ArtistTitle --conflict number -y
  audioauditorcli rename ""C:\Music"" --style fake-bitrate --dry-run
");
                return 0;
            }

            var paths = new List<string>();
            var options = SmartRenameOptions.CreateDefault();
            if (ValidateOptionValues(args) is { } optionError) return Error(optionError);
            bool recursive = true, dryRun = false, assumeYes = false, includeReview = false;
            int? quickPattern = null;

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--style" when i + 1 < args.Length:
                        quickPattern = QuickRenamePattern(args[++i]);
                        if (quickPattern != null) break;
                        if (Enum.TryParse<SmartRenameStyle>(args[i], true, out var st) && Enum.IsDefined(st)) options.Style = st;
                        else return Error($"Unknown --style: {args[i]}");
                        break;
                    case "--folder-mode" when i + 1 < args.Length:
                        if (Enum.TryParse<SmartRenameFolderMode>(args[++i], true, out var fm) && Enum.IsDefined(fm)) options.FolderMode = fm;
                        else return Error($"Unknown --folder-mode: {args[i]}");
                        break;
                    case "--pattern" when i + 1 < args.Length:
                        options.CustomPattern = args[++i]; options.Style = SmartRenameStyle.Custom; break;
                    case "--folder-pattern" when i + 1 < args.Length:
                        options.CustomFolderPattern = args[++i]; options.FolderMode = SmartRenameFolderMode.Custom; break;
                    case "--no-track-numbers": options.IncludeTrackNumbers = false; break;
                    case "--rename-clean": options.RenameCleanFiles = true; break;
                    case "--name-case":
                        if (!Enum.TryParse<SmartRenameNameCase>(args[++i], true, out var nameCase) || !Enum.IsDefined(nameCase)) return Error("Unknown name case.");
                        options.NameCase = nameCase; break;
                    case "--spaces":
                        if (!Enum.TryParse<SmartRenameSpaceMode>(args[++i], true, out var spaces) || !Enum.IsDefined(spaces)) return Error("Unknown space mode.");
                        options.SpaceMode = spaces; break;
                    case "--strip-featuring": options.StripFeaturing = true; break;
                    case "--track-padding":
                        if (!int.TryParse(args[++i], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int padding) || padding is < 1 or > 8) return Error("Track padding must be between 1 and 8.");
                        options.TrackPadWidth = padding; break;
                    case "--find": options.FindText = args[++i]; break;
                    case "--replace": options.ReplaceText = args[++i]; break;
                    case "--conflict" when i + 1 < args.Length:
                        string c = args[++i].ToLowerInvariant();
                        if (c is not ("skip" or "number" or "append" or "appendnumber"))
                            return Error($"Unknown --conflict: {c}");
                        options.ConflictBehavior = c is "number" or "append" or "appendnumber"
                            ? SmartRenameConflictBehavior.AppendNumber : SmartRenameConflictBehavior.Skip;
                        break;
                    case "--include-review": includeReview = true; break;
                    case "--dry-run": dryRun = true; break;
                    case "--yes" or "-y": assumeYes = true; break;
                    case "--no-recursive": recursive = false; break;
                    case "--recursive" or "-r": recursive = true; break;
                    default:
                        if (!args[i].StartsWith("-")) paths.Add(args[i]);
                        else return Error($"Unknown or incomplete option: {args[i]}");
                        break;
                }
            }

            if (paths.Count == 0) return Error("No input path specified.");
            var files = CollectFiles(paths, recursive, out bool incomplete, out _, allowArchives: false);
            if (files.Count == 0) return NoWritableAudio(paths, incomplete);

            using var cancellation = new CommandCancellation();
            List<AudioFileInfo> results;
            if (quickPattern != null)
            {
                // The status/bitrate styles name files from the scan verdict, so they need analysis.
                Console.WriteLine($"Analyzing {files.Count:N0} {Noun(files.Count, "file")}...");
                LoadCliCache();
                results = AnalyzeFiles(files, CreateAnalysisSettingsSnapshot(),
                    Math.Max(1, Environment.ProcessorCount / 2), true, 0, out bool userStopped, cancellationToken: cancellation.Token);
                if (userStopped || cancellation.Token.IsCancellationRequested) return 130;
                SaveCliCache();
                incomplete |= results.Any(r => !string.IsNullOrEmpty(r.ErrorMessage));
            }
            else
            {
                // Tag styles only need the tags: a full audio analysis of every file was wasted work.
                Console.WriteLine($"Reading tags for {files.Count:N0} {Noun(files.Count, "file")}...");
                var tagErrors = new List<string>();
                try { results = ReadRenameRows(files, tagErrors, cancellation.Token); }
                catch (OperationCanceledException) { return 130; }
                foreach (string error in tagErrors) Console.Error.WriteLine("  " + TerminalFrame.HumanText(error));
                incomplete |= tagErrors.Count > 0;
            }

            var preview = quickPattern is int pattern ? BuildQuickRenamePreview(results, pattern) : SmartRenameService.BuildPreview(results, options);

            bool WillApply(SmartRenamePreviewItem it) =>
                it.Confidence == SmartRenameConfidence.High ||
                (includeReview && it.Confidence == SmartRenameConfidence.Review);

            Console.WriteLine();
            foreach (var item in preview)
            {
                if (item.Confidence == SmartRenameConfidence.Skip)
                {
                    if (item.Warnings.Any(warning => warning is SmartRenameWarning.InvalidPattern
                        or SmartRenameWarning.CueSource or SmartRenameWarning.ExistingVerdict))
                    {
                        incomplete = true;
                        Console.Error.WriteLine($"  Skip {TerminalFrame.HumanText(item.CurrentName)}: {TerminalFrame.HumanText(string.Join(", ", item.Reasons))}");
                    }
                    if (item.Warnings.Any(warning => warning is SmartRenameWarning.TargetExists or SmartRenameWarning.DuplicateTarget))
                    {
                        incomplete = true;
                        Console.Error.WriteLine($"  Skip (target exists or is duplicated): {TerminalFrame.HumanText(item.NewName)}");
                    }
                    continue;
                }
                SetColor(item.Confidence == SmartRenameConfidence.High ? ConsoleColor.Green : ConsoleColor.Yellow);
                Console.Write($"  [{item.Confidence}]");
                ResetColor();
                Console.WriteLine($" {TerminalFrame.HumanText(item.CurrentName)}");
                Console.WriteLine($"        -> {TerminalFrame.HumanText(item.NewName)}");
                if (item.Warnings.Count > 0)
                    Console.WriteLine($"        ({TerminalFrame.HumanText(string.Join(", ", item.Warnings))})");
            }

            int renamable = preview.Count(WillApply);
            int reviewCount = preview.Count(p => p.Confidence == SmartRenameConfidence.Review);
            int skipped = preview.Count(p => p.Confidence == SmartRenameConfidence.Skip);
            Console.WriteLine();
            Console.WriteLine($"  {renamable} to rename, {reviewCount} need review" +
                $"{(includeReview ? " (included)" : " — use --include-review to apply")}, {skipped} skipped.");

            if (dryRun)
            {
                Console.WriteLine("  [DRY RUN] No files changed.");
                CleanupTempDirs();
                return incomplete ? 2 : 0;
            }
            if (renamable == 0)
            {
                Console.WriteLine("  Nothing to rename.");
                CleanupTempDirs();
                return incomplete ? 2 : 0;
            }
            if (!assumeYes)
            {
                Console.Write($"  Apply {renamable} rename(s)? [y/N] ");
                string? ans = Console.ReadLine()?.Trim().ToLowerInvariant();
                if (cancellation.Token.IsCancellationRequested || (ans != "y" && ans != "yes"))
                {
                    Console.WriteLine("  Cancelled.");
                    CleanupTempDirs();
                    return 130;
                }
            }

            var renamed = new List<(string Source, string Destination)>();
            int failed = 0;
            foreach (var item in preview)
            {
                if (cancellation.Token.IsCancellationRequested) break;
                if (!WillApply(item)) continue;
                try
                {
                    var outcome = FileRenamer.Rename(item.FilePath, item.TargetPath);
                    if (outcome == RenameOutcome.TargetExists)
                    {
                        Console.Error.WriteLine($"  Skip (target exists): {TerminalFrame.HumanText(item.NewName)}");
                        failed++;
                        continue;
                    }
                    if (outcome == RenameOutcome.Unchanged
                        && string.Equals(item.FilePath, item.TargetPath, StringComparison.Ordinal)) continue;
                    if (outcome == RenameOutcome.Unchanged)
                    {
                        Console.Error.WriteLine($"  Failed: {TerminalFrame.HumanText(item.CurrentName)} — the source file is missing or no longer available.");
                        failed++;
                        continue;
                    }
                    renamed.Add((item.FilePath, item.TargetPath));
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"  Failed: {TerminalFrame.HumanText(item.CurrentName)} — {TerminalFrame.HumanText(ex.Message)}");
                    failed++;
                }
            }
            FavoritesService.MigratePaths(renamed);
            Console.WriteLine($"  Renamed {renamed.Count}, {failed} skipped/failed.");
            CleanupTempDirs();
            if (cancellation.Token.IsCancellationRequested) return 130;
            return incomplete || failed > 0 ? 2 : 0;
        }

        /// <summary>
        /// What <see cref="SmartRenameService"/> reads from a row: the path and the Artist, Title and
        /// Album the analyzer takes from the same tags. A file whose tags cannot be read is still
        /// listed, so its name can be parsed, and the error is reported.
        /// </summary>
        internal static List<AudioFileInfo> ReadRenameRows(IReadOnlyList<string> files, List<string> errors, CancellationToken cancellationToken)
        {
            var rows = new List<AudioFileInfo>(files.Count);
            foreach (string path in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string full = Path.GetFullPath(path);
                var row = new AudioFileInfo
                {
                    FilePath = full, FileName = Path.GetFileName(full), FolderPath = Path.GetDirectoryName(full) ?? "",
                    Extension = Path.GetExtension(full).ToLowerInvariant()
                };
                try
                {
                    using var file = TagLib.File.Create(full);
                    AudioAnalyzer.ReadTagIdentity(file, row);
                }
                // TagLib throws more than its own exception types on malformed files; one bad file
                // must not end the whole rename.
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    errors.Add(Path.GetFileName(full) + ": " + ex.Message);
                }
                rows.Add(row);
            }
            return rows;
        }

        /// <summary>The scan-result styles, numbered as the desktop app's quick-rename patterns.</summary>
        internal static int? QuickRenamePattern(string style) => style.ToLowerInvariant() switch
        {
            "fake-bitrate" => 0,
            "status-bitrate" => 1,
            "status-both" => 2,
            _ => null
        };

        /// <summary>
        /// The desktop app's quick rename as a preview: the same names (RenameNaming), so a file
        /// renamed here and one renamed from the grid match. A file the pattern does not apply to,
        /// a CUE track, or a name that is already taken is skipped.
        /// </summary>
        internal static List<SmartRenamePreviewItem> BuildQuickRenamePreview(IReadOnlyList<AudioFileInfo> results, int pattern)
        {
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var claimed = new HashSet<string>(comparer);
            var references = new CueReferenceIndex();
            var preview = new List<SmartRenamePreviewItem>();
            foreach (var file in results.OrderBy(r => r.FilePath, comparer))
            {
                string current = Path.GetFileName(file.FilePath);
                var item = new SmartRenamePreviewItem { File = file, FilePath = file.FilePath, FileName = current, CurrentName = current, NewName = current, TargetPath = file.FilePath, Confidence = SmartRenameConfidence.Skip };
                preview.Add(item);
                if (file.IsCueVirtualTrack || !string.IsNullOrEmpty(file.ErrorMessage)) continue;
                string? name = RenameNaming.QuickRenameFileName(file, pattern, out bool review);
                if (review)
                {
                    item.Warnings.Add(SmartRenameWarning.ExistingVerdict);
                    item.Reasons.Add("Review the existing bitrate label");
                }
                if (File.Exists(file.FilePath) && references.Find(file.FilePath) != null)
                {
                    item.Warnings.Add(SmartRenameWarning.CueSource);
                    item.Reasons.Add("A CUE sheet may reference this recording");
                    continue;
                }
                if (name == null || comparer.Equals(name, current)) continue;
                item.NewName = name;
                item.TargetPath = Path.Combine(Path.GetDirectoryName(file.FilePath) ?? "", name);
                if (!claimed.Add(item.TargetPath)) item.Warnings.Add(SmartRenameWarning.DuplicateTarget);
                else if (File.Exists(item.TargetPath)) item.Warnings.Add(SmartRenameWarning.TargetExists);
                else item.Confidence = SmartRenameConfidence.High;
            }
            return preview;
        }

        // ═══════════════════════════════════════════
        //  Duplicates
        // ═══════════════════════════════════════════

        static int RunDuplicates(string[] args)
        {
            if (!args.Contains("--json", StringComparer.OrdinalIgnoreCase)) return FindDuplicates(args, null);
            // Progress moves to stderr, so stdout holds the result and nothing else.
            var output = Console.Out;
            Console.SetOut(Console.Error);
            try { return FindDuplicates(args.Where(a => !a.Equals("--json", StringComparison.OrdinalIgnoreCase)).ToArray(), output); }
            finally { Console.SetOut(output); }
        }

        static int FindDuplicates(string[] args, TextWriter? json)
        {
            if (args.Length == 0 || args.Contains("--help"))
            {
                WriteHelp(@"
USAGE: audioauditorcli duplicates <path> [options]

Find duplicate tracks in a folder (by tags and/or by size+duration, or by the audio
itself). Each group lists the best copy first, marked keep, with the reason.

OPTIONS:
  --by <how>        Match by: both (default), metadata, size, or audio (alias
                    fingerprint): compares Chromaprint fingerprints, so the same
                    recording matches across formats, bitrates and tags. Needs fpcalc
  --json            Print the groups as JSON; progress goes to stderr
  --no-recursive    Do not recurse into subfolders
");
                return 0;
            }

            var paths = new List<string>();
            bool recursive = true;
            var strategy = DuplicateStrategy.Both;
            bool byAudio = false;
            if (ValidateOptionValues(args) is { } optionError) return Error(optionError);

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--by" when i + 1 < args.Length:
                        string by = args[++i].ToLowerInvariant();
                        if (by is not ("both" or "metadata" or "meta" or "tags" or "size" or "duration" or "sizeduration" or "audio" or "fingerprint"))
                            return Error($"Unknown --by: {by}");
                        byAudio = by is "audio" or "fingerprint";
                        strategy = by switch
                        {
                            "metadata" or "meta" or "tags" => DuplicateStrategy.Metadata,
                            "size" or "duration" or "sizeduration" => DuplicateStrategy.SizeDuration,
                            _ => DuplicateStrategy.Both
                        };
                        break;
                    case "--no-recursive": recursive = false; break;
                    case "--recursive" or "-r": recursive = true; break;
                    default:
                        if (!args[i].StartsWith("-")) paths.Add(args[i]);
                        else return Error($"Unknown or incomplete option: {args[i]}");
                        break;
                }
            }

            if (paths.Count == 0) return Error("No input path specified.");
            var files = CollectFiles(paths, recursive, out _, out _, writing: false);
            if (files.Count == 0) return Error("No supported audio files found.");

            Console.WriteLine($"Analyzing {files.Count:N0} {Noun(files.Count, "file")} for duplicates...");
            LoadCliCache();
            var results = AnalyzeFiles(files, CreateAnalysisSettingsSnapshot(),
                Math.Max(1, Environment.ProcessorCount / 2), true, 0, out bool userStopped);
            if (userStopped) return 130;
            SaveCliCache();

            List<IGrouping<string, AudioFileInfo>> groups;
            int unfingerprinted = 0;
            if (byAudio)
            {
                using var cancellation = new CommandCancellation();
                try
                {
                    int lastShown = -1;
                    var match = DuplicateAudioMatch.FindAsync(results, new SynchronousProgress<(int Done, int Total)>(p =>
                    {
                        // Ten updates over the run; a terminal line per file would flood the scrollback.
                        // Workers report out of order, so only a step past the last one shown prints.
                        int step = p.Total == 0 ? 10 : p.Done * 10 / p.Total;
                        if (step <= lastShown) return;
                        lastShown = step;
                        Console.WriteLine($"  Fingerprinting {p.Done:N0} / {p.Total:N0}...");
                    }), cancellation.Token, rememberFingerprints: _cliCacheEnabled).GetAwaiter().GetResult();
                    groups = match.Groups;
                    unfingerprinted = match.Unfingerprinted;
                }
                catch (DuplicateAudioMatch.ToolUnavailableException ex)
                {
                    CleanupTempDirs();
                    return Error(ex.Message);
                }
                catch (OperationCanceledException) when (cancellation.Token.IsCancellationRequested)
                {
                    CleanupTempDirs();
                    Console.Error.WriteLine("Cancelled.");
                    return 130;
                }
                if (unfingerprinted > 0)
                    Console.WriteLine($"  {unfingerprinted:N0} {Noun(unfingerprinted, "file")} could not be fingerprinted and {(unfingerprinted == 1 ? "was" : "were")} not compared.");
            }
            else
            {
                groups = DuplicateFinder.FindDuplicates(results, strategy,
                    OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal, CancellationToken.None);
            }
            json?.WriteLine(JsonSerializer.Serialize(new
            {
                files = files.Count,
                notCompared = unfingerprinted,
                groups = groups.Select(g => new
                {
                    match = g.Key,
                    files = DuplicateRanker.Rank(g).Select((copy, i) => new
                    {
                        path = copy.File.FilePath, keep = i == 0, reason = copy.Reason, status = copy.File.Status.ToString(),
                        bitrate = RowBitrate(copy.File), durationSeconds = Math.Round(copy.File.DurationSeconds, 3), sizeBytes = copy.File.FileSizeBytes
                    })
                })
            }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine();
            if (groups.Count == 0)
            {
                Console.WriteLine("  No duplicates found.");
                CleanupTempDirs();
                return 0;
            }

            int n = 0;
            foreach (var g in groups)
            {
                n++;
                SetColor(ConsoleColor.Cyan);
                Console.WriteLine($"  Group {n} ({g.Count()} files): {g.Key}");
                ResetColor();
                var ranked = DuplicateRanker.Rank(g);
                for (int i = 0; i < ranked.Count; i++)
                {
                    if (i == 0) SetColor(ConsoleColor.Green);
                    Console.WriteLine($"    {(i == 0 ? "keep" : "    ")}  {ranked[i].File.FilePath}");
                    if (i == 0) ResetColor();
                    Console.WriteLine($"            {ranked[i].Reason}");
                }
            }
            Console.WriteLine();
            Console.WriteLine($"  {groups.Count} duplicate group(s) across {groups.Sum(g => g.Count())} files.");
            CleanupTempDirs();
            return 0;
        }

        /// <summary>Reports on the calling thread, one at a time: console output stays in order.</summary>
        sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
        {
            private readonly object _gate = new();
            public void Report(T value) { lock (_gate) report(value); }
        }

        // ═══════════════════════════════════════════
        //  Identify (AcoustID fingerprint)
        // ═══════════════════════════════════════════

        static async Task<int> RunIdentify(string[] args)
        {
            if (args.Length == 0 || args.Contains("--help"))
            {
                WriteHelp(@"
USAGE: audioauditorcli identify <file> [options]

Identify a track by its audio fingerprint (AcoustID + MusicBrainz).

OPTIONS:
  --api-key <key>   AcoustID API key (or set ACOUSTID_API_KEY).
                    Free key: https://acoustid.org/new-application
  --apply           Write the top match's title/artist/album to the file's tags

Note: on Linux/macOS the 'fpcalc' tool (chromaprint) must be on your PATH.
");
                return 0;
            }

            string? file = null, apiKey = null;
            if (ValidateOptionValues(args) is { } optionError) return Error(optionError);
            bool apply = false;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--api-key" when i + 1 < args.Length: apiKey = args[++i]; break;
                    case "--apply": apply = true; break;
                    default:
                        if (!args[i].StartsWith("-") && file == null) file = args[i];
                        else return Error($"Unknown or incomplete option: {args[i]}");
                        break;
                }
            }

            if (file == null) return Error("No file specified. Usage: identify <file> [--api-key <key>]");
            if (AudioAuditorSettings.OfflineMode) return Error("AcoustID identification is disabled in Offline Mode.");
            string filePath = Path.GetFullPath(file);
            if (!File.Exists(filePath)) return Error($"File not found: {filePath}");
            if (apply && (ArchiveExtensions.Contains(Path.GetExtension(filePath)) || IsExtractedScanPath(filePath)))
                return Error("Use original audio files when applying an AcoustID match.");

            apiKey ??= Environment.GetEnvironmentVariable("ACOUSTID_API_KEY");
            if (string.IsNullOrWhiteSpace(apiKey))
                return Error("No AcoustID API key. Pass --api-key <key> or set the ACOUSTID_API_KEY " +
                             "environment variable.\n  Get a free key at https://acoustid.org/new-application");

            Console.WriteLine($"Fingerprinting {TerminalFrame.HumanText(Path.GetFileName(filePath))}...");
            using var cancellation = new CommandCancellation();
            List<AcoustIdResult> results;
            try
            {
                results = await AcoustIdService.Identify(filePath, apiKey, cancellation.Token);
            }
            catch (OperationCanceledException) when (cancellation.Token.IsCancellationRequested)
            {
                Console.Error.WriteLine("Cancelled.");
                return 130;
            }
            catch (Exception ex)
            {
                return Error($"Identify failed: {ex.Message}");
            }

            if (results.Count == 0)
            {
                ColorWriteLine(ConsoleColor.Yellow, "  No match found.");
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    Console.WriteLine("  Note: AcoustID needs the 'fpcalc' tool (chromaprint) on your PATH on Linux/macOS.");
                return 0;
            }

            Console.WriteLine();
            foreach (var r in results.Take(5).Select((r, idx) => (r, idx)))
            {
                SetColor(r.idx == 0 ? ConsoleColor.Green : ConsoleColor.Gray);
                Console.Write($"  [{r.r.Score:P0}]");
                ResetColor();
                string album = string.IsNullOrEmpty(r.r.Album) ? "" : $" ({TerminalFrame.HumanText(r.r.Album)})";
                Console.WriteLine($" {TerminalFrame.HumanText(r.r.Artist)} — {TerminalFrame.HumanText(r.r.Title)}{album}");
                if (!string.IsNullOrEmpty(r.r.MusicBrainzRecordingId))
                    Console.WriteLine($"         MBID: {r.r.MusicBrainzRecordingId}");
            }

            if (apply)
            {
                var best = results[0];
                try
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    MetadataWriteTransaction.Edit(filePath, backup: false, tagFile =>
                    {
                        var tag = TagFields.Of(tagFile);
                        if (!string.IsNullOrEmpty(best.Title)) tag.Title = best.Title;
                        if (!string.IsNullOrEmpty(best.Artist)) tag.Performers = new[] { best.Artist };
                        if (!string.IsNullOrEmpty(best.Album)) tag.Album = best.Album;
                    }, cancellation.Token);
                    Console.WriteLine("  Applied top match to tags.");
                }
                catch (OperationCanceledException) when (cancellation.Token.IsCancellationRequested)
                {
                    Console.Error.WriteLine("Cancelled.");
                    return 130;
                }
                catch (Exception ex)
                {
                    return Error($"Failed to write tags: {ex.Message}");
                }
            }
            return 0;
        }

        // ═══════════════════════════════════════════
        //  Metadata enrich (online auto-fill) — invoked from RunMetadata
        // ═══════════════════════════════════════════

        static int RunMetadataEnrich(string path, string[] args)
            => RunMetadataEnrichAsync(path, args).GetAwaiter().GetResult();

        /// <summary>
        /// Lists or applies the <c>.audioauditor-backup-*</c> copies taken before past tag writes.
        /// The GUI equivalent is Windows/RestoreBackupWindow; both go through FileRenamer so they
        /// agree on which copy counts as "the original".
        /// </summary>
        static int RunMetadataRestore(string path, bool listOnly, string[] args)
        {
            bool recursive = true, dryRun = false, assumeYes = false, newest = false;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--dry-run": dryRun = true; break;
                    case "--yes" or "-y": assumeYes = true; break;
                    case "--newest": newest = true; break;
                    case "--no-recursive": recursive = false; break;
                    case "--recursive" or "-r": recursive = true; break;
                    default: return Error($"Unknown or incomplete option: {args[i]}");
                }
            }

            var paths = new List<string> { path };
            var files = CollectFiles(paths, recursive, out bool incomplete, out _, allowArchives: listOnly);
            if (files.Count == 0) return listOnly ? Error("No supported audio files found.") : NoWritableAudio(paths, incomplete);

            // One entry per file: the backup that would be restored, plus how many exist.
            var candidates = new List<(string file, string backup, int total)>();
            foreach (string file in files)
            {
                var backups = FileRenamer.FindBackups(file);
                if (backups.Count == 0) continue;
                // FindBackups is oldest first; the oldest predates every edit, so it is the default.
                candidates.Add((file, newest ? backups[^1] : backups[0], backups.Count));
            }

            if (candidates.Count == 0)
            {
                Console.WriteLine($"  No backups found for {files.Count:N0} {Noun(files.Count, "file")}.");
                Console.WriteLine("  Backups are only written when the --backup flag (or the GUI's " +
                                  "\"Back up first\" box) was used for the edit.");
                return incomplete ? 2 : 0;
            }

            Console.WriteLine($"  {candidates.Count:N0} {Noun(candidates.Count, "file")} with backups:");
            foreach (var (file, backup, total) in candidates)
            {
                string stamp = BackupTimestamp(backup);
                string extra = total > 1 ? $"  ({total} backups, using the {(newest ? "newest" : "oldest")})" : "";
                Console.WriteLine($"    {Path.GetFileName(file)}  <-  {stamp}{extra}");
            }

            if (listOnly) return 0;

            if (dryRun)
            {
                Console.WriteLine("  [DRY RUN] No files changed.");
                return 0;
            }

            if (!assumeYes)
            {
                Console.Write($"  Overwrite {candidates.Count:N0} {Noun(candidates.Count, "file")} with these backups? [y/N] ");
                string? ans = Console.ReadLine()?.Trim().ToLowerInvariant();
                if (ans != "y" && ans != "yes")
                {
                    Console.WriteLine("  Cancelled.");
                    return 0;
                }
            }

            int restored = 0, failed = 0;
            foreach (var (file, backup, _) in candidates)
            {
                try
                {
                    var outcome = FileRenamer.Restore(backup, file);
                    if (outcome == RestoreOutcome.Restored) { restored++; continue; }

                    failed++;
                    Console.Error.WriteLine($"    {Path.GetFileName(file)}: {outcome}");
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.Error.WriteLine($"    {Path.GetFileName(file)}: {ex.Message}");
                }
            }

            Console.WriteLine($"  Restored {restored:N0} {Noun(restored, "file")}" + (failed > 0 ? $", {failed} failed" : "") + ".");
            Console.WriteLine("  The backup copies were kept.");
            return incomplete || failed > 0 ? 2 : 0;
        }

        /// <summary>The UTC stamp embedded in a backup's name, or its filename when unparseable.</summary>
        static string BackupTimestamp(string backupPath)
        {
            string name = Path.GetFileName(backupPath);
            int at = name.LastIndexOf(FileRenamer.BackupSuffix, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return name;

            string stamp = name[(at + FileRenamer.BackupSuffix.Length)..];
            return DateTime.TryParseExact(stamp, "yyyyMMddHHmmss",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal |
                    System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsed)
                ? parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
                : name;
        }

        static async Task<int> RunMetadataEnrichAsync(string path, string[] args)
        {
            bool recursive = true, dryRun = false, all = false, useAcoustId = false, assumeYes = false;
            if (ValidateOptionValues(args) is { } optionError) return Error(optionError);
            bool useDeezer = false, useTheAudioDb = false;
            // Match the GUI: only high-confidence matches are written unless the user opts in.
            bool includeUncertain = false, backup = false;
            string? apiKey = null, discogsToken = null, fanartKey = null;
            string? streamingLink = null, spotifyId = null, spotifySecret = null, youTubeKey = null;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--dry-run": dryRun = true; break;
                    case "--all": all = true; break;
                    case "--acoustid": useAcoustId = true; break;
                    case "--api-key" when i + 1 < args.Length: apiKey = args[++i]; break;
                    case "--deezer": useDeezer = true; break;
                    case "--theaudiodb": useTheAudioDb = true; break;
                    case "--discogs-token" when i + 1 < args.Length: discogsToken = args[++i]; break;
                    case "--fanarttv-key" when i + 1 < args.Length: fanartKey = args[++i]; break;
                    case "--streaming-link" when i + 1 < args.Length: streamingLink = args[++i]; break;
                    case "--spotify-id" when i + 1 < args.Length: spotifyId = args[++i]; break;
                    case "--spotify-secret" when i + 1 < args.Length: spotifySecret = args[++i]; break;
                    case "--youtube-key" when i + 1 < args.Length: youTubeKey = args[++i]; break;
                    case "--yes" or "-y": assumeYes = true; break;
                    case "--include-uncertain": includeUncertain = true; break;
                    case "--backup": backup = true; break;
                    case "--no-recursive": recursive = false; break;
                    case "--recursive" or "-r": recursive = true; break;
                    default: return Error($"Unknown or incomplete option: {args[i]}");
                }
            }

            if (streamingLink != null && streamingLink.ToLowerInvariant() is not
                ("deezer" or "apple" or "applemusic" or "itunes" or "spotify" or "youtube" or "yt"))
                return Error($"Unknown --streaming-link: {streamingLink}");

            var paths = new List<string> { path };
            var files = CollectFiles(paths, recursive, out bool incomplete, out _, allowArchives: false);
            if (files.Count == 0) return NoWritableAudio(paths, incomplete);
            if (AudioAuditorSettings.OfflineMode) return Error("Online metadata enrichment is disabled in Offline Mode.");

            using var cancellation = new CommandCancellation();
            Console.WriteLine($"Reading {files.Count:N0} {Noun(files.Count, "file")}...");
            LoadCliCache();
            var results = AnalyzeFiles(files, CreateAnalysisSettingsSnapshot(),
                Math.Max(1, Environment.ProcessorCount / 2), true, 0, out bool userStopped, cancellationToken: cancellation.Token);
            if (userStopped || cancellation.Token.IsCancellationRequested) return 130;
            SaveCliCache();
            incomplete |= results.Any(r => !string.IsNullOrEmpty(r.ErrorMessage));

            var service = new MetadataEnrichmentService();
            var options = MetadataEnrichmentOptions.CreateDefault();
            options.MissingOnly = !all;
            options.UseITunes = true;
            options.UseDeezer = useDeezer;
            options.UseTheAudioDb = useTheAudioDb;
            if (useAcoustId)
            {
                apiKey ??= Environment.GetEnvironmentVariable("ACOUSTID_API_KEY");
                if (string.IsNullOrWhiteSpace(apiKey))
                    return Error("--acoustid needs --api-key <key> or the ACOUSTID_API_KEY environment variable.");
                options.UseAcoustId = true;
                options.AcoustIdApiKey = apiKey;
            }

            discogsToken ??= Environment.GetEnvironmentVariable("DISCOGS_TOKEN");
            if (!string.IsNullOrWhiteSpace(discogsToken))
            {
                options.UseDiscogs = true;
                options.DiscogsToken = discogsToken;
            }
            fanartKey ??= Environment.GetEnvironmentVariable("FANARTTV_API_KEY");
            if (!string.IsNullOrWhiteSpace(fanartKey))
            {
                options.UseFanartTv = true;
                options.FanartTvApiKey = fanartKey;
            }

            // Streaming link → Comment is opt-in via --streaming-link <platform>; otherwise leave it off.
            if (string.IsNullOrWhiteSpace(streamingLink))
            {
                options.EnabledFields.Remove(MetadataEnrichmentField.StreamingLink);
            }
            else
            {
                options.StreamingLinkPlatform = streamingLink.Trim().ToLowerInvariant() switch
                {
                    "apple" or "applemusic" or "itunes" => StreamingLinkPlatform.Apple,
                    "spotify" => StreamingLinkPlatform.Spotify,
                    "youtube" or "yt" => StreamingLinkPlatform.YouTube,
                    _ => StreamingLinkPlatform.Deezer
                };
                options.SpotifyClientId = spotifyId ?? Environment.GetEnvironmentVariable("SPOTIFY_CLIENT_ID") ?? "";
                options.SpotifyClientSecret = spotifySecret ?? Environment.GetEnvironmentVariable("SPOTIFY_CLIENT_SECRET") ?? "";
                options.YouTubeApiKey = youTubeKey ?? Environment.GetEnvironmentVariable("YOUTUBE_API_KEY") ?? "";
            }

            var sources = new List<string> { "MusicBrainz", "Cover Art Archive" };
            if (options.UseDeezer) sources.Add("Deezer");
            if (options.UseTheAudioDb) sources.Add("TheAudioDB");
            if (options.UseITunes) sources.Add("Apple/iTunes");
            if (options.UseAcoustId) sources.Add("AcoustID");
            if (options.UseDiscogs) sources.Add("Discogs");
            if (options.UseFanartTv) sources.Add("fanart.tv");
            Console.WriteLine($"Searching online metadata ({string.Join(", ", sources)})...");
            Console.WriteLine();

            // Live per-file result lines as each file finishes (serialised so they don't interleave).
            var consoleLock = new object();
            var failures = new List<string>();
            // Not Progress<T>: with no SynchronizationContext (there never is one in a console app)
            // it queues each callback to the thread pool, so these per-file lines raced the main
            // thread and printed *after* the "No metadata to add." summary. Reporting inline keeps
            // the transcript in order; consoleLock still serialises the concurrent workers.
            var progress = new InlineProgress<EnrichmentProgress>(p =>
            {
                lock (consoleLock)
                {
                    switch (p.Outcome)
                    {
                        case EnrichmentOutcome.Matched: SetColor(ConsoleColor.Green); Console.Write("  ✓ "); break;
                        case EnrichmentOutcome.LowConfidence: SetColor(ConsoleColor.Yellow); Console.Write("  ~ "); break;
                        case EnrichmentOutcome.NoMatch: SetColor(ConsoleColor.DarkGray); Console.Write("  ✗ "); break;
                        default: SetColor(ConsoleColor.Red); Console.Write("  ! "); break;
                    }
                    ResetColor();
                    Console.WriteLine($"[{p.Done}/{p.Total}] {TerminalFrame.HumanText(p.FileName)} — {TerminalFrame.HumanText(p.Message)}");
                    if (p.Outcome is EnrichmentOutcome.NoMatch or EnrichmentOutcome.Error)
                        failures.Add($"{p.FileName} — {p.Message}");
                }
            });

            IReadOnlyList<MetadataEnrichmentPreview> previews;
            try
            {
                previews = await service.PreviewAsync(results, options, progress, ct: cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (cancellation.Token.IsCancellationRequested)
            {
                Console.Error.WriteLine("Cancelled.");
                return 130;
            }
            incomplete |= previews.Any(p => p.HadProviderErrors && p.Candidate == null);

            Console.WriteLine();
            if (failures.Count > 0)
            {
                SetColor(ConsoleColor.Yellow);
                Console.WriteLine($"  {failures.Count:N0} {Noun(failures.Count, "file")} could not be matched:");
                ResetColor();
                foreach (var f in failures)
                    Console.WriteLine($"    - {TerminalFrame.HumanText(f)}");
                Console.WriteLine();
            }

            var toApply = new List<MetadataEnrichmentChange>();
            int filesWithChanges = 0;
            foreach (var p in previews)
            {
                if (p.Changes.Count == 0) continue;
                filesWithChanges++;
                Console.WriteLine();
                SetColor(ConsoleColor.Cyan);
                Console.WriteLine($"  {TerminalFrame.HumanText(p.File.FileName)}  [{TerminalFrame.HumanText(p.Status)}]");
                ResetColor();
                // Same bar as the GUI's "Apply High-Confidence". This used to sit at the review
                // threshold, so `aa tag` wrote matches the GUI would have held back for a human.
                bool confident = p.Confidence >= (includeUncertain
                    ? MetadataEnrichmentService.ReviewConfidenceThreshold
                    : MetadataEnrichmentService.HighConfidenceThreshold);
                foreach (var ch in p.Changes)
                {
                    string oldV = string.IsNullOrEmpty(ch.OldValue) ? "(empty)" : ch.OldValue;
                    Console.WriteLine($"      {ch.Field}: \"{TerminalFrame.HumanText(oldV)}\" -> \"{TerminalFrame.HumanText(ch.NewValue)}\"  ({TerminalFrame.HumanText(ch.Provider)})");
                    if (confident)
                    {
                        ch.IsSelected = true;
                        toApply.Add(ch);
                    }
                }
            }

            Console.WriteLine();
            if (filesWithChanges == 0)
            {
                Console.WriteLine("  No metadata to add.");
                CleanupTempDirs();
                return incomplete ? 2 : 0;
            }
            Console.WriteLine($"  {toApply.Count:N0} {Noun(toApply.Count, "change")} to apply across {filesWithChanges:N0} {Noun(filesWithChanges, "file")}.");

            if (dryRun)
            {
                Console.WriteLine("  [DRY RUN] No files changed.");
                CleanupTempDirs();
                return incomplete ? 2 : 0;
            }
            if (toApply.Count == 0)
            {
                Console.WriteLine("  Nothing confident enough to apply automatically.");
                if (!includeUncertain)
                    Console.WriteLine("  Re-run with --include-uncertain to also write matches that need review.");
                CleanupTempDirs();
                return incomplete ? 2 : 0;
            }
            if (!assumeYes)
            {
                Console.Write($"  Write {toApply.Count:N0} tag {Noun(toApply.Count, "change")}? [y/N] ");
                string? ans = Console.ReadLine()?.Trim().ToLowerInvariant();
                if (cancellation.Token.IsCancellationRequested || (ans != "y" && ans != "yes"))
                {
                    Console.WriteLine("  Cancelled.");
                    CleanupTempDirs();
                    return 130;
                }
            }

            var summary = await service.ApplyAsync(toApply, createBackups: backup, ct: cancellation.Token);
            Console.WriteLine($"  Applied {summary.ChangesApplied:N0} {Noun(summary.ChangesApplied, "change")} to {summary.FilesChanged:N0} {Noun(summary.FilesChanged, "file")}" +
                (summary.FailedFiles > 0 ? $", {summary.FailedFiles} failed" : "") + ".");
            foreach (var e in summary.Errors)
                Console.Error.WriteLine($"    {TerminalFrame.HumanText(e)}");
            CleanupTempDirs();
            if (summary.Cancelled || cancellation.Token.IsCancellationRequested)
            {
                Console.Error.WriteLine("Cancelled. Completed metadata writes were kept.");
                return 130;
            }
            return incomplete || summary.FailedFiles > 0 ? 2 : 0;
        }

        /// <summary>
        /// <see cref="IProgress{T}"/> that runs the handler on the thread that reported, instead of
        /// posting it to the thread pool the way <see cref="Progress{T}"/> does when no
        /// <see cref="System.Threading.SynchronizationContext"/> exists. Console output has to stay
        /// in the order it was written.
        /// </summary>
        private sealed class InlineProgress<T> : IProgress<T>
        {
            private readonly Action<T> _handler;
            public InlineProgress(Action<T> handler) => _handler = handler;
            public void Report(T value) => _handler(value);
        }
    }
}
