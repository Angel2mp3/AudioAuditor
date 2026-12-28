using AudioQualityChecker.Models;
using Microsoft.Data.Sqlite;

namespace AudioQualityChecker.Services;

public enum AudioBaselineStatus
{
    Unchanged, Saved, Forgotten, Moved, ReEncoded, Changed, PossibleCorruption, Missing, NotRecorded, NotSupported, Unreadable
}

/// <param name="Saved">When the stored entry was taken, if there is one.</param>
public sealed record AudioBaselineResult(string Path, AudioBaselineStatus Status, string Detail = "", DateTime? Saved = null)
{
    /// <summary>The stored audio is no longer what was saved.</summary>
    public bool IsProblem => Status is AudioBaselineStatus.Changed or AudioBaselineStatus.PossibleCorruption or AudioBaselineStatus.Missing;

    public string FileName => System.IO.Path.GetFileName(Path);

    public string StatusText => Status switch
    {
        AudioBaselineStatus.ReEncoded => "Re-encoded, same audio",
        AudioBaselineStatus.PossibleCorruption => "Possible corruption",
        AudioBaselineStatus.NotRecorded => "Not in baseline",
        AudioBaselineStatus.NotSupported => "Not supported",
        _ => Status.ToString()
    };
}

/// <summary>The baseline file cannot be opened or written. The message is ready to show.</summary>
public sealed class AudioBaselineException(string message, Exception inner) : IOException(message, inner);

/// <summary>
/// Remembers a hash of each file's stored audio and reports when it no longer matches. Tags and
/// artwork are not part of the hash. The entries live apart from the scan cache, because clearing
/// the cache must not lose them, and a damaged file is reported, never replaced.
/// </summary>
public static class AudioBaselineService
{
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Read on every use, so a run with its own settings folder also has its own baseline.</summary>
    public static string DatabasePath => AppPaths.AppDataPath("audio_baseline.db");

    private sealed record Entry(string Path, long Size, long Modified, string Kind, string Sha256, string? DecodedMd5, long Bytes, DateTime Saved);

    /// <summary>Records files that are not in the baseline yet. An entry that no longer matches is reported and kept.</summary>
    public static List<AudioBaselineResult> Save(IEnumerable<string> files, IProgress<(int Done, int Total)>? progress = null, CancellationToken token = default) =>
        Run(files, create: true, progress, token, (store, path) => Examine(store, path, token, record: true));

    /// <summary>
    /// Compares files with the baseline. Recorded files that have gone are reported for every folder in <paramref name="folders"/>.
    /// </summary>
    public static List<AudioBaselineResult> Check(IEnumerable<string> files, IEnumerable<string>? folders = null, bool recursive = true,
        IProgress<(int Done, int Total)>? progress = null, CancellationToken token = default)
    {
        var roots = Roots(folders ?? []);
        return Run(files, create: false, progress, token, (store, path) => Examine(store, path, token, record: false),
            (store, seen) => store.Entries.Values.Where(entry => !seen.Contains(entry.Path) && IsUnder(entry.Path, roots, recursive) && !File.Exists(entry.Path))
                .Select(store.Gone).ToList());
    }

    /// <summary>Replaces the entries of files that are in the baseline with what is on disk now.</summary>
    public static List<AudioBaselineResult> Accept(IEnumerable<string> files, IProgress<(int Done, int Total)>? progress = null, CancellationToken token = default) =>
        Run(files, create: false, progress, token, (store, path) => !store.Entries.TryGetValue(path, out var entry)
            ? new(path, AudioBaselineStatus.NotRecorded)
            : !File.Exists(path) ? store.Gone(entry)
            : Measure(path, token, out var payload, out var stamp) is { } failure ? failure with { Saved = entry.Saved }
            : payload == null ? new(path, AudioBaselineStatus.NotSupported, "No audio could be found in this file.", entry.Saved)
            : store.Record(path, stamp, payload));

