using System.Globalization;
using System.Text.Json;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    static int RunSaveCover(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help"))
        {
            WriteHelp("USAGE: audioauditorcli metadata save-cover <file> -o <image> [--overwrite] [--json]\nSave the original embedded image bytes. Existing images are kept unless --overwrite is specified.");
            return 0;
        }
        if (ValidateOptionValues(args) is { } invalid) return Error(invalid);
        string? path = null, output = null; bool overwrite = false, json = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "-o" or "--output": output = args[++i]; break;
                case "--overwrite": overwrite = true; break;
                case "--json": json = true; break;
                default: if (IsFlagToken(args[i]) || path != null) return Error("Unknown save-cover option: " + args[i]); path = args[i]; break;
            }
        }
        if (path == null || output == null) return Error("Specify an audio file and --output image path.");
        var cover = MetadataEditService.ReadCover(path);
        if (cover == null) return Error("The file has no embedded cover.");
        string extension = Path.GetExtension(output).ToLowerInvariant();
        if (extension != cover.Extension && !(extension == ".jpeg" && cover.Extension == ".jpg")) return Error("Use the embedded image extension: " + cover.Extension);
        WriteCliArtifact(output, new[] { path }, temporary => File.WriteAllBytes(temporary, cover.Data), CancellationToken.None, overwrite);
        using var stdout = CheckedStdout.Open();
        stdout.WriteLine(json ? JsonSerializer.Serialize(new { filePath = path, outputPath = output, mimeType = cover.MimeType, bytes = cover.Data.Length }) : output);
        return 0;
    }

    static async Task<int> RunMetadataWorkflow(string action, string[] args)
    {
        if (args.Length == 0 || args.Contains("--help"))
        {
            WriteHelp($"""
USAGE: audioauditorcli metadata {action} <path> [options]
  --dry-run              Preview without changing files
  -y, --yes              Apply without an interactive confirmation
  --backup               Create a backup before changing each file
  --json                 Write one JSON preview/result document
  --no-recursive         Do not recurse into folders
  --fields <list>         Comma-separated fields to copy/import/write (or all)
  --input <text-file>     Tracklist, CSV/TSV or Field: value input for import
  --match <how>           Match tracklist lines by title, number or order. Without it, titles
                          are matched; number and order are only suggested in the preview
  --source <path>         Master file for copy; source folder for transfer
  --remove-comments      Clear all comments during clean
  --title-only           Clean titles only
  --comment-only         Clean comments only
Batch options: --title, --artist, --album, --album-artist, --year, --genre,
  --composer, --comment, --disc, --track <number>, --track-start <number>,
  --cover <image>, --remove-cover, --fetch-cover.
write-analysis requires --fields. --no-summary and --no-custom-tags control tag types.
For strip, --fields chooses tag groups; omit it to strip all groups.
Archived and virtual CUE inputs cannot be changed. Completed changes survive cancellation.
""");
            if (action == "write-analysis")
                Console.WriteLine("Analysis fields: " + string.Join(", ", AnalysisTagWriteService.Fields.Select(f => f.Key)));
            return 0;
        }
        if (ValidateOptionValues(args) is { } invalid) return Error(invalid);
        var paths = new List<string>();
        bool dryRun = false, yes = false, backup = false, json = false, recursive = true;
        string? input = null, source = null, fieldsArg = null, coverPath = null;
        var match = TracklistMatch.Automatic;
        var clean = new JunkCleanOptions();
        var batch = new BatchFieldEditOptions();
        var write = new AnalysisTagWriteOptions();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--dry-run": dryRun = true; break;
                case "-y" or "--yes": yes = true; break;
                case "--backup": backup = true; break;
                case "--json": json = true; break;
                case "--no-recursive": recursive = false; break;
                case "--recursive" or "-r": recursive = true; break;
                case "--fields" when action is "import" or "copy" or "transfer" or "write-analysis" or "strip": fieldsArg = args[++i]; break;
                case "--input" when action == "import": input = args[++i]; break;
                case "--match" when action == "import":
                    if (!Enum.TryParse(args[++i], true, out match) || match is not (TracklistMatch.Title or TracklistMatch.Number or TracklistMatch.Order))
                        return Error("Use --match title, number or order.");
                    break;
                case "--source" when action is "copy" or "transfer": source = args[++i]; break;
                case "--remove-comments" when action == "clean": clean.RemoveAllComments = true; break;
                case "--title-only" when action == "clean": clean.CleanTitle = true; clean.CleanComment = false; break;
                case "--comment-only" when action == "clean": clean.CleanTitle = false; clean.CleanComment = true; break;
                case "--no-summary" when action == "write-analysis": write.WriteCommentSummary = false; break;
                case "--no-custom-tags" when action == "write-analysis": write.WriteCustomTags = false; break;
                case "--title" when action == "batch": batch.SetTitle = true; batch.Title = args[++i]; break;
                case "--artist" when action == "batch": batch.SetArtist = true; batch.Artist = args[++i]; break;
                case "--album" when action == "batch": batch.SetAlbum = true; batch.Album = args[++i]; break;
                case "--album-artist" when action == "batch": batch.SetAlbumArtist = true; batch.AlbumArtist = args[++i]; break;
                case "--year" when action == "batch": batch.SetYear = true; batch.Year = args[++i]; break;
                case "--genre" when action == "batch": batch.SetGenre = true; batch.Genre = args[++i]; break;
                case "--composer" when action == "batch": batch.SetComposer = true; batch.Composer = args[++i]; break;
                case "--comment" when action == "batch": batch.SetComment = true; batch.Comment = args[++i]; break;
                case "--disc" when action == "batch": batch.SetDisc = true; batch.Disc = args[++i]; break;
                case "--track" when action == "batch": batch.TrackMode = BatchTrackMode.Fixed; batch.TrackFixed = args[++i]; break;
                case "--track-start" when action == "batch":
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int start) || start < 1) return Error("Track start must be a positive integer.");
                    batch.TrackMode = BatchTrackMode.AutoIncrement; batch.TrackStart = start; break;
                case "--cover" when action == "batch":
                    if (batch.CoverAction != BatchCoverAction.None) return Error("Choose one cover action.");
                    batch.CoverAction = BatchCoverAction.SetFromBytes; coverPath = args[++i]; break;
                case "--remove-cover" when action == "batch":
                    if (batch.CoverAction != BatchCoverAction.None) return Error("Choose one cover action.");
                    batch.CoverAction = BatchCoverAction.Remove; break;
                case "--fetch-cover" when action == "batch":
                    if (batch.CoverAction != BatchCoverAction.None) return Error("Choose one cover action.");
                    batch.CoverAction = BatchCoverAction.FetchOnlinePerAlbum; break;
                default:
                    if (IsFlagToken(args[i])) return Error("Unknown metadata option: " + args[i]);
                    paths.Add(args[i]); break;
            }
        }
        if (paths.Count == 0) return Error("Specify a file or folder.");
        if (action == "import" && input == null) return Error("Import requires --input <text-file>.");
        if (action is "copy" or "transfer" && source == null) return Error("Copy and transfer require --source.");
        if (action == "copy" && !File.Exists(source)) return Error("The master file does not exist.");
        if (action == "transfer" && !Directory.Exists(source)) return Error("The source folder does not exist.");
        if (batch.CoverAction == BatchCoverAction.FetchOnlinePerAlbum && AudioAuditorSettings.OfflineMode) return Error("Online cover lookup is disabled in offline mode.");
        if (coverPath != null)
        {
            var cover = CoverArt.FromFile(coverPath); batch.CoverBytes = cover.Data; batch.CoverMime = cover.MimeType;
        }
        if (action == "batch")
        {
            var errors = BatchFieldEditService.Validate(batch);
            if (errors.Count > 0) return Error(string.Join(" ", errors));
            if (!batch.HasAnyChange) return Error("Choose at least one batch edit.");
        }
        var fields = new HashSet<MetadataEnrichmentField>(Enum.GetValues<MetadataEnrichmentField>().Where(f => f != MetadataEnrichmentField.FileName));
        var strip = StripFields.All;
        if (action == "write-analysis")
        {
            if (string.IsNullOrWhiteSpace(fieldsArg)) return Error("Choose --fields <analysis keys> or --fields all.");
            foreach (string value in fieldsArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var matches = AnalysisTagWriteService.Fields.Where(f => value.Equals("all", StringComparison.OrdinalIgnoreCase)
                    || f.Key.Equals(value, StringComparison.OrdinalIgnoreCase)
                    || f.Key.Replace("AUDIOAUDITOR_", "", StringComparison.Ordinal).Equals(value, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length == 0) return Error("Unknown analysis field: " + value);
                write.Fields.UnionWith(matches.Select(f => f.Key));
            }
            if (write.Fields.Count == 0 || (!write.WriteCustomTags && !write.WriteCommentSummary)) return Error("Choose fields and at least one tag type.");
            write.CreateBackups = backup;
        }
        else if (action == "strip" && fieldsArg != null)
        {
            if (!Enum.TryParse<StripFields>(fieldsArg, true, out strip) || strip == StripFields.None || (strip & ~StripFields.All) != 0)
                return Error("Choose valid strip fields: " + string.Join(", ", Enum.GetNames<StripFields>()));
        }
        else if (fieldsArg != null)
        {
            fields.Clear();
            foreach (string value in fieldsArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (value.Equals("all", StringComparison.OrdinalIgnoreCase)) { fields.UnionWith(Enum.GetValues<MetadataEnrichmentField>().Where(f => f != MetadataEnrichmentField.FileName)); continue; }
                if (!Enum.TryParse<MetadataEnrichmentField>(value, true, out var field) || !Enum.IsDefined(field)) return Error("Unknown metadata field: " + value);
                fields.Add(field);
            }
            if (fields.Count == 0) return Error("Choose at least one metadata field.");
        }
        var files = CollectFiles(paths, recursive, out bool incomplete, out _, allowArchives: false);
        if (files.Count == 0) return NoWritableAudio(paths, incomplete);
        if (files.Any(p => IsExtractedScanPath(p) || !File.Exists(p))) return Error("Use original audio files, not archive entries or virtual CUE tracks, for metadata changes.");
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += cancel;
        using var stdout = json ? CheckedStdout.Open() : null;
        var errorsFound = new List<string>();
        var preview = new List<object>();
        object? result = null;
        void Finish(bool cancelled = false)
        {
            if (json) stdout!.WriteLine(JsonSerializer.Serialize(new { operation = action, dryRun, cancelled, preview, result, errors = errorsFound },
                new JsonSerializerOptions { IncludeFields = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            else foreach (string error in errorsFound) Console.Error.WriteLine(error);
        }
        try
        {
            List<AudioFileInfo> rows;
            if (action == "write-analysis")
            {
                // Turn on only the measurements the chosen fields need. Forcing all of them on (and
                // silence detection, which no field writes) made a one-field write pay for every check.
                bool Wants(string key) => write.Fields.Contains("AUDIOAUDITOR_" + key);
                var defaults = CreateAnalysisSettingsSnapshot();
                var settings = defaults with
                {
                    EnableLufs = defaults.EnableLufs || Wants("LUFS"),
                    EnableTruePeak = defaults.EnableTruePeak || Wants("TRUE_PEAK"),
                    EnableDynamicRange = defaults.EnableDynamicRange || Wants("DYNAMIC_RANGE"),
                    EnableBpmDetection = defaults.EnableBpmDetection || Wants("BPM"),
                    EnableClippingDetection = defaults.EnableClippingDetection || Wants("CLIPPING"),
                    EnableMqaDetection = defaults.EnableMqaDetection || Wants("MQA"),
                    // Stereo correlation is measured by the fake-stereo check.
                    EnableFakeStereoDetection = defaults.EnableFakeStereoDetection || Wants("FAKE_STEREO") || Wants("STEREO_CORRELATION")
                };
                // Files are independent: analyze them side by side, as a scan does, and keep input order.
                int workers = Math.Max(1, Environment.ProcessorCount / 2);
                var analyzed = new AudioFileInfo?[files.Count];
                var stamps = new AudioFileStamp[files.Count];
                var requested = AnalysisTagWriteService.Fields.Where(field => write.Fields.Contains(field.Key)).ToArray();
                // Only measurements fully represented by a scan snapshot can be reused.
                bool reuse = _cliCacheEnabled && requested.Length == write.Fields.Count && requested.All(field =>
                    field.Key is "AUDIOAUDITOR_ACTUAL_BITRATE" or "AUDIOAUDITOR_STATED_BITRATE" or "AUDIOAUDITOR_SAMPLE_RATE"
                        or "AUDIOAUDITOR_BIT_DEPTH" or "AUDIOAUDITOR_FREQ_CUTOFF" or "AUDIOAUDITOR_LUFS"
                        or "AUDIOAUDITOR_TRUE_PEAK" or "AUDIOAUDITOR_DYNAMIC_RANGE" or "AUDIOAUDITOR_STEREO_CORRELATION");
                string fingerprint = settings.CacheFingerprint;
                if (reuse) LoadCliCache();
                Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = cts.Token }, i =>
                {
                    try
                    {
                        if (AudioFileStamp.Capture(files[i]) is not { } source) return;
                        stamps[i] = source;
                        if (reuse && ScanCacheService.TryGet(files[i], source.Length, source.LastWriteUtc, fingerprint, out var hit)
                            && hit != null && PathComparer.Equals(hit.FilePath, files[i]) && string.IsNullOrEmpty(hit.ErrorMessage)
                            && requested.All(field => !string.IsNullOrWhiteSpace(field.Extract(hit))) && source.IsCurrent())
                        {
                            analyzed[i] = hit;
                            return;
                        }
                        var row = AnalyzeFileWithTimeout(files[i], settings, cts.Token, out bool completed, workers);
                        if (completed && string.IsNullOrEmpty(row.ErrorMessage) && source.IsCurrent()) analyzed[i] = row;
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
                });
                cts.Token.ThrowIfCancellationRequested();
                rows = new();
                var sources = new Dictionary<string, AudioFileStamp>(PathComparer);
                write.Sources = sources;
                write.InvalidateCache = reuse;
                for (int i = 0; i < files.Count; i++)
                {
                    if (analyzed[i] is { } row) { rows.Add(row); sources[row.FilePath] = stamps[i]; }
                    else errorsFound.Add(Path.GetFileName(files[i]) + ": analysis did not complete.");
                }
            }
            else rows = ReadMetadataRows(files, errorsFound, cts.Token);
            var pasted = new PastedMetadataResult();
            if (action == "import")
            {
                if (new FileInfo(input!).Length > 64L * 1024 * 1024) return Error("The metadata text file exceeds 64 MiB.");
                // A folder is listed in whatever order the disk returns; "first line, first file" needs track order.
                if (paths.Any(Directory.Exists))
                    rows = rows.OrderBy(r => System.Text.RegularExpressions.Regex.Replace(r.FilePath, @"\d+", m => m.Value.PadLeft(12, '0')), PathComparer).ToList();
                pasted = PastedMetadataService.Parse(rows, await File.ReadAllTextAsync(input!, cts.Token), match: match);
                if (!json) Console.WriteLine(pasted.Summary);
            }
            else if (action == "copy")
            {
                var master = ReadMetadataRows(new[] { Path.GetFullPath(source!) }, errorsFound, cts.Token).SingleOrDefault();
                if (master == null) { Finish(); return 2; }
                pasted = PastedMetadataService.BuildCopyFromMasterChanges(master, rows);
                if (fields.Contains(MetadataEnrichmentField.CoverArt) && master.HasAlbumCover)
                    pasted.CoverPairs.AddRange(rows.Where(r => !PathComparer.Equals(r.FilePath, master.FilePath)).Select(r => (master.FilePath, r.FilePath)));
            }
            else if (action == "transfer")
            {
                var sources = CollectFiles(new List<string> { source! }, recursive, out bool sourceIncomplete);
                incomplete |= sourceIncomplete;
                pasted = MetadataTransferService.MatchFolder(PastedMetadataService.ReadSourceTagSets(sources), rows, fields, PathComparer, cts.Token);
            }
            if (action is "import" or "copy" or "transfer")
            {
                MetadataTransferService.ReadDestinationValues(pasted, cts.Token);
                errorsFound.AddRange(pasted.Errors);
            }
            pasted.Changes.RemoveAll(c => !fields.Contains(c.Field));
            if (!fields.Contains(MetadataEnrichmentField.CoverArt)) pasted.CoverPairs.Clear();
            foreach (var change in pasted.Changes) change.IsSelected = !change.RequiresMatchReview;
            if (pasted.Changes.Any(c => c.RequiresMatchReview))
                errorsFound.Add("Uncertain metadata matches were left untouched. Review source and destination tracks before transferring them."
                    + (action == "import" ? " Use --match number or --match order if the listed matches are right." : ""));
            if (action == "import" && pasted.MatchedFiles == 0) errorsFound.Add("No file matched the text. Nothing was changed.");
            var junk = action == "clean" ? SourceJunkCleaner.BuildPreview(rows, clean) : null;
            if (junk != null) preview.AddRange(junk.Select(c => (object)new { path = c.File.FilePath, field = c.Field, before = c.OldValue, after = c.NewValue }));
            else if (action is "import" or "copy" or "transfer")
            {
                preview.AddRange(pasted.Changes.Select(c => (object)new { path = c.FilePath, field = c.Field.ToString(), before = c.OldValue, after = c.NewValue,
                    selected = c.IsSelected, source = c.SourceFilePath, confidence = c.Confidence, requiresReview = c.RequiresMatchReview }));
                preview.AddRange(pasted.CoverPairs.Select(p => (object)new { path = p.TargetPath, field = "CoverArt", source = p.SourcePath }));
            }
            else if (action == "write-analysis") preview.AddRange(rows.Select(r => (object)new { path = r.FilePath, fields = write.Fields.ToArray(), customTags = write.WriteCustomTags, summary = write.WriteCommentSummary }));
            else if (action == "strip") preview.AddRange(rows.Select(r => (object)new { path = r.FilePath, fields = strip.ToString() }));
            else preview.AddRange(rows.Select(r => (object)new { path = r.FilePath, edits = batch }));
            if (!json) foreach (string line in PreviewLines(rows, pasted, junk, batch, write, strip, action)) Console.WriteLine(line);
            if (dryRun || preview.Count == 0) { Finish(); return incomplete || errorsFound.Count > 0 ? 2 : 0; }
            if (!yes)
            {
                if (Console.IsInputRedirected) return Error("Use --dry-run to preview or --yes to apply changes with redirected input.");
                Console.Error.Write("Apply these metadata changes? [y/N] ");
                if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase)) { Finish(true); return 130; }
            }
            if (action == "strip")
            {
                int changed = 0;
                foreach (var row in rows)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    try
                    {
                        MetadataStripService.Strip(row.FilePath, strip, backup, cts.Token);
                        changed++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TagLib.CorruptFileException or TagLib.UnsupportedFormatException)
                    { errorsFound.Add(row.FileName + ": " + ex.Message); }
                }
                result = new { filesChanged = changed };
            }
            else if (action == "clean")
            {
                var summary = await SourceJunkCleaner.ApplyAsync(rows, clean, backup, ct: cts.Token);
                errorsFound.AddRange(summary.Errors); result = summary;
            }
            else if (action == "batch")
            {
                var summary = await new BatchFieldEditService().ApplyAsync(rows, batch, backup, ct: cts.Token);
                errorsFound.AddRange(summary.Errors); result = summary;
            }
            else if (action == "write-analysis")
            {
                var summary = await new AnalysisTagWriteService().ApplyAsync(rows, write, ct: cts.Token);
                if (write.InvalidateCache && summary.FilesChanged > 0) SaveCliCache();
                errorsFound.AddRange(summary.Errors); result = summary;
            }
            else
            {
                var summary = await new MetadataEnrichmentService().ApplyAsync(pasted.Changes.Where(c => c.Field != MetadataEnrichmentField.FileName
                    && (c.Field != MetadataEnrichmentField.CoverArt || pasted.CoverPairs.Count == 0)), backup, cts.Token);
                errorsFound.AddRange(summary.Errors);
                var covers = await PastedMetadataService.CopyCoverPairsAsync(pasted.CoverPairs, backup, cts.Token);
                if (covers.Failed > 0) errorsFound.Add($"Could not copy covers for {covers.Failed:N0} {Noun(covers.Failed, "file")}.");
                var renames = pasted.Changes.Where(c => c.IsSelected && c.Field == MetadataEnrichmentField.FileName)
                    .Select(c => (file: rows.First(r => PathComparer.Equals(r.FilePath, c.FilePath)), newName: c.NewValue))
                    .Where(p => !p.file.FileName.Equals(p.newName, StringComparison.Ordinal)).ToArray();
                int renamed = await PastedMetadataService.ApplyRenamesAsync(renames, cts.Token);
                if (renamed != renames.Length) errorsFound.Add($"Could not rename {renames.Length - renamed:N0} {Noun(renames.Length - renamed, "file")}.");
                result = new { tags = summary, covers = new { covers.Copied, covers.Failed }, renamed };
            }
            Finish();
            if (!json) Console.WriteLine("Metadata changes finished.");
            return incomplete || errorsFound.Count > 0 ? 2 : 0;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { Finish(true); Console.Error.WriteLine("Cancelled. Completed changes were kept."); return 130; }
        finally { Console.CancelKeyPress -= cancel; }
    }

    /// <summary>One line per planned edit, as file: field: before -> after.</summary>
    static IEnumerable<string> PreviewLines(List<AudioFileInfo> rows, PastedMetadataResult pasted, IReadOnlyList<JunkCleanChange>? junk,
        BatchFieldEditOptions batch, AnalysisTagWriteOptions write, StripFields strip, string action)
    {
        static string Line(string path, string field, string? before, string? after, string note = "") => TerminalFrame.HumanText(
            $"{Path.GetFileName(path)}: {field}: {(string.IsNullOrEmpty(before) ? "(empty)" : before)} -> {(string.IsNullOrEmpty(after) ? "(empty)" : after)}{note}");
        if (junk != null) return junk.Select(c => Line(c.File.FilePath, c.Field.ToString()!, c.OldValue, c.NewValue));
        if (action is "import" or "copy" or "transfer")
            return pasted.Changes.Select(c => Line(c.FilePath, c.Field.ToString(), c.OldValue, c.NewValue, c.IsSelected ? "" : "  (check first; not applied)"))
                .Concat(pasted.CoverPairs.Select(p => TerminalFrame.HumanText($"{Path.GetFileName(p.TargetPath)}: CoverArt: from {Path.GetFileName(p.SourcePath)}")));
        if (action == "write-analysis") return rows.Select(r => TerminalFrame.HumanText($"{r.FileName}: write {string.Join(", ", write.Fields.Order(StringComparer.Ordinal))}"));
        if (action == "strip") return rows.Select(r => TerminalFrame.HumanText($"{r.FileName}: remove {strip}"));
        return rows.SelectMany((r, i) => BatchLines(r, i));

        IEnumerable<string> BatchLines(AudioFileInfo row, int index)
        {
            var now = MetadataEditService.Read(row.FilePath);
            string track = batch.TrackMode == BatchTrackMode.AutoIncrement ? (batch.TrackStart + index).ToString(CultureInfo.InvariantCulture) : batch.TrackFixed;
            foreach (var (change, field, before, after) in new[]
            {
                (batch.SetTitle, "Title", now.Title, batch.Title), (batch.SetArtist, "Artist", now.Artist, batch.Artist),
                (batch.SetAlbum, "Album", now.Album, batch.Album), (batch.SetAlbumArtist, "Album artist", now.AlbumArtist, batch.AlbumArtist),
                (batch.SetYear, "Year", now.Year, batch.Year), (batch.SetGenre, "Genre", now.Genre, batch.Genre),
                (batch.SetComposer, "Composer", now.Composer, batch.Composer), (batch.SetComment, "Comment", now.Comment, batch.Comment),
                (batch.SetDisc, "Disc", now.DiscNumber, batch.Disc), (batch.TrackMode != BatchTrackMode.None, "Track", now.TrackNumber, track)
            })
                if (change) yield return Line(row.FilePath, field, before, after);
            if (batch.CoverAction != BatchCoverAction.None)
                yield return TerminalFrame.HumanText($"{row.FileName}: Cover: " + batch.CoverAction switch
                {
                    BatchCoverAction.Remove => "remove", BatchCoverAction.SetFromBytes => "replace", _ => "look up online"
                });
        }
    }

    static List<AudioFileInfo> ReadMetadataRows(IEnumerable<string> paths, List<string> errors, CancellationToken cancellationToken)
    {
        var rows = new List<AudioFileInfo>();
        foreach (string path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var file = TagLib.File.Create(path);
                var tag = TagFields.Of(file);
                rows.Add(new AudioFileInfo
                {
                    FilePath = Path.GetFullPath(path), FileName = Path.GetFileName(path), FolderPath = Path.GetDirectoryName(Path.GetFullPath(path))!,
                    Title = tag.Title ?? "", Artist = TagFields.Artist(tag), Album = tag.Album ?? "",
                    TrackNumber = (int)tag.Track, DurationSeconds = file.Properties.Duration.TotalSeconds, HasAlbumCover = tag.Pictures.Length > 0
                });
            }
            catch (Exception ex) when (ex is IOException or TagLib.CorruptFileException or TagLib.UnsupportedFormatException or UnauthorizedAccessException)
            { errors.Add(Path.GetFileName(path) + ": " + ex.Message); }
        }
        return rows;
    }
}
