using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

/// <summary>Stores completed provider checks independently of local scan rows.</summary>
public sealed class ScanProviderEvidenceCache : IDisposable
{
    private const int MaxEntries = 50_000;
    private const long MiB = 1024 * 1024;
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly IEqualityComparer<(string Path, string Fingerprint)> Keys =
        EqualityComparer<(string Path, string Fingerprint)>.Create(
            (a, b) => Paths.Equals(a.Path, b.Path) && a.Fingerprint == b.Fingerprint,
            key => HashCode.Combine(Paths.GetHashCode(key.Path), key.Fingerprint));

    private sealed record Entry(AudioFileStamp Source, string Fingerprint, AiEvidenceRecord Evidence, DateTime StoredUtc);
    private sealed record Store(Guid Generation, Entry[] Entries);

    public static string FilePath => AppPaths.AppDataPath("scan_provider_evidence.json.gz");
    private readonly string _path;
    private readonly Guid _generation;
    private readonly Dictionary<(string Path, string Fingerprint), Entry> _entries;
    private readonly Dictionary<(string Path, string Fingerprint), Entry> _pending = new(Keys);
    private readonly object _gate = new();

    public ScanProviderEvidenceCache() : this(FilePath) { }

    internal ScanProviderEvidenceCache(string path)
    {
        _path = path;
        var store = Read(path);
        _generation = store.Generation;
        _entries = Index(store.Entries);
    }

    private static Store Read(string path) =>
        CompressedJsonStore.LoadBounded<Store>(path, 100 * MiB, 20 * MiB, 250 * MiB, out _)
        ?? new(Guid.Empty, []);

    private static Dictionary<(string Path, string Fingerprint), Entry> Index(Entry[]? entries)
    {
        var indexed = new Dictionary<(string Path, string Fingerprint), Entry>(Keys);
        foreach (var entry in (entries ?? []).TakeLast(MaxEntries))
            if (entry != null && !string.IsNullOrEmpty(entry.Source.Path) && !string.IsNullOrEmpty(entry.Fingerprint)
                && IsReusable(entry.Evidence))
                indexed[(entry.Source.Path, entry.Fingerprint)] = entry;
        return indexed;
    }

    public static bool IsReusable(AiEvidenceRecord? evidence) =>
        evidence is { IsRemote: true, Outcome: AiEvidenceOutcome.Detected or AiEvidenceOutcome.NotDetected };

    public AiEvidenceRecord? Get(AudioFileStamp source, string fingerprint)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue((source.Path, fingerprint), out var entry)
                && !_entries.TryGetValue((source.Path, fingerprint), out entry)) return null;
            return entry.Source.Length == source.Length && entry.Source.LastWriteUtc == source.LastWriteUtc
                ? entry.Evidence.Copy() : null;
        }
    }

    public void Remember(AudioFileStamp source, string fingerprint, AiEvidenceRecord evidence)
    {
        if (!IsReusable(evidence)) return;
        lock (_gate)
        {
            _pending[(source.Path, fingerprint)] = new(source, fingerprint, evidence.Copy(), DateTime.UtcNow);
            if (_pending.Count >= 1024) Save();
            if (_pending.Count > MaxEntries) _pending.Remove(_pending.First().Key);
        }
    }

    private void Save()
    {
        if (_pending.Count == 0) return;
        try
        {
            using var transaction = SharedFileWriteLock.Acquire(_path);
            var disk = Read(_path);
            if (disk.Generation != _generation) { _pending.Clear(); _entries.Clear(); return; }
            var merged = Index(disk.Entries);
            foreach (var (key, entry) in _pending)
                if (!merged.TryGetValue(key, out var existing) || existing.StoredUtc <= entry.StoredUtc)
                    merged[key] = entry;
            var entries = merged.Values.OrderBy(entry => entry.StoredUtc).TakeLast(MaxEntries).ToArray();
            if (!CompressedJsonStore.Save(_path, new Store(_generation, entries))) return;
            _entries.Clear();
            foreach (var entry in entries)
                _entries[(entry.Source.Path, entry.Fingerprint)] = entry;
            _pending.Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        lock (_gate) Save();
    }

    public static bool TryClear() => TryClear(FilePath);

    internal static bool TryClear(string path)
    {
        try
        {
            using var transaction = SharedFileWriteLock.Acquire(path);
            return CompressedJsonStore.Save(path, new Store(Guid.NewGuid(), []));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