    /// <summary>Removes entries. The files themselves are not touched and do not have to exist.</summary>
    public static List<AudioBaselineResult> Forget(IEnumerable<string> paths, bool recursive = true, CancellationToken token = default)
    {
        var targets = Roots(paths);
        return Run([], create: false, null, token, (_, _) => null!, (store, _) => store.Entries.Values
            .Where(entry => targets.Contains(entry.Path) || IsUnder(entry.Path, targets, recursive))
            .ToList().ConvertAll(entry => { store.Remove(entry.Path); return new AudioBaselineResult(entry.Path, AudioBaselineStatus.Forgotten, "", entry.Saved); }));
    }

    /// <summary>Takes over what a review showed: changed files are recorded as they are now and missing ones are removed.</summary>
    public static List<AudioBaselineResult> AcceptReviewed(IReadOnlyCollection<AudioBaselineResult> reviewed, IProgress<(int Done, int Total)>? progress = null, CancellationToken token = default)
    {
        var accepted = Accept(reviewed.Where(row => row.IsProblem && row.Status != AudioBaselineStatus.Missing).Select(row => row.Path), progress, token);
        // A file that came back since the review is not forgotten, nor one whose drive was unplugged after it.
        accepted.AddRange(Forget(reviewed.Where(row => row.Status == AudioBaselineStatus.Missing && !File.Exists(row.Path) && DriveIsPresent(DriveOf(row.Path))).Select(row => row.Path), token: token));
        return accepted;
    }

    /// <summary>Problems first, then anything else worth a look, then the files that are fine.</summary>
    public static List<AudioBaselineResult> InOrder(IEnumerable<AudioBaselineResult> results) => results.OrderByDescending(row => row.IsProblem)
        .ThenByDescending(row => row.Detail.Length > 0).ThenByDescending(row => row.Status).ToList();

    /// <summary>One line with a count for each outcome, problems first.</summary>
    public static string Summarize(IReadOnlyCollection<AudioBaselineResult> results) => string.Join(", ", results.GroupBy(row => row.Status)
        .OrderByDescending(group => group.First().IsProblem).ThenBy(group => group.Key).Select(group => $"{group.Count():N0} {group.First().StatusText.ToLowerInvariant()}")) + ".";

    /// <summary>The counts, with what to do next where there is something to do.</summary>
    public static string Describe(IReadOnlyCollection<AudioBaselineResult> results) => results.Count == 0 ? "Nothing in the baseline matches."
        : Summarize(results) + (results.Any(row => row.IsProblem) ? " If a change is right, accept it to update the baseline."
            : results.Any(row => row.Status == AudioBaselineStatus.NotRecorded) ? " Save the baseline to add new files." : "");

    /// <summary>What accepting these results does, for the question asked before it.</summary>
    public static string DescribeAccept(IReadOnlyCollection<AudioBaselineResult> reviewed)
    {
        int missing = reviewed.Count(row => row.Status == AudioBaselineStatus.Missing), changed = reviewed.Count(row => row.IsProblem) - missing;
        string text = changed == 0 ? "" : $"The current audio of {DisplayText.Count(changed, "changed file")} becomes the new baseline. If a file is damaged, the damage will no longer be reported.";
        return missing == 0 ? text : (text + $" {DisplayText.Count(missing, "missing file")} will be removed from the baseline.").Trim();
    }

    /// <summary>True when the baseline holds this path or anything below it.</summary>
    public static bool Contains(string path)
    {
        using var store = Store.Open(create: false);
        var target = Roots([path]);
        return store.Entries.Values.Any(entry => target.Contains(entry.Path) || IsUnder(entry.Path, target, recursive: true));
    }

    private static List<AudioBaselineResult> Run(IEnumerable<string> files, bool create, IProgress<(int, int)>? progress, CancellationToken token,
        Func<Store, string, AudioBaselineResult> each, Func<Store, HashSet<string>, List<AudioBaselineResult>>? rest = null)
    {
        // Tracks of a CUE image share one file, which is checked once.
        var paths = files.Select(path => System.IO.Path.GetFullPath(CueVirtualTracks.RealPath(path))).Distinct(Paths).ToList();
        var results = new List<AudioBaselineResult>(paths.Count);
        using var store = Store.Open(create);
        try
        {
            foreach (string path in paths)
            {
                token.ThrowIfCancellationRequested();
                results.Add(each(store, path));
                store.FlushIfDue();
                progress?.Report((results.Count, paths.Count));
            }
            if (rest != null) results.AddRange(rest(store, new(paths, Paths)));
        }
        finally { store.Flush(); } // Finished files stay recorded when the rest is cancelled.
        return results;
    }

