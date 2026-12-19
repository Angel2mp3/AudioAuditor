using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text.Json;
using AudioAuditor.TrueHd;
using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Headers;
using AudioAuditor.TrueHd.Worker;
using AudioQualityChecker.Models;
using NAudio.Wave;

namespace AudioQualityChecker.Services;

/// <summary>Managed TrueHD decoding in a bounded child process, with operation-scoped PCM reuse.</summary>
public static class TrueHdAudio
{
    private static readonly AsyncLocal<DecodeScope?> Current = new();
    private static readonly AsyncLocal<CancellationToken> PlaybackToken = new();
    internal static CancellationToken PlaybackCancellation => PlaybackToken.Value;
    public static IDisposable BeginPlaybackOpen(CancellationToken token)
    {
        var previous = PlaybackToken.Value; PlaybackToken.Value = token;
        return new PlaybackOpenScope(previous);
    }
    private sealed class PlaybackOpenScope(CancellationToken previous) : IDisposable
    { public void Dispose() => PlaybackToken.Value = previous; }
    private static readonly SemaphoreSlim Workers = new(2, 2);
    private static readonly ConcurrentDictionary<string, (int? Track, int Presentation)> Selections = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    public static event Action<string>? PlaybackWarning;
    public static void SetSelection(string path, int? track, int presentation)
    {
        if (track < 0 || presentation is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(presentation));
        Selections[Path.GetFullPath(path)] = (track, presentation);
    }
    public static bool IsRaw(string path) => Path.GetExtension(path).ToLowerInvariant() is ".thd" or ".truehd" or ".mlp";
    internal static void CleanStaleTempFiles()
    {
        try
        {
            foreach (string path in Directory.EnumerateFiles(Path.GetTempPath(), "audioauditor-truehd-*"))
                if (File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-1))
                    try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    public static bool IsContainer(string path) => Path.GetExtension(path).ToLowerInvariant() is ".mka" or ".mkv" or ".mp4" or ".m4a" or ".m2ts" or ".mts" or ".ts";
    internal static bool ContainsTrueHdMp4Entry(string path, CancellationToken token = default)
    {
        try
        {
            using var input = File.OpenRead(path);
            byte[] header = new byte[8]; int remaining = 10000;
            bool Walk(long end, int depth)
            {
                if (depth > 8) return false;
                while (input.Position <= end - 8 && --remaining >= 0)
                {
                    token.ThrowIfCancellationRequested();
                    long start = input.Position; input.ReadExactly(header);
                    long size = BinaryPrimitives.ReadUInt32BigEndian(header);
                    string type = System.Text.Encoding.ASCII.GetString(header, 4, 4);
                    int headerBytes = 8;
                    if (size == 1)
                    {
                        input.ReadExactly(header); ulong wide = BinaryPrimitives.ReadUInt64BigEndian(header);
                        if (wide > long.MaxValue) return false;
                        size = (long)wide; headerBytes = 16;
                    }
                    if (size == 0) size = end - start;
                    if (size < headerBytes || size > end - start) return false;
                    long childEnd = start + size;
                    if (type == "mlpa") return true;
                    if (type is "moov" or "trak" or "mdia" or "minf" or "stbl")
                    { if (Walk(childEnd, depth + 1)) return true; }
                    else if (type == "stsd" && childEnd - input.Position >= 8)
                    { input.Position += 8; if (Walk(childEnd, depth + 1)) return true; }
                    input.Position = childEnd;
                }
                return false;
            }
            return Walk(input.Length, 0);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
    public static IDisposable BeginScope(int? trackIndex = null, int? presentation = null)
    {
        if (presentation is < 0 or > 3 || trackIndex < 0) throw new ArgumentOutOfRangeException(nameof(presentation));
        var previous = LiveScope;
        var scope = new DecodeScope(previous, trackIndex ?? previous?.TrackIndex, presentation ?? previous?.Presentation); Current.Value = scope; return scope;
    }

    public static (int? TrackIndex, int? Presentation) ScopeSelection => (LiveScope?.TrackIndex, LiveScope?.Presentation);

    internal static TrueHdSelection GetSelection(string path)
    {
        string key = Path.GetFullPath(path);
        if (LiveScope?.FileSelection is { } pinned && Selections.Comparer.Equals(pinned.Path, key))
            return pinned.Selection;
        bool selected = Selections.TryGetValue(key, out var selection);
        return new(LiveScope?.TrackIndex ?? selection.Track, LiveScope?.Presentation
            ?? (selected ? selection.Presentation : 3));
    }

    internal static IDisposable BeginFileScope(string path, TrueHdSelection? selection)
    {
        if (selection == null) return BeginScope();
        var scope = new DecodeScope(LiveScope, selection.TrackIndex, selection.Presentation)
        { FileSelection = (Path.GetFullPath(path), selection) };
        Current.Value = scope;
        return scope;
    }

    private static DecodeScope? LiveScope
    {
        get
        {
            var scope = Current.Value;
            while (scope?.IsDisposed == true) scope = scope.Previous;
            return scope;
        }
    }

    public static bool TryOpen(string path, out TrueHdWaveStream? stream, CancellationToken token = default, bool playback = false)
    {
        stream = null;
        if (!IsRaw(path) && !IsContainer(path)) return false;
        var scope = LiveScope;
        if (scope == null) return OpenInScope(path, out stream, token, playback, null);
        lock (scope.Gate) return OpenInScope(path, out stream, token, playback, scope.IsDisposed ? null : scope);
    }

    private static bool OpenInScope(string path, out TrueHdWaveStream? stream, CancellationToken token, bool playback, DecodeScope? scope)
    {
        stream = null;
        string key = Path.GetFullPath(path);
        var selection = GetSelection(key);
        int presentation = playback ? 0 : selection.Presentation;
        int? track = selection.TrackIndex;
        Source? source = scope == null ? OpenSource(key, track, token) : scope.Sources.GetOrAdd(key,
            p => new Lazy<Source?>(() => OpenSource(p, track, token))).Value;
        if (source == null) return false;
        try
        {
            var decoded = scope == null ? Decode(source, presentation, token) : scope.Decoded.GetOrAdd(key + "|" + presentation,
                _ => new Lazy<Decoded>(() => Decode(source, presentation, token))).Value;
            stream = new TrueHdWaveStream(decoded.Path, decoded.Report, scope == null ? () => { decoded.Dispose(); source.Dispose(); } : null);
            if (playback && !decoded.Report.CanConvert) PlaybackWarning?.Invoke("Recovered TrueHD audio may contain gaps or failed lossless checks. " + decoded.Report.Summary);
            return true;
        }
        catch { if (scope == null) source.Dispose(); throw; }
    }

    public static void PopulateInfo(string path, AudioFileInfo info, CancellationToken token)
    {
        if (!TryOpen(path, out var stream, token)) return;
        using (stream)
        {
            var report = stream!.Report;
            info.TrueHd = report;
            info.ContainerCodec = report.Codec == "MLP" ? "mlp" : "truehd";
            info.SampleRate = report.SampleRate; info.BitsPerSample = report.SourceBitsPerSample; info.Channels = report.Channels;
            info.DurationSeconds = (double)report.SamplesPerChannel / report.SampleRate;
            info.Duration = TimeSpan.FromSeconds(info.DurationSeconds).ToString(@"hh\:mm\:ss");
            if (info.DurationSeconds > 0) info.ReportedBitrate = (int)(report.EncodedBytes * 8.0 / info.DurationSeconds / 1000);
        }
    }

    public static string FindWorker()
    {
        string name = "AudioAuditor.TrueHd.Worker" + (OperatingSystem.IsWindows() ? ".exe" : "");
        foreach (string directory in AppPaths.SidecarSearchDirectories)
        {
            string executable = Path.Combine(directory, "tools", "truehd", name);
            if (File.Exists(executable))
            {
                if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(executable) & UnixFileMode.UserExecute) == 0)
                    File.SetUnixFileMode(executable, File.GetUnixFileMode(executable) | UnixFileMode.UserExecute);
                return executable;
            }
            string assembly = Path.Combine(directory, "tools", "truehd", "AudioAuditor.TrueHd.Worker.dll");
            if (File.Exists(assembly)) return assembly;
        }
        throw new IOException("The managed TrueHD worker is missing. Reinstall AudioAuditor.");
    }

    internal static void FinalizeInfo(AudioFileInfo info)
    {
        if (info.TrueHd is not { } report || report.CanConvert) return;
        info.Status = report.LosslessFailures > 0 ? AudioStatus.Corrupt : AudioStatus.Unknown;
        info.ErrorMessage = report.Complete ? "TrueHD decoded lossless verification failed." : "TrueHD analysis is incomplete; recovered audio may contain gaps.";
        info.QualityEvidence = new QualityEvidence
        {
            RuleId = "analysis.incomplete", Summary = info.ErrorMessage,
            Limitations = new[] { "Recovered PCM cannot establish complete source integrity." },
            NextSteps = new[] { "View TrueHD verification details and check the source recording." }
        };
    }

    public static async Task<IReadOnlyList<TrueHdTrack>> GetTracksAsync(string path, CancellationToken token = default)
    {
        string probe = FindProbe() ?? throw new IOException("Enable extended formats to read TrueHD tracks in containers.");
        string json = await ExternalMediaTool.RunAsync(probe, new[] { "-v", "error", "-select_streams", "a", "-show_entries",
            "stream=index,codec_name:stream_tags=language,title", "-of", "json", Path.GetFullPath(path) }, TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var tracks = new List<TrueHdTrack>();
        foreach (var item in document.RootElement.GetProperty("streams").EnumerateArray())
        {
            string codec = item.TryGetProperty("codec_name", out var c) ? c.GetString() ?? "" : "";
            if (codec is not ("truehd" or "mlp")) continue;
            string language = "", title = "";
            if (item.TryGetProperty("tags", out var tags))
            {
                if (tags.TryGetProperty("language", out var l)) language = l.GetString() ?? "";
                if (tags.TryGetProperty("title", out var t)) title = t.GetString() ?? "";
            }
            tracks.Add(new(item.GetProperty("index").GetInt32(), codec, language, title));
            if (tracks.Count > 256) throw new InvalidDataException("Too many audio tracks.");
        }
        return tracks;
    }

    internal static string? FindProbe()
    {
        string name = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        string? ffmpeg = AudioConversionService.FindFfmpeg();
        if (ffmpeg != null && Path.IsPathFullyQualified(ffmpeg))
        {
            string sibling = Path.Combine(Path.GetDirectoryName(ffmpeg)!, name);
            if (File.Exists(sibling)) return sibling;
        }
        return ExternalToolPath.FindOnPath(name);
    }

    internal static async Task<int?> GetAttachedPictureIndexAsync(string path, CancellationToken token)
    {
        string probe = FindProbe() ?? throw new IOException("Enable extended formats to inspect container artwork.");
        string json = await ExternalMediaTool.RunAsync(probe, new[] { "-v", "error", "-select_streams", "v", "-show_entries",
            "stream=index,codec_name:stream_disposition=attached_pic", "-of", "json", path }, TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        foreach (var item in document.RootElement.GetProperty("streams").EnumerateArray())
            if (item.TryGetProperty("codec_name", out var codec) && codec.GetString() is "mjpeg" or "png"
                && item.TryGetProperty("disposition", out var disposition) && disposition.TryGetProperty("attached_pic", out var attached)
                && attached.GetInt32() == 1) return item.GetProperty("index").GetInt32();
        return null;
    }

    internal static async Task<Dictionary<string, string>> GetContainerTagsAsync(string path, int? track, CancellationToken token)
    {
        string probe = FindProbe() ?? throw new IOException("Enable extended formats to read container metadata.");
        string json = await ExternalMediaTool.RunAsync(probe, new[] { "-v", "error", "-select_streams", "a", "-show_entries",
            "stream=index:stream_tags:format_tags", "-of", "json", path }, TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(JsonElement element)
        {
            if (element.TryGetProperty("tags", out var tags))
                foreach (var property in tags.EnumerateObject()) result.TryAdd(property.Name, property.Value.GetString() ?? "");
        }
        if (document.RootElement.TryGetProperty("format", out var format)) Add(format);
        if (document.RootElement.TryGetProperty("streams", out var streams))
            foreach (var item in streams.EnumerateArray())
                if (track == null || item.GetProperty("index").GetInt32() == track) { Add(item); break; }
        return result;
    }

    private static Source? OpenSource(string path, int? track, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IsRaw(path))
        {
            using var file = File.OpenRead(path);
            var probe = Task.Run(() => TrueHdProbe.IdentifyAsync(file, cancellationToken: token), token).GetAwaiter().GetResult();
            if (probe.Status != IdentificationStatus.Identified) throw new InvalidDataException("No supported TrueHD/MLP header was found.");
            return new(path, false, null, new());
        }
        if (Path.GetExtension(path).ToLowerInvariant() is ".mp4" or ".m4a" && !ContainsTrueHdMp4Entry(path, token)) return null;
        if (FindProbe() == null) return null;
        var tracks = Task.Run(() => GetTracksAsync(path, token), token).GetAwaiter().GetResult();
        if (tracks.Count == 0) return null;
        var chosen = track == null ? tracks[0] : tracks.FirstOrDefault(t => t.Index == track)
            ?? throw new InvalidDataException("The selected TrueHD/MLP audio track does not exist.");
        string extracted = Path.Combine(Path.GetTempPath(), "audioauditor-truehd-" + Guid.NewGuid().ToString("N") + ".mlp");
        try
        {
            string executable = AudioConversionService.FindFfmpeg() ?? throw new IOException("Enable extended formats to extract this audio track.");
            Task.Run(() => ExternalMediaTool.RunAsync(executable, new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-i", path,
                "-map", "0:" + chosen.Index.ToString(System.Globalization.CultureInfo.InvariantCulture), "-c:a", "copy", "-f", chosen.Codec == "mlp" ? "mlp" : "truehd", extracted }, TimeSpan.FromMinutes(10), token), token).GetAwaiter().GetResult();
            return new(extracted, true, chosen.Index, tracks.ToList());
        }
        catch { File.Delete(extracted); throw; }
    }

    internal const long MaxDecodedPcmBytes = 4L * 1024 * 1024 * 1024;

    internal static void EnsureDecodedCapacity(long position, int nextBytes, long maximum)
    {
        if (nextBytes < 0 || position < 0 || maximum < 0 || position > maximum - nextBytes)
            throw new AudioDecodeLimitException("TrueHD decoded audio exceeds the 4 GiB temporary-file limit. Try a shorter recording or a lower-channel presentation.");
    }

    private static Decoded Decode(Source source, int presentation, CancellationToken token)
    {
        return Task.Run(async () =>
        {
            await Workers.WaitAsync(token).ConfigureAwait(false);
            string path = Path.Combine(Path.GetTempPath(), "audioauditor-truehd-" + Guid.NewGuid().ToString("N") + ".pcm");
            byte[] bytes = ArrayPool<byte>.Shared.Rent(160 * 16 * 3);
            try
            {
                var report = new TrueHdAnalysis { TrackIndex = source.Track, Tracks = source.Tracks, RequestedPresentation = presentation, EncodedBytes = new FileInfo(source.Path).Length };
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536, FileOptions.SequentialScan);
                long nextPosition = 0; bool continuous = true;
                long nextSpaceCheck = 0;
                var completion = await new WorkerClient(FindWorker()).RunWithParsedMessagesAsync(new(WorkerOperation.Decode, source.Path, [presentation], DiagnosticLimit: 128),
                    new(TimeSpan.FromMinutes(10), 512L * 1024 * 1024), (message, block, cancellation) =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (block != null)
                    {
                        if (report.SampleRate == 0)
                        {
                            report.SampleRate = block.SampleRate; report.Channels = block.Channels;
                            report.EffectivePresentation = block.Presentation;
                            report.ChannelLabels = block.ChannelLabels.Select(l => l.ToString()).ToArray();
                        }
                        if (report.SampleRate != block.SampleRate || report.Channels != block.Channels || report.EffectivePresentation != block.Presentation)
                            throw new InvalidDataException("The TrueHD audio format changes within the stream.");
                        if (block.SamplePosition != nextPosition) continuous = false;
                        for (int i = 0; i < block.Samples.Length; i++)
                        {
                            int value = block.Samples.Span[i];
                            if (value is < -8388608 or > 8388607) throw new InvalidDataException("Invalid signed 24-bit PCM sample.");
                            bytes[i * 3] = (byte)value; bytes[i * 3 + 1] = (byte)(value >> 8); bytes[i * 3 + 2] = (byte)(value >> 16);
                        }
                        EnsureDecodedCapacity(output.Position, block.Samples.Length * 3, MaxDecodedPcmBytes);
                        output.Write(bytes, 0, block.Samples.Length * 3);
                        if (output.Position >= nextSpaceCheck)
                        {
                            // Keep the system temp volume usable while spooling long multichannel audio.
                            string? drive = Path.GetPathRoot(path);
                            if (drive != null && new DriveInfo(drive).AvailableFreeSpace < 128L * 1024 * 1024)
                                throw new IOException("Insufficient temporary disk space for TrueHD decoding.");
                            nextSpaceCheck = output.Position + 64L * 1024 * 1024;
                        }
                        report.SamplesPerChannel += block.Samples.Length / block.Channels;
                        nextPosition = block.SamplePosition + block.Samples.Length / block.Channels;
                    }
                    else if (message.Kind == MessageKind.Metadata)
                    {
                        var metadata = message.Json<MetadataMessage>(); report.MetadataEvents++;
                        foreach (var payload in metadata.Evolution.Payloads)
                        {
                            report.HasAtmosMetadata |= payload.ObjectMetadata != null;
                            report.MaximumObjects = Math.Max(report.MaximumObjects, payload.ObjectMetadata?.ObjectCount ?? 0);
                        }
                    }
                    return ValueTask.CompletedTask;
                }, token).ConfigureAwait(false);
                var result = completion.Verification ?? throw new InvalidDataException("Missing TrueHD verification result.");
                if (report.SampleRate == 0 || report.SamplesPerChannel == 0) throw new InvalidDataException("No playable TrueHD/MLP audio was decoded.");
                report.Codec = result.Header?.Format == StreamFormat.Fbb ? "MLP" : "TrueHD";
                if (result.Header is { Format: StreamFormat.Fbb } header)
                {
                    static int Depth(int code) => code switch { 0 => 16, 1 => 20, 2 => 24, _ => 0 };
                    report.SourceBitsPerSample = Math.Max(Depth(header.FormatInfo.Quantization1),
                        report.EffectivePresentation > 0 ? Depth(header.FormatInfo.Quantization2) : 0);
                    if (report.SourceBitsPerSample == 0) report.SourceBitsPerSample = 24;
                }
                report.Complete = result.Complete && continuous;
                if (result.StreamFacts is { } facts)
                {
                    var layout = facts.ChannelPresentations.OrderByDescending(p => p.Presentation).FirstOrDefault();
                    var evidence = (facts.ObjectPresentationSignaled ? AtmosEvidence.ObjectPresentation : AtmosEvidence.None)
                        | (facts.OamdPayloads > 0 ? AtmosEvidence.Oamd : AtmosEvidence.None);
                    report.DolbyTrack = new()
                    {
                        Codec = report.Codec, TrackIndex = source.Track,
                        Channels = layout?.Channels ?? 0,
                        ChannelLabels = layout?.Labels.Select(l => l.ToString()).ToArray() ?? [],
                        LayoutVaries = facts.LayoutVaries,
                        AvailablePresentations = facts.ChannelPresentations.Select(p => $"{p.Presentation}: {p.Channels} channels [{string.Join(", ", p.Labels)}]").ToArray(),
                        AtmosStatus = evidence != AtmosEvidence.None ? AtmosDetectionStatus.Present :
                            report.Complete ? AtmosDetectionStatus.NotObserved : AtmosDetectionStatus.Unknown,
                        Evidence = evidence, OamdPayloads = facts.OamdPayloads, MaximumObjects = facts.MaximumObjects,
                        Coverage = report.Complete ? "Whole stream parsed; base channel presentation shown. Selected decoded output is listed separately." :
                            "Partial stream parsed; missing or unsupported data can conceal additional metadata."
                    };
                    report.HasAtmosMetadata = facts.OamdPayloads > 0;
                    report.MaximumObjects = facts.MaximumObjects;
                }
                report.Conformance = result.Conformance.ToString(); report.DecodedLossless = result.DecodedLossless.ToString();
                report.EvolutionPrimary = result.EvolutionPrimary.ToString(); report.AccessUnits = result.ParsedAccessUnits;
                report.LosslessChecks = result.DecodedLosslessChecks; report.LosslessFailures = result.DecodedLosslessFailures;
                report.ChecksNotPerformed = result.ChecksNotPerformed.ToArray();
                report.Diagnostics = result.ParserDiagnostics.Details.Concat(result.DecoderDiagnostics.Details).Select(d => d.ToString()).ToArray();
                foreach (var rule in result.ParserDiagnostics.Counts.Concat(result.DecoderDiagnostics.Counts)) report.RuleCounts[rule.Key] = report.RuleCounts.GetValueOrDefault(rule.Key) + rule.Value;
                report.SuppressedDiagnostics = result.ParserDiagnostics.Suppressed + result.DecoderDiagnostics.Suppressed;
                return new Decoded(path, report);
            }
            catch { File.Delete(path); throw; }
            finally { ArrayPool<byte>.Shared.Return(bytes); Workers.Release(); }
        }, token).GetAwaiter().GetResult();
    }

