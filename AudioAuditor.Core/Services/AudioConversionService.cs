using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

public enum AudioConversionFormat
{
    Mp3,
    Flac,
    Wav,
    Aac,
    Ogg,
    Opus,
    Wma,
    Aiff
}

public sealed class AudioConversionOptions
{
    public AudioConversionFormat TargetFormat { get; set; } = AudioConversionFormat.Mp3;

    /// <summary>MP3 VBR quality for libmp3lame: 0 (best) … 9 (smallest). 2 ≈ ~190 kbps.</summary>
    public int Mp3Quality { get; set; } = 2;

    /// <summary>Vorbis quality for libvorbis: 0 … 10.</summary>
    public int OggQuality { get; set; } = 6;

    /// <summary>Target bitrate (kbps) for the lossy CBR-ish codecs (AAC, Opus, WMA).</summary>
    public int BitrateKbps { get; set; } = 256;

    /// <summary>Output folder; empty means "same folder as each source file".</summary>
    public string OutputFolder { get; set; } = "";

    public bool KeepMetadata { get; set; } = true;
    public bool Overwrite { get; set; }
    public bool DeleteOriginal { get; set; }

    public int MaxConcurrency { get; set; } = 2;
    public int? TrueHdTrackIndex { get; set; }
    /// <summary>
    /// Runs FFmpeg's HDCD decoder on 16-bit sources. Lossless targets are written as 24-bit, since
    /// the restored peaks and low-level gain do not fit back into 16 bits. Audio without HDCD codes
    /// passes through unchanged.
    /// </summary>
    public bool DecodeHdcd { get; set; }
    public int? TrueHdPresentation { get; set; }

    public string Extension => TargetFormat switch
    {
        AudioConversionFormat.Mp3 => "mp3",
        AudioConversionFormat.Flac => "flac",
        AudioConversionFormat.Wav => "wav",
        AudioConversionFormat.Aac => "m4a",
        AudioConversionFormat.Ogg => "ogg",
        AudioConversionFormat.Opus => "opus",
        AudioConversionFormat.Wma => "wma",
        AudioConversionFormat.Aiff => "aiff",
        _ => "mp3"
    };
}

public sealed class AudioConversionResult
{
    public List<AudioConversionFileResult> FileResults { get; } = new();
    public int Converted { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public List<string> Errors { get; } = new();
    public List<string> OutputPaths { get; } = new();
}

/// <summary>
/// Converts audio files between formats by invoking a bundled (or system) <c>ffmpeg</c> as a
/// separate process. Metadata and embedded cover art are
/// carried over with <c>-map_metadata</c> and stream copying where the target container supports it.
/// </summary>
public sealed class AudioConversionService
{
    public const string OriginalKeptOutcome = "converted-original-kept";

    public event Action<AudioConversionFileResult>? FileCompleted;

    /// <summary>Resolves a batch without writing, including collisions with other input files.</summary>
    public static IReadOnlyList<AudioConversionFileResult> BuildPreview(IReadOnlyList<AudioFileInfo> files, AudioConversionOptions options)
        => BuildPreview(files, options, Array.Empty<string>());