    private static AudioBaselineResult Examine(Store store, string path, CancellationToken token, bool record)
    {
        store.Entries.TryGetValue(path, out var entry);
        if (!File.Exists(path)) return entry != null ? store.Gone(entry) : new(path, AudioBaselineStatus.Unreadable, "The file was not found.");
        // Nothing to compare it with, and no recorded file has gone that this could be.
        long length = entry == null && !record ? AudioFileStamp.Capture(path)?.Length ?? 0 : 0;
        if (entry == null && !record && !store.Lost.Any(lost => lost.Bytes <= length)) return new(path, AudioBaselineStatus.NotRecorded);
        if (Measure(path, token, out var payload, out var stamp) is { } failure) return failure with { Saved = entry?.Saved };
        if (entry == null)
        {
            if (payload == null) return new(path, AudioBaselineStatus.NotSupported, "The audio in this file cannot be separated from its tags.");
            if (store.Lost.FirstOrDefault(lost => Same(lost, payload)) is { } moved)
            {
                store.Move(moved, path, stamp);
                return new(path, AudioBaselineStatus.Moved, $"Same audio as {moved.Path}.", moved.Saved);
            }
            return record ? store.Record(path, stamp, payload) : new(path, AudioBaselineStatus.NotRecorded);
        }
        if (payload != null && Same(entry, payload))
        {
            store.Put(entry with { Size = stamp.Length, Modified = stamp.LastWriteUtc.Ticks });
            return new(path, AudioBaselineStatus.Unchanged, "", entry.Saved);
        }
        if (entry.Size == stamp.Length && entry.Modified == stamp.LastWriteUtc.Ticks)
            return new(path, AudioBaselineStatus.PossibleCorruption, "The audio differs although the file's size and date are the same.", entry.Saved);
        if (payload == null)
            return new(path, AudioBaselineStatus.PossibleCorruption, "The audio in this file can no longer be found.", entry.Saved);
        if (entry.DecodedMd5 != null && entry.DecodedMd5 == payload.DecodedMd5)
        {
            // The checksum is only a claim in the header until the audio has been decoded against it.
            var integrity = AudioIntegrityService.Verify(path, token);
            if (!stamp.IsCurrent()) return new(path, AudioBaselineStatus.Unreadable, ChangedWhileRead, entry.Saved);
            if (integrity.Status is AudioIntegrityStatus.Incomplete or AudioIntegrityStatus.Unavailable or AudioIntegrityStatus.Error or AudioIntegrityStatus.NotChecked)
                return new(path, AudioBaselineStatus.Changed, "The file was compressed again, but it could not be verified that the audio is the same.", entry.Saved);
            if (integrity.Status != AudioIntegrityStatus.Passed)
                return new(path, AudioBaselineStatus.PossibleCorruption, "The audio differs and does not match its own checksum.", entry.Saved);
            store.Put(entry with { Size = stamp.Length, Modified = stamp.LastWriteUtc.Ticks, Sha256 = payload.Sha256, Bytes = payload.Bytes });
            return new(path, AudioBaselineStatus.ReEncoded, "Compressed again; it decodes to the same samples.", entry.Saved);
        }
        return new(path, AudioBaselineStatus.Changed, "The audio differs and the file was modified.", entry.Saved);
    }

    /// <summary>The drive or network share a path is on.</summary>
    private static string DriveOf(string path) => OperatingSystem.IsWindows() ? System.IO.Path.GetPathRoot(path) ?? "" : UnixDrive(path);