    private sealed record Source(string Path, bool Temporary, int? Track, List<TrueHdTrack> Tracks) : IDisposable
    { public void Dispose() { if (Temporary) File.Delete(Path); } }
    private sealed record Decoded(string Path, TrueHdAnalysis Report) : IDisposable
    { public void Dispose() => File.Delete(Path); }
    private sealed class DecodeScope(DecodeScope? previous, int? trackIndex, int? presentation) : IDisposable
    {
        private int disposed;
        internal object Gate { get; } = new();
        internal bool IsDisposed => Volatile.Read(ref disposed) != 0;
        internal DecodeScope? Previous => previous;
        internal int? TrackIndex => trackIndex;
        internal int? Presentation => presentation;
        internal (string Path, TrueHdSelection Selection)? FileSelection { get; init; }
        internal ConcurrentDictionary<string, Lazy<Source?>> Sources { get; } = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        internal ConcurrentDictionary<string, Lazy<Decoded>> Decoded { get; } = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        public void Dispose()
        {
            lock (Gate)
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0) return;
                if (ReferenceEquals(Current.Value, this)) Current.Value = previous;
                foreach (var item in Decoded.Values) if (item.IsValueCreated) item.Value.Dispose();
                foreach (var item in Sources.Values) if (item.IsValueCreated) item.Value?.Dispose();
            }
        }
    }
}

public sealed class TrueHdWaveStream : WaveStream
{
    private readonly FileStream input;
    private readonly Action? release;
    private int disposed;
    public TrueHdAnalysis Report { get; }
    public override WaveFormat WaveFormat { get; }
    internal TrueHdWaveStream(string path, TrueHdAnalysis report, Action? release)
    {
        this.release = release; Report = report;
        WaveFormat = new WaveFormat(report.SampleRate, 24, report.Channels);
        input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    }
    public override long Length => input.Length;
    public override long Position { get => input.Position; set => input.Position = Math.Clamp(value / WaveFormat.BlockAlign * WaveFormat.BlockAlign, 0, Length); }
    public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref disposed, 1) == 0) { input.Dispose(); release?.Invoke(); }
        base.Dispose(disposing);
    }
}