    /// <summary>Keeps inputs excluded during preparation protected from conversion outputs.</summary>
    public static IReadOnlyList<AudioConversionFileResult> BuildPreview(IReadOnlyList<AudioFileInfo> files,
        AudioConversionOptions options, IEnumerable<string> protectedInputs)
    {
        var inputs = new HashSet<string>(PathComparer);
        foreach (string path in files.Select(file => file.FilePath).Concat(protectedInputs))
        {
            try { inputs.Add(Path.GetFullPath(path)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { }
        }
        var claimed = new HashSet<string>(PathComparer);
        var preview = new List<AudioConversionFileResult>();
        foreach (var file in files)
        {
            try
            {
                string source = Path.GetFullPath(file.FilePath), target = ResolveTargetPath(file, options);
                var row = !File.Exists(source) ? new AudioConversionFileResult(source, target, "failed", "Source not found.")
                    : PathComparer.Equals(source, target) ? new(source, target, "skipped", "Source and destination are the same file.")
                    : inputs.Contains(target) ? new(source, target, "conflict", "Destination is another input file.")
                    : !claimed.Add(target) ? new(source, target, "conflict", "Another input targets this destination.")
                    : File.Exists(target) && !options.Overwrite ? new(source, target, "skipped", "Destination already exists.")
                    : new(source, target, "ready", null);
                preview.Add(row);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { preview.Add(new(file.FilePath, null, "failed", e.Message)); }
        }
        return preview;
    }
    internal Action<Process>? ProcessStarted { get; set; }
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static string? _cachedFfmpegPath;
    private static volatile bool _searched;
    private static readonly object _searchLock = new();

    /// <summary>
    /// Locates ffmpeg: bundled beside the app first, then on PATH. Null if unavailable.
    ///
    /// The result is published only once the search has finished. Setting the "searched" flag up
    /// front instead let a concurrent caller read back a null path while the first thread was still
    /// probing — invisible while only the Convert button called this, but analysis now asks on every
    /// worker thread, and a lost race there silently downgrades a file to "no decoder".
    /// </summary>
    public static string? FindFfmpeg()
    {
        if (_searched) return _cachedFfmpegPath;

        lock (_searchLock)
        {
            if (_searched) return _cachedFfmpegPath;
            _cachedFfmpegPath = Locate();
            _searched = true;
            return _cachedFfmpegPath;
        }
    }

    private static string? Locate()
    {
        string? selected = FfmpegToolService.SelectedExecutable;
        if (selected != null && File.Exists(selected) && CanRun(selected)) return selected;
        string? managed = FfmpegToolService.GetManagedExecutable();
        if (managed != null && CanRun(managed)) return managed;
        string exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var candidates = new List<string>();
        foreach (var baseDir in AppPaths.SidecarSearchDirectories)
        {
            candidates.Add(Path.Combine(baseDir, exe));
            candidates.Add(Path.Combine(baseDir, "ffmpeg", exe));
            candidates.Add(Path.Combine(baseDir, "third-party", "ffmpeg", exe));
        }

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate)) return candidate;
        }

        // Fall back to PATH — verify it actually runs.
        string? pathExecutable = ExternalToolPath.FindOnPath(exe);
        return pathExecutable != null && CanRun(pathExecutable) ? pathExecutable : null;
    }

    public static bool IsAvailable => FindFfmpeg() != null;

    /// <summary>
    /// The folder a user should drop ffmpeg.exe into. Anchored to the executable rather than to
    /// <see cref="AppContext.BaseDirectory"/>: in the single-file build the latter is a temp
    /// extraction folder that is wiped, so a binary placed there would vanish.
    /// </summary>
    public static string BundledFfmpegFolder =>
        Path.Combine(AppPaths.ExecutableDirectory, "third-party", "ffmpeg");

    /// <summary>Where to get a build (pick an LGPL one — see third-party/ffmpeg/README.txt).</summary>
    public const string DownloadPageUrl = "https://ffmpeg.org/download.html";

    /// <summary>
    /// Clears the cached lookup so a user who just installed ffmpeg (or dropped the binary into
    /// <see cref="BundledFfmpegFolder"/>) is picked up without restarting the app.
    /// </summary>
    public static void ResetCache()
    {
        lock (_searchLock)
        {
            _searched = false;
            _cachedFfmpegPath = null;
        }
    }