    /// <summary>Outside Windows every path has the same root, so drives are told by where systems mount them.</summary>
    internal static string UnixDrive(string path)
    {
        string[] parts = path.Split('/');
        int depth = parts.Length < 3 ? 0 : parts[1] switch
        {
            "media" => 3,
            "run" when parts[2] == "media" => 4,
            "mnt" or "Volumes" => 2,
            _ => 0
        };
        return depth > 0 && parts.Length > depth + 1 ? string.Join('/', parts.Take(depth + 1)) : "/";
    }

    // The folder a drive is mounted on can stay behind, empty, after it was removed.
    private static bool DriveIsPresent(string drive)
    {
        try { return Directory.Exists(drive) && (OperatingSystem.IsWindows() || drive == "/" || Directory.EnumerateFileSystemEntries(drive).Any()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private const string ChangedWhileRead = "The file changed while it was being read.";

    private static AudioBaselineResult? Measure(string path, CancellationToken token, out AudioPayload? payload, out AudioFileStamp stamp)
    {
        payload = null;
        stamp = default;
        try
        {
            if (AudioFileStamp.Capture(path) is not { } before) return new(path, AudioBaselineStatus.Unreadable, "The file could not be opened.");
            stamp = before;
            payload = AudioPayloadHash.Compute(path, token);
            return before.IsCurrent() ? null : new(path, AudioBaselineStatus.Unreadable, ChangedWhileRead);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            return new(path, AudioBaselineStatus.Unreadable, ex.Message);
        }
    }

    private static bool Same(Entry entry, AudioPayload payload) => entry.Kind == payload.Kind && entry.Sha256 == payload.Sha256;

    private static HashSet<string> Roots(IEnumerable<string> folders) =>
        folders.Select(folder => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(folder))).ToHashSet(Paths);

    private static bool IsUnder(string path, HashSet<string> folders, bool recursive)
    {
        if (folders.Count == 0) return false;
        string? parent = System.IO.Path.GetDirectoryName(path);
        while (parent != null && !folders.Contains(parent)) parent = recursive ? System.IO.Path.GetDirectoryName(parent) : null;
        return parent != null;
    }

    private sealed class Store : IDisposable
    {
        private readonly SqliteConnection? _db;
        private readonly Dictionary<string, Entry?> _pending = new(Paths);
        private long _lastFlush = Environment.TickCount64;
        private List<Entry>? _lost;

        public Dictionary<string, Entry> Entries { get; } = new(Paths);

        private Store(SqliteConnection? db) => _db = db;

        /// <summary>
        /// Recorded files that are gone, which another file with the same audio may be. One whose
        /// whole drive is absent is not gone, only out of reach.
        /// </summary>
        public List<Entry> Lost => _lost ??= Entries.Values.Where(entry => IsConnected(entry) && !File.Exists(entry.Path)).ToList();

        // Asked once for each drive: an absent network share takes seconds to answer.
        private readonly Dictionary<string, bool> _drives = new(Paths);

        private bool IsConnected(Entry entry)
        {
            string drive = DriveOf(entry.Path);
            if (!_drives.TryGetValue(drive, out bool present)) _drives[drive] = present = DriveIsPresent(drive);
            return present;
        }

        public AudioBaselineResult Gone(Entry entry) => IsConnected(entry)
            ? new(entry.Path, AudioBaselineStatus.Missing, "The file is no longer there.", entry.Saved)
            : new(entry.Path, AudioBaselineStatus.Unreadable, "The drive or network share it is on is not connected.", entry.Saved);

        public static Store Open(bool create)
        {
            string file = DatabasePath;
            if (!create && !File.Exists(file)) return new(null);
            SqliteConnection? db = null;
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
                db = new(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "PRAGMA busy_timeout = 5000;";
                command.ExecuteNonQuery();
                command.CommandText = """
                    CREATE TABLE IF NOT EXISTS baseline (
                        path TEXT PRIMARY KEY, size INTEGER NOT NULL, modified INTEGER NOT NULL, kind TEXT NOT NULL,
                        sha256 TEXT NOT NULL, decoded_md5 TEXT, bytes INTEGER NOT NULL, saved INTEGER NOT NULL);
                    PRAGMA user_version;
                    """;
                // A later version may hash differently; reading its entries as ours would report every file as changed.
                long version = Convert.ToInt64(command.ExecuteScalar());
                if (version > 1) throw new InvalidDataException("It was written by a newer version of AudioAuditor.");
                command.CommandText = (version == 0 ? "PRAGMA user_version = 1; " : "") + "SELECT path, size, modified, kind, sha256, decoded_md5, bytes, saved FROM baseline";
                var store = new Store(db);
                using var rows = command.ExecuteReader();
                while (rows.Read())
                    store.Entries[rows.GetString(0)] = new(rows.GetString(0), rows.GetInt64(1), rows.GetInt64(2), rows.GetString(3), rows.GetString(4),
                        rows.IsDBNull(5) ? null : rows.GetString(5), rows.GetInt64(6), new DateTime(rows.GetInt64(7), DateTimeKind.Utc));
                return store;
            }
            catch (Exception ex) when (ex is SqliteException or IOException or InvalidDataException or UnauthorizedAccessException or InvalidCastException or ArgumentException)
            {
                db?.Dispose();
                throw Unusable(ex);
            }
        }

        private static AudioBaselineException Unusable(Exception ex) => new($"The audio baseline could not be used: {ex.Message} File: {DatabasePath}", ex);

        public AudioBaselineResult Record(string path, AudioFileStamp stamp, AudioPayload payload)
        {
            // An existing row keeps its spelling of the path, which Windows compares without case.
            if (Entries.TryGetValue(path, out var known)) path = known.Path;
            var entry = new Entry(path, stamp.Length, stamp.LastWriteUtc.Ticks, payload.Kind, payload.Sha256, payload.DecodedMd5, payload.Bytes, DateTime.UtcNow);
            Put(entry);
            return new(path, AudioBaselineStatus.Saved, "", entry.Saved);
        }

        public void Put(Entry entry)
        {
            if (Entries.TryGetValue(entry.Path, out var old) && old == entry) return;
            _pending[entry.Path] = Entries[entry.Path] = entry;
        }

        public void Remove(string path)
        {
            Entries.Remove(path);
            _pending[path] = null;
        }

        public void Move(Entry entry, string path, AudioFileStamp stamp)
        {
            Remove(entry.Path);
            _lost?.Remove(entry);
            Put(entry with { Path = path, Size = stamp.Length, Modified = stamp.LastWriteUtc.Ticks });
        }

        // Written in short batches, so another window or a command never waits for a long file.
        public void FlushIfDue()
        {
            if (Environment.TickCount64 - _lastFlush > 2000) Flush();
        }

        public void Flush()
        {
            _lastFlush = Environment.TickCount64;
            if (_pending.Count == 0 || _db == null) return;
            try
            {
                using var transaction = _db.BeginTransaction();
                using var command = _db.CreateCommand();
                command.Transaction = transaction;
                foreach (var (path, entry) in _pending)
                {
                    command.Parameters.Clear();
                    command.CommandText = "DELETE FROM baseline WHERE path = $path";
                    command.Parameters.AddWithValue("$path", path);
                    command.ExecuteNonQuery();
                    if (entry == null) continue;
                    command.CommandText = "INSERT INTO baseline VALUES ($path, $size, $modified, $kind, $sha256, $md5, $bytes, $saved)";
                    command.Parameters.AddWithValue("$size", entry.Size);
                    command.Parameters.AddWithValue("$modified", entry.Modified);
                    command.Parameters.AddWithValue("$kind", entry.Kind);
                    command.Parameters.AddWithValue("$sha256", entry.Sha256);
                    command.Parameters.AddWithValue("$md5", (object?)entry.DecodedMd5 ?? DBNull.Value);
                    command.Parameters.AddWithValue("$bytes", entry.Bytes);
                    command.Parameters.AddWithValue("$saved", entry.Saved.Ticks);
                    command.ExecuteNonQuery();
                }
                transaction.Commit();
                _pending.Clear();
            }
            catch (SqliteException ex) { throw Unusable(ex); }
        }

        public void Dispose() => _db?.Dispose();
    }
}
