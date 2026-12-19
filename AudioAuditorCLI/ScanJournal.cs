using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

internal sealed class ScanJournal : IDisposable
{
    internal sealed record Header
    {
        public int Schema { get; init; } = 2;
        public string[] Inputs { get; init; } = Array.Empty<string>();
        public bool Recursive { get; init; } = true;
        public bool Cosmic { get; init; }
        public bool OpenAi { get; init; }
        public bool Resemble { get; init; }
        public bool RipLog { get; init; }
        public bool Strict { get; init; }
        public AnalysisSettingsSnapshot Settings { get; init; } = new();
        public TrueHdSelection? TrueHdSelection { get; init; }
        public string Fingerprint { get; init; } = "";
    }

    internal sealed record Entry(string Fingerprint, long Length, DateTime LastWriteUtc, AudioFileInfo Result);
    private static readonly JsonSerializerOptions Options = new() { IgnoreReadOnlyProperties = true };
    private readonly FileStream _file;
    private readonly StreamWriter _writer;
    private readonly ConcurrentDictionary<string, Entry> _completed = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    internal Header Configuration { get; }

    internal static Header Inspect(string path)
    {
        using var file = new FileStream(Path.GetFullPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file, Encoding.UTF8);
        string line = reader.ReadLine() ?? throw new InvalidDataException("The checkpoint header is missing.");
        var header = JsonSerializer.Deserialize<Header>(line, Options) ?? throw new InvalidDataException("The checkpoint header is missing.");
        ValidateHeader(header);
        return header;
    }

    internal static void ValidateHeader(Header header)
    {
        if (header.Schema is not (1 or 2 or 3) || header.Inputs == null || header.Inputs.Length == 0
            || header.Inputs.Any(string.IsNullOrWhiteSpace) || header.Settings == null
            || (header.Schema >= 2 && header.TrueHdSelection == null)
            || (header.Schema < 3 && (header.OpenAi || header.Resemble))
            || header.TrueHdSelection is { TrackIndex: < 0 } or { Presentation: < 0 or > 3 }
            || string.IsNullOrEmpty(header.Fingerprint))
            throw new InvalidDataException("The checkpoint schema or configuration is unsupported.");
    }

    internal ScanJournal(string path, Header? create = null)
    {
        _file = new FileStream(Path.GetFullPath(path), create == null ? FileMode.Open : FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (create != null)
                Configuration = create;
            else
            {
                // A journal entry is committed by its newline. Discard a torn final append only.
                long committedLength = _file.Length;
                while (committedLength > 0)
                {
                    _file.Position = committedLength - 1;
                    if (_file.ReadByte() == '\n') break;
                    committedLength--;
                }
                if (committedLength == 0) throw new InvalidDataException("The checkpoint header is incomplete.");
                bool tornTail = committedLength != _file.Length;
                _file.Position = 0;
                using (var reader = new StreamReader(_file, Encoding.UTF8, true, 65536, leaveOpen: true))
                {
                Configuration = JsonSerializer.Deserialize<Header>(reader.ReadLine()!, Options)
                    ?? throw new InvalidDataException("The checkpoint header is missing.");
                ValidateHeader(Configuration);
                if (Configuration.Schema is not (1 or 2 or 3) || Configuration.Inputs.Length == 0 || Configuration.Settings == null
                    || (Configuration.Schema >= 2 && Configuration.TrueHdSelection == null)
                    || (Configuration.Schema < 3 && (Configuration.OpenAi || Configuration.Resemble))
                    || Configuration.TrueHdSelection is { TrackIndex: < 0 } or { Presentation: < 0 or > 3 }
                    || string.IsNullOrEmpty(Configuration.Fingerprint))
                    throw new InvalidDataException("The checkpoint schema or configuration is unsupported.");
                while (reader.ReadLine() is { } line)
                {
                    if (tornTail && reader.EndOfStream) break;
                    var entry = JsonSerializer.Deserialize<Entry>(line, Options)
                        ?? throw new InvalidDataException("The checkpoint contains an invalid entry.");
                    if (entry.Result == null || string.IsNullOrWhiteSpace(entry.Result.FilePath))
                        throw new InvalidDataException("The checkpoint contains an invalid result.");
                    _completed[entry.Result.FilePath] = entry;
                }
                }
                _file.SetLength(committedLength);
            }
            _file.Position = _file.Length;
            _writer = new StreamWriter(_file, new UTF8Encoding(false), 65536, leaveOpen: true) { AutoFlush = true };
            if (create != null) _writer.WriteLine(JsonSerializer.Serialize(create, Options));
        }
        catch { _file.Dispose(); throw; }
    }

    internal AudioFileInfo? Reuse(AudioFileStamp source, string fingerprint)
    {
        string path = source.Path;
        if (!_completed.TryGetValue(path, out var entry) || entry.Fingerprint != fingerprint
            || ((entry.Result.TrueHd != null || TrueHdAudio.IsRaw(path) || TrueHdAudio.IsContainer(path))
                && (Configuration.TrueHdSelection == null || entry.Result.TrueHdSelection != Configuration.TrueHdSelection))
            || !string.IsNullOrEmpty(entry.Result.ErrorMessage)
            || ScanCacheService.HasOutdatedEvidence(entry.Result.AiEvidenceReport)
            || entry.Result.AiEvidenceReport.Evidence.Any(e => e.Outcome is AiEvidenceOutcome.Error
                or AiEvidenceOutcome.TimedOut or AiEvidenceOutcome.Cancelled or AiEvidenceOutcome.Unavailable or AiEvidenceOutcome.NotRun)
            || Configuration.Cosmic && CosmicDetectionService.AcceptsExtension(path) && !HasProvider(CosmicDetectionService.DetectorId)
            || Configuration.OpenAi && !HasProvider("openai-provenance-api", "openai")
            || Configuration.Resemble && !HasProvider("resemble-watermark-api", "resemble"))
            return null;

        return source.Length == entry.Length && source.LastWriteUtc == entry.LastWriteUtc ? entry.Result : null;

        bool HasProvider(string detector, string? unsupportedId = null) => entry!.Result.AiEvidenceReport.Evidence.Any(e =>
            e.IsRemote && (e.DetectorId == detector || e.DetectorId == unsupportedId && e.Outcome == AiEvidenceOutcome.Unsupported));
    }

    internal void Append(AudioFileInfo result, long length, DateTime written, string fingerprint)
    {
        // Extracted paths belong to this process only. Resume re-extracts the original archive.
        if (Program.IsExtractedScanPath(result.FilePath)) return;
        _writer.WriteLine(JsonSerializer.Serialize(new Entry(fingerprint, length, written, result), Options));
    }

    public void Dispose() { _writer.Dispose(); _file.Dispose(); }
}