    private static bool CanRun(string fileName)
    {
        try
        {
            string version = Task.Run(() => ExternalMediaTool.RunAsync(fileName, new[] { "-version" },
                TimeSpan.FromSeconds(4), CancellationToken.None)).GetAwaiter().GetResult();
            return version.StartsWith("ffmpeg version ", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public async Task<AudioConversionResult> ConvertAsync(
        IReadOnlyList<AudioFileInfo> files,
        AudioConversionOptions options,
        IProgress<(int done, int total, string fileName)>? progress = null,
        CancellationToken ct = default)
    {
        var result = new AudioConversionResult();
        var preview = BuildPreview(files, options);
        string? ffmpeg = FindFfmpeg();
        if (ffmpeg == null && options.TargetFormat != AudioConversionFormat.Wav)
        {
            result.Errors.Add("ffmpeg was not found. Bundle ffmpeg.exe with the app or install it on your PATH.");
            return result;
        }

        int done = 0;
        using var gate = new SemaphoreSlim(Math.Max(1, options.MaxConcurrency));
        var sync = new object();
        async Task ProcessAsync(AudioFileInfo file, AudioConversionFileResult planned)
        {
            await gate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                AudioConversionFileResult completed;
                if (planned.Outcome == "ready")
                    completed = await ConvertOneAsync(ffmpeg, file, planned, options, result, sync, ct);
                else
                {
                    completed = planned;
                    lock (sync)
                    {
                        if (planned.Outcome == "skipped") result.Skipped++;
                        else
                        {
                            result.Failed++;
                            result.Errors.Add($"{file.FileName}: {planned.Error}");
                        }
                    }
                }
                lock (sync) result.FileResults.Add(completed);
                FileCompleted?.Invoke(completed);
            }
            catch (OperationCanceledException)
            {
                var cancelled = new AudioConversionFileResult(file.FilePath, null, "cancelled", "Conversion cancelled.");
                lock (sync) result.FileResults.Add(cancelled);
                FileCompleted?.Invoke(cancelled);
                throw;
            }
            finally
            {
                int n = Interlocked.Increment(ref done);
                progress?.Report((n, files.Count, file.FileName));
                gate.Release();
            }
        }

        await Task.WhenAll(files.Select((file, index) => ProcessAsync(file, preview[index])));
        return result;
    }

    private static AudioConversionFileResult CompleteConversion(string source, string target,
        bool deleteOriginal, AudioConversionResult result, object sync, AudioFileStamp sourceStamp, string? lostTags)
    {
        lock (sync) { result.Converted++; result.OutputPaths.Add(target); }
        if (deleteOriginal && lostTags != null) return new(source, target, OriginalKeptOutcome, lostTags);
        if (deleteOriginal && !sourceStamp.IsCurrent())
            return new(source, target, "source-changed", "The source recording changed during conversion. The original and converted output were kept.");
        if (deleteOriginal)
        {
            try { File.Delete(source); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new(source, target, OriginalKeptOutcome, $"Could not delete the original: {ex.Message}");
            }
        }
        return new(source, target, "converted", null);
    }

    /// <summary>
    /// Says why deleting <paramref name="source"/> would lose tags, or returns null when the converted
    /// file holds everything the source had. Tags that cannot be read count as a reason to keep it.
    /// </summary>
    private static async Task<string?> DescribeLostTagsAsync(string source, string converted, CancellationToken ct)
    {
        try
        {
            // FFmpeg stores some fields where TagLib does not look, such as an MP3 comment or the artist
            // in a WAV file, so a field only counts as lost when neither reader finds it.
            var probed = await ProbeTagsAsync(converted, ct).ConfigureAwait(false);
            using var before = TagLib.File.Create(source, TagLib.ReadStyle.None);
            using var after = TagLib.File.Create(converted, TagLib.ReadStyle.None);
            TagLib.Tag a = TagFields.Of(before), b = TagFields.Of(after);
            var lost = new List<string>();

            static string Flat(string? value) => string.Join(' ', (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            static bool Holds(string? value, string expected) => Flat(value).Contains(expected, StringComparison.OrdinalIgnoreCase);
            void Text(string name, string[] was, string[] now, params string[] keys)
            {
                string joined = string.Join(';', now);
                if (was.Select(Flat).Any(value => value.Length > 0 && !Holds(joined, value)
                    && !probed.Any(tag => keys.Contains(tag.Key) && Holds(tag.Value, value)))) lost.Add(name);
            }
            void Number(string name, uint was, uint now, params string[] keys)
            {
                if (was != 0 && was != now && !probed.Any(tag => keys.Contains(tag.Key)
                    && uint.TryParse(string.Concat(tag.Value.TakeWhile(char.IsAsciiDigit)), out uint value) && value == was)) lost.Add(name);
            }
            static string[] One(string? value) => new[] { value ?? "" };

            Text("title", One(a.Title), One(b.Title), "title");
            Text("artist", a.Performers, b.Performers, "artist");
            Text("album", One(a.Album), One(b.Album), "album");
            Text("album artist", a.AlbumArtists, b.AlbumArtists, "album_artist");
            Number("year", a.Year, b.Year, "date", "year");
            Number("track number", a.Track, b.Track, "track");
            Number("disc number", a.Disc, b.Disc, "disc");
            Text("genre", a.Genres, b.Genres, "genre");
            Text("composer", a.Composers, b.Composers, "composer");
            Text("comment", One(a.Comment), One(b.Comment), "comment", "description");
            Text("lyrics", One(a.Lyrics), One(b.Lyrics), "lyrics", "unsyncedlyrics");
            Text("ISRC", One(a.ISRC), One(b.ISRC), "isrc", "tsrc");
            if (double.IsFinite(a.ReplayGainTrackGain) && !double.IsFinite(b.ReplayGainTrackGain) && !probed.ContainsKey("replaygain_track_gain")
                || double.IsFinite(a.ReplayGainAlbumGain) && !double.IsFinite(b.ReplayGainAlbumGain) && !probed.ContainsKey("replaygain_album_gain"))
                lost.Add("ReplayGain");
            if (a.Pictures.Length > 0 && b.Pictures.Length == 0) lost.Add("cover art");

            return lost.Count == 0 ? null : "The original was kept because the new file is missing: " + string.Join(", ", lost) + ".";
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return "The original was kept because its tags could not be compared with the new file.";
        }
    }

    /// <summary>
    /// The tags FFprobe reports for a file and its streams, by lower-case name. Empty when FFprobe is
    /// missing or cannot read the file: the caller then finds fewer tags and keeps the original.
    /// </summary>
    private static async Task<Dictionary<string, string>> ProbeTagsAsync(string path, CancellationToken ct)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        if (TrueHdAudio.FindProbe() is not { } probe) return tags;
        string json;
        try
        {
            json = await ExternalMediaTool.RunAsync(probe, new[] { "-v", "error", "-show_entries",
                "format_tags:stream_tags", "-of", "json", path }, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { return tags; }
        using var document = System.Text.Json.JsonDocument.Parse(json);
        void Read(System.Text.Json.JsonElement owner)
        {
            if (!owner.TryGetProperty("tags", out var values)) return;
            foreach (var tag in values.EnumerateObject()) tags.TryAdd(tag.Name.ToLowerInvariant(), tag.Value.ToString());
        }
        if (document.RootElement.TryGetProperty("format", out var format)) Read(format);
        if (document.RootElement.TryGetProperty("streams", out var streams))
            foreach (var stream in streams.EnumerateArray()) Read(stream);
        return tags;
    }

    private async Task<AudioConversionFileResult> ConvertOneAsync(
        string? ffmpeg,
        AudioFileInfo file,
        AudioConversionFileResult planned,
        AudioConversionOptions options,
        AudioConversionResult result,
        object sync,
        CancellationToken ct)
    {
        string source = planned.SourcePath;
        string target = planned.OutputPath!;
        var sourceStamp = AudioFileStamp.Capture(source);
        if (sourceStamp == null)
        {
            lock (sync) { result.Failed++; result.Errors.Add($"{file.FileName}: source not found"); }
            return new(source, null, "failed", "Source not found.");
        }
        void EnsureSourceUnchanged()
        {
            if (!sourceStamp.Value.IsCurrent())
                throw new IOException("The source recording changed during conversion. The original was kept.");
        }

        string sourceDir = Path.GetDirectoryName(source) ?? "";
        string outDir = string.IsNullOrWhiteSpace(options.OutputFolder) ? sourceDir : options.OutputFolder;

        // Don't let the target collide with the source (e.g. converting mp3 → mp3 in place).
        if (PathComparer.Equals(target, source))
        {
            lock (sync) { result.Skipped++; }
            return new(source, target, "skipped", "Source and destination are the same file.");
        }

        if (File.Exists(target) && !options.Overwrite)
        {
            lock (sync) { result.Skipped++; }
            return new(source, target, "skipped", "Destination already exists.");
        }

        // ffmpeg writes to a sibling temp file that only replaces the target once it succeeded.
        // Writing straight to the target meant a failed conversion with Overwrite on deleted the
        // previous, good output along with the partial one.
        string partial = PartialPath(target);
        string? decodedInput = null;
        bool compareTags = options.DeleteOriginal && options.KeepMetadata && !TrueHdAudio.IsRaw(source);
        try
        {
            using var mutation = AudioFileMutationGuard.AcquireWrite(options.DeleteOriginal
                ? new[] { source, target } : new[] { target });
            if (!string.IsNullOrWhiteSpace(outDir)) Directory.CreateDirectory(outDir);

            using var trueHdScope = TrueHdAudio.BeginScope(options.TrueHdTrackIndex, options.TrueHdPresentation);
            if (TrueHdAudio.TryOpen(source, out var trueHd, ct) && trueHd != null)
            {
                using (trueHd)
                {
                    if (!trueHd.Report.CanConvert) throw new InvalidDataException("TrueHD conversion is unavailable because decoding was incomplete or lossless verification failed. The original is unchanged.");
                    if (options.DeleteOriginal && !TrueHdAudio.IsRaw(source))
                        throw new InvalidOperationException("Keep the original container when extracting TrueHD audio. Other tracks, video or attachments are not part of the converted audio file.");
                    if (options.TargetFormat == AudioConversionFormat.Wav)
                    {
                        await PcmWaveWriter.WriteAsync(trueHd, partial, ct, options.KeepMetadata ? source : null).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        string? lost = compareTags ? await DescribeLostTagsAsync(source, partial, ct).ConfigureAwait(false) : null;
                        EnsureSourceUnchanged();
                        File.Move(partial, target, overwrite: options.Overwrite);
                        return CompleteConversion(source, target, options.DeleteOriginal, result, sync, sourceStamp.Value, lost);
                    }
                    if (ffmpeg == null) throw new IOException("Enable extended formats to convert to this format.");
                    if (trueHd.Report.Channels > 8 || (options.TargetFormat == AudioConversionFormat.Mp3 && trueHd.Report.Channels > 2))
                        throw new NotSupportedException("Select a compatible TrueHD presentation for this output format, or convert to WAV to retain every decoded channel.");
                    decodedInput = Path.Combine(Path.GetTempPath(), "audioauditor-truehd-" + Guid.NewGuid().ToString("N") + ".wav");
                    await PcmWaveWriter.WriteAsync(trueHd, decodedInput, ct).ConfigureAwait(false);
                }
            }
            if (ffmpeg == null) throw new IOException("Enable extended formats to convert this audio file.");

            // Only the first audio stream is converted, so deleting the source is safe only when that
            // stream (plus cover art) is all it holds. Unknown contents keep the original.
            bool floatSource = false;
            int sourceBits = decodedInput == null ? file.BitsPerSample : 24;
            if (decodedInput == null && (options.DeleteOriginal
                || options.TargetFormat is AudioConversionFormat.Wav or AudioConversionFormat.Aiff))
            {
                var streams = await ProbeStreamsAsync(source, ct).ConfigureAwait(false);
                if (options.DeleteOriginal)
                {
                    if (streams == null)
                        throw new InvalidOperationException("The original was kept because its tracks could not be inspected. Install FFprobe beside FFmpeg to delete originals after conversion.");
                    if (streams.Count(s => s.Type == "audio") != 1 || streams.Any(s => s.Type != "audio" && !(s.Type == "video" && s.AttachedPicture)))
                        throw new InvalidOperationException("Keep the original when converting a file with several tracks. Only the first audio track is converted; other audio, video, subtitle or attachment tracks are not part of the converted file. The original is unchanged.");
                }
                // Integer PCM clips float sources whose peaks exceed full scale.
                string codec = streams?.FirstOrDefault(s => s.Type == "audio").Codec ?? "";
                floatSource = codec.StartsWith("pcm_f", StringComparison.Ordinal);
                if (codec.StartsWith("pcm_f64", StringComparison.Ordinal)) sourceBits = 64;
            }

            var args = BuildArgs(decodedInput ?? source, partial, options, sourceBits, floatSource,
                oggSource: decodedInput == null && IsOgg(source));
            if (decodedInput == null && Path.GetExtension(source).ToLowerInvariant() is ".mkv" or ".m2ts" or ".mts" or ".ts")
            {
                int cover = args.IndexOf("0:v:0?");
                if (cover >= 0)
                {
                    int? picture = await TrueHdAudio.GetAttachedPictureIndexAsync(source, ct).ConfigureAwait(false);
                    if (picture is int index) args[cover] = "0:" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    else args.RemoveRange(cover - 1, 4);
                }
            }
            if (decodedInput != null && options.KeepMetadata && !TrueHdAudio.IsRaw(source))
            {
                int input = args.IndexOf("-i");
                args.InsertRange(input + 2, new[] { "-i", source });
                int metadata = args.IndexOf("-map_metadata");
                if (metadata >= 0) args[metadata + 1] = "1";
                int cover = args.IndexOf("0:v:0?");
                if (cover >= 0)
                {
                    int? picture = await TrueHdAudio.GetAttachedPictureIndexAsync(source, ct).ConfigureAwait(false);
                    if (picture is int index) args[cover] = "1:" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    else args.RemoveRange(cover - 1, 4);
                }
            }
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);

            using var process = new Process { StartInfo = psi };
            process.Start();
            // Abandoning the waits on cancel left ffmpeg running and writing after the Batch Editor
            // closed; kill it so cancelling actually stops the work.
            using var killOnCancel = ct.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            });
            ProcessStarted?.Invoke(process);
            // Drain both pipes concurrently. Reading only one risks the other's buffer filling up
            // and blocking ffmpeg forever, which would hang the whole conversion.
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            try
            {
                await Task.WhenAll(stderrTask, stdoutTask);
                await process.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                // The kill above has been issued; give the process a moment to release the file.
                try { process.WaitForExit(5000); } catch { }
                throw;
            }
            string stderr = await stderrTask;
            ct.ThrowIfCancellationRequested();

            if (process.ExitCode == 0 && File.Exists(partial))
            {
                if (options.TargetFormat == AudioConversionFormat.Wav && options.KeepMetadata) AddWavTags(source, partial);
                string? lost = compareTags ? await DescribeLostTagsAsync(source, partial, ct).ConfigureAwait(false) : null;
                EnsureSourceUnchanged();
                File.Move(partial, target, overwrite: options.Overwrite);
                return CompleteConversion(source, target, options.DeleteOriginal, result, sync, sourceStamp.Value, lost);
            }
            else
            {
                lock (sync) { result.Failed++; result.Errors.Add($"{file.FileName}: {FailureReason(stderr)}"); }
                return new(source, target, "failed", FailureReason(stderr));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            lock (sync) { result.Failed++; result.Errors.Add($"{file.FileName}: {ex.Message}"); }
            return new(source, target, "failed", ex.Message);
        }
        finally
        {
            if (decodedInput != null) { try { File.Delete(decodedInput); } catch (IOException) { } }
            try { if (File.Exists(partial)) File.Delete(partial); } catch { }
        }
    }

    /// <summary>
    /// Where ffmpeg writes before the result replaces <paramref name="target"/>. Keeps the real
    /// extension last so ffmpeg still picks the muxer from it.
    /// </summary>
    internal static string PartialPath(string target) =>
        Path.Combine(Path.GetDirectoryName(target) ?? "",
            Path.GetFileNameWithoutExtension(target) + ".aa-partial-" + Guid.NewGuid().ToString("N")[..8]
            + Path.GetExtension(target));

    /// <summary>
    /// Where a file converts to. An empty <see cref="AudioConversionOptions.OutputFolder"/> means
    /// "beside the source" — otherwise every source lands in one folder, which is where same-named
    /// files from different directories collide.
    /// </summary>
    internal static string ResolveTargetPath(AudioFileInfo file, AudioConversionOptions options)
    {
        string sourceDir = Path.GetDirectoryName(file.FilePath) ?? "";
        string outDir = string.IsNullOrWhiteSpace(options.OutputFolder) ? sourceDir : options.OutputFolder;
        return Path.GetFullPath(Path.Combine(outDir, Path.GetFileNameWithoutExtension(file.FilePath) + "." + options.Extension));
    }

    /// <summary>Goes by content: Ogg files carry many extensions (.ogg, .oga, .opus, .spx).</summary>
    private static bool IsOgg(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> magic = stackalloc byte[4];
        return stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false) == 4 && magic.SequenceEqual("OggS"u8);
    }

    /// <summary>Assert-based checks for the pure conversion helpers (no test framework in this repo).</summary>
    public static void SelfCheck()
    {
        // "Lossless" targets must carry the source's bit depth, not a hardcoded 16.
        Assert(PcmCodec(24, bigEndian: false) == "pcm_s24le", "a 24-bit source must convert to 24-bit WAV");
        Assert(PcmCodec(16, bigEndian: false) == "pcm_s16le", "a 16-bit source stays 16-bit");
        Assert(PcmCodec(32, bigEndian: false) == "pcm_s32le", "a 32-bit source stays 32-bit");
        Assert(PcmCodec(24, bigEndian: true) == "pcm_s24be", "AIFF is big-endian");
        Assert(PcmCodec(0, bigEndian: false) == "pcm_s24le", "an unprobed source must not be truncated to 16-bit");
        Assert(PcmCodec(1, bigEndian: false) == "pcm_s24le", "a 1-bit DSD source must not be truncated to 16-bit");
        Assert(PcmCodec(32, bigEndian: false, isFloat: true) == "pcm_f32le", "a float source stays float in WAV");
        Assert(PcmCodec(32, bigEndian: true, isFloat: true) == "pcm_f32be", "a float source stays float in AIFF");
        Assert(PcmCodec(64, bigEndian: true, isFloat: true) == "pcm_f64be", "a 64-bit float source keeps its precision");

        // Two same-named sources with a shared output folder resolve to one target — the collision
        // the batch's claimed-target set exists to catch before DeleteOriginal removes both originals.
        string root = Path.GetTempPath();
        string outputFolder = Path.Combine(root, "out");
        var options = new AudioConversionOptions { TargetFormat = AudioConversionFormat.Mp3, OutputFolder = outputFolder };
        var a = new AudioFileInfo { FilePath = Path.Combine(root, "a", "song.flac") };
        var b = new AudioFileInfo { FilePath = Path.Combine(root, "b", "song.flac") };
        Assert(ResolveTargetPath(a, options) == ResolveTargetPath(b, options),
            "same-named sources in one output folder must be recognised as colliding");

        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert(claimed.Add(ResolveTargetPath(a, options)), "the first file claims the target");
        Assert(!claimed.Add(ResolveTargetPath(b, options)), "the second file must fail to claim it");

        // Beside-the-source conversion keeps them apart.
        var inPlace = new AudioConversionOptions { TargetFormat = AudioConversionFormat.Mp3 };
        Assert(ResolveTargetPath(a, inPlace) != ResolveTargetPath(b, inPlace),
            "without an output folder the two targets stay in their own directories");

        // The temp output sits beside the target and keeps its extension, so ffmpeg infers the
        // same muxer and the final move never crosses volumes.
        string target = Path.Combine(outputFolder, "song.flac");
        string partial = PartialPath(target);
        Assert(Path.GetExtension(partial) == ".flac", "the partial file keeps the target's extension");
        Assert(Path.GetDirectoryName(partial) == outputFolder, "the partial file sits beside the target");
        Assert(partial != PartialPath(target), "each conversion gets its own partial file");

        static void Assert(bool ok, string what)
        {
            if (!ok) throw new Exception("AudioConversionService.SelfCheck failed: " + what);
        }
    }

    /// <summary>
    /// PCM codec matching the source's bit depth. WAV and AIFF are offered as the "Lossless" targets,
    /// so hardcoding 16-bit silently threw away 8 bits of every 24-bit master. An unknown depth
    /// (0, i.e. the source was never probed) takes 24-bit: padding a 16-bit source costs disk space,
    /// truncating a 24-bit one costs the thing this app exists to measure. DSD reports 1 bit per sample,
    /// but its decoded audio needs far more than 16.
    /// </summary>
    internal static string PcmCodec(int sourceBitsPerSample, bool bigEndian, bool isFloat = false)
    {
        string width = isFloat ? (sourceBitsPerSample > 32 ? "f64" : "f32") : sourceBitsPerSample switch
        {
            <= 1 => "s24",
            <= 16 => "s16",
            <= 24 => "s24",
            _ => "s32"
        };
        return "pcm_" + width + (bigEndian ? "be" : "le");
    }

    internal static List<string> BuildArgs(
        string source, string target, AudioConversionOptions options, int sourceBitsPerSample, bool floatSource = false,
        bool oggSource = false)
    {
        // -nostdin: ffmpeg inherits this process's stdin otherwise, and in the CLI that means it can
        // swallow keystrokes meant for the console prompt.
        // -y: the target is always a fresh partial file (see PartialPath); whether an existing output may
        // be replaced is decided by the move afterwards, not by ffmpeg.
        var args = new List<string> { "-nostdin", "-y", "-i", source };

        // By default ffmpeg skips frames it cannot decode and still exits 0, so a damaged source
        // converts "successfully" with audio missing. When the original is about to be deleted,
        // stop on the first decode error instead so the failure keeps the original.
        if (options.DeleteOriginal)
            args.Insert(2, "-xerror");

        // Carry tags. Map the audio stream, plus an optional attached cover where the target supports it.
        // Ogg keeps its tags on the audio stream; other containers keep them at file level, and reading
        // the stream there would drop them instead.
        if (options.KeepMetadata)
            args.AddRange(new[] { "-map_metadata", oggSource ? "0:s:a:0" : "0" });
        else
            args.AddRange(new[] { "-map_metadata", "-1", "-map_metadata:s:a", "-1", "-map_chapters", "-1" });

        // Ogg is deliberately absent: Vorbis carries artwork as a base64 METADATA_BLOCK_PICTURE
        // comment, not as a mapped video stream, and "-c:v copy" into an Ogg container fails the
        // whole conversion for any source that has embedded art.
        bool coverCapable = options.TargetFormat is AudioConversionFormat.Mp3
            or AudioConversionFormat.Flac or AudioConversionFormat.Aac;

        args.AddRange(new[] { "-map", "0:a:0" });
        if (coverCapable && options.KeepMetadata)
            args.AddRange(new[] { "-map", "0:v:0?", "-c:v", "copy" });

        // HDCD is only ever encoded in 16-bit audio; anything wider passes through untouched.
        bool hdcd = options.DecodeHdcd && sourceBitsPerSample == 16;
        var filters = new List<string>();
        if (hdcd)
        {
            filters.Add("hdcd");
            // The filter turns off ffmpeg's own sample conversion, which every encoder but PCM and FLAC needs.
            if (options.TargetFormat is not (AudioConversionFormat.Wav or AudioConversionFormat.Aiff or AudioConversionFormat.Flac))
                filters.Add("aresample");
            sourceBitsPerSample = 24;
        }
        // The WMA encoder refuses anything above 48 kHz or stereo, and unlike the others it does not
        // tell ffmpeg what it accepts, so nothing is converted for it. This picks the nearest rate.
        if (options.TargetFormat == AudioConversionFormat.Wma)
            filters.Add("aformat=sample_fmts=fltp:sample_rates=48000|44100|32000|22050|16000|11025|8000:channel_layouts=stereo|mono");
        if (filters.Count > 0) args.AddRange(new[] { "-af", string.Join(",", filters) });

        switch (options.TargetFormat)
        {
            case AudioConversionFormat.Mp3:
                args.AddRange(new[] { "-c:a", "libmp3lame", "-q:a", Clamp(options.Mp3Quality, 0, 9).ToString() });
                if (options.KeepMetadata) args.AddRange(new[] { "-id3v2_version", "3" });
                break;
            case AudioConversionFormat.Flac:
                args.AddRange(new[] { "-c:a", "flac" });
                // The filter emits left-justified 32-bit samples; store them as 24-bit FLAC.
                if (hdcd) args.AddRange(new[] { "-sample_fmt", "s32", "-bits_per_raw_sample", "24" });
                break;
            case AudioConversionFormat.Wav:
                args.AddRange(new[] { "-c:a", PcmCodec(sourceBitsPerSample, bigEndian: false, floatSource) });
                break;
            case AudioConversionFormat.Aac:
                args.AddRange(new[] { "-c:a", "aac", "-b:a", $"{Clamp(options.BitrateKbps, 32, 512)}k" });
                break;
            case AudioConversionFormat.Ogg:
                args.AddRange(new[] { "-c:a", "libvorbis", "-q:a", Clamp(options.OggQuality, 0, 10).ToString() });
                break;
            case AudioConversionFormat.Opus:
                args.AddRange(new[] { "-c:a", "libopus", "-b:a", $"{Clamp(options.BitrateKbps, 32, 512)}k" });
                break;
            case AudioConversionFormat.Wma:
                args.AddRange(new[] { "-c:a", "wmav2", "-b:a", $"{Clamp(options.BitrateKbps, 32, 512)}k" });
                break;
            case AudioConversionFormat.Aiff:
                args.AddRange(new[] { "-c:a", PcmCodec(sourceBitsPerSample, bigEndian: true, floatSource) });
                // AIFF's own text chunks hold little more than a title and comment.
                if (options.KeepMetadata) args.AddRange(new[] { "-write_id3v2", "1" });
                break;
        }

        args.Add(target);
        return args;
    }

    private static int Clamp(int value, int min, int max) => Math.Max(min, Math.Min(max, value));

    /// <summary>Lists the source's streams, or null when ffprobe is missing or cannot read the file.</summary>
    private static async Task<List<(string Type, string Codec, bool AttachedPicture)>?> ProbeStreamsAsync(string path, CancellationToken ct)
    {
        string? probe = TrueHdAudio.FindProbe();
        if (probe == null) return null;
        try
        {
            string json = await ExternalMediaTool.RunAsync(probe, new[] { "-v", "error", "-show_entries",
                "stream=codec_type,codec_name:stream_disposition=attached_pic", "-of", "json", path },
                TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            using var document = System.Text.Json.JsonDocument.Parse(json);
            var streams = new List<(string, string, bool)>();
            foreach (var item in document.RootElement.GetProperty("streams").EnumerateArray())
            {
                string type = item.TryGetProperty("codec_type", out var t) ? t.GetString() ?? "" : "";
                string codec = item.TryGetProperty("codec_name", out var c) ? c.GetString() ?? "" : "";
                bool attached = item.TryGetProperty("disposition", out var d) && d.TryGetProperty("attached_pic", out var a) && a.GetInt32() == 1;
                streams.Add((type, codec, attached));
            }
            return streams;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// RIFF's own fields have no place for an album artist, disc number or composer, and one artist
    /// field that is read as the album artist. An ID3 tag beside them holds everything.
    /// </summary>
    private static void AddWavTags(string source, string wav)
    {
        try
        {
            using var original = TagLib.File.Create(source, TagLib.ReadStyle.None);
            using var file = TagLib.File.Create(wav, TagLib.ReadStyle.None);
            TagFields.Of(original).CopyTo(file.GetTag(TagLib.TagTypes.Id3v2, create: true), overwrite: true);
            file.Save();
        }
        catch (Exception ex) when (ex is TagLib.UnsupportedFormatException or TagLib.CorruptFileException) { } // ffmpeg's own tags stay
    }

    // What ffmpeg prints after the reason: progress, clean-up and follow-up errors.
    private static readonly string[] FollowUpLines =
    {
        "Conversion failed!", "size=", "Nothing was written into output file", "Terminating thread", "Task finished with error",
        "Error sending frames", "Could not open encoder", "Error while opening encoder", "Error processing packet", "Error opening output",
        "Error opening input files", "muxing overhead", "Exiting normally", "Press [q]"
    };

    /// <summary>The last line that says why ffmpeg failed, without the "[name @ address]" in front.</summary>
    internal static string FailureReason(string stderr)
    {
        var lines = (stderr ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string line = lines.LastOrDefault(l => !FollowUpLines.Any(l.Contains)) ?? lines.LastOrDefault() ?? "";
        while (line.StartsWith('[') && line.IndexOf("] ", StringComparison.Ordinal) is > 0 and var end) line = line[(end + 2)..];
        return line.Length == 0 ? "conversion failed" : line;
    }
}
