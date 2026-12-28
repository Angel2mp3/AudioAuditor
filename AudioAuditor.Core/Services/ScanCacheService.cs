using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using AudioQualityChecker.Abstractions;
using AudioQualityChecker.Models;
using Microsoft.Data.Sqlite;

namespace AudioQualityChecker.Services
{
    public static class ScanCacheService
    {
        private static readonly string CacheDir = AppPaths.AppDataDirectory;

        // One row per file. Startup reads only the small index columns, a lookup decodes one row,
        // and a save writes only the rows that changed. The single gzipped document this replaced
        // was parsed whole at startup and parsed and rewritten whole on every save.
        private static readonly string CacheFile = Path.Combine(CacheDir, "scan_cache.db");

        // The earlier single-document caches. Imported into the database when it is empty, and left
        // in place so an older installed build keeps its cache; clearing the cache removes them.
        private static readonly string PreviousCacheFile = Path.Combine(CacheDir, "scan_cache.json.gz");
        private static readonly string LegacyCacheFile = Path.Combine(CacheDir, "scan_cache.json");

        private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        private static readonly object CacheLock = new();
        private static readonly object PersistenceLock = new();
        private static readonly object DbLock = new();
        private static SqliteConnection? _db;
        private static CacheContents _contents = new();
        private static ConcurrentDictionary<string, CacheEntry> _cache => _contents.Entries;
        private static readonly Dictionary<string, CacheChange> Pending = new(PathComparer);
        private static long _revision;
        private static Guid _generation;
        private static bool _loaded;
        private static bool _cacheSkipped;

        // Guards against spending minutes parsing a runaway single-document cache during import.
        // The compressed file is checked against a smaller bound than the JSON it expands to,
        // because gzip takes ~90% off this data — hence two limits rather than one shared number.
        private const long MaxCacheSizeBytes = 100L * 1024 * 1024;         // plain JSON on disk
        private const long MaxCompressedCacheSizeBytes = 20L * 1024 * 1024; // ~200 MB decompressed
        private const long MaxDecompressedCacheBytes = 250L * 1024 * 1024;  // hard ceiling, see below
        internal const int MaxCacheEntries = 100_000;                         // cap on stored entries; 100k measured: ~0.9 s index load, ~90 MB managed, ~80 MB on disk

        private static readonly JsonSerializerOptions RowJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

        public static int EntryCount => _cache.Count;

        /// <summary>True when results are waiting for <see cref="SaveToDisk"/>.</summary>
        public static bool HasPendingChanges { get { lock (CacheLock) return Pending.Count > 0; } }
        public static bool CacheSkipped => _cacheSkipped;

        /// <summary>
        /// Bump when a code change alters the verdict the same audio would get under the same
        /// settings. RulesAreCurrent selects older results that need to be rescanned on lookup.
        /// Entries written before this field existed read as 0.
        /// </summary>
        public const int DetectorRulesRevision = 8;

        /// <summary>
        /// Revision 2 stopped calling a hi-res upsample with a late resampler edge a lossy
        /// transcode. Only hi-res Fake verdicts can change, so only those are rescanned.
        /// </summary>
        internal static bool PredatesUpsampleRule(int revision, int status, int sampleRate) =>
            revision < 2 && status == (int)AudioStatus.Fake && sampleRate > 48000;

        /// <summary>
        /// Revision 3 stopped confirming lossy codecs that have no calibrated cutoff curve (MP2,
        /// AC-3, AMR, Speex, Musepack...) as Valid. Only those Valid verdicts can change.
        /// </summary>
        internal static bool PredatesUncalibratedCodecRule(int revision, int status, string? extension, string? containerCodec, bool isAlac) =>
            revision < 3 && status == (int)AudioStatus.Valid
            && AudioAnalyzer.IsUncalibratedLossy(new AudioFileInfo
            {
                Extension = (extension ?? "").ToLowerInvariant(), ContainerCodec = containerCodec ?? "", IsAlac = isAlac,
            });

        /// <summary>
        /// Revision 4 made 32-bit integer bit-depth verdicts inconclusive. WavPack retained its
        /// established 24-bit-in-32 behavior, so only the other 32-bit entries need rescanning.
        /// </summary>
        internal static bool Predates32BitIntegerRule(int revision, int bitsPerSample, string? extension) =>
            revision < 4 && bitsPerSample == 32 && !string.Equals(extension, ".wv", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Revision 5 validates fallback FLAC frame checksums and positions. Old snapshots
        /// do not identify the decoder, so FLAC needs a one-time refresh, including CUE tracks.
        /// </summary>
        internal static int RequiredRulesRevision(string filePath)
        {
            ReadOnlySpan<char> path = filePath;
            int cue = filePath.LastIndexOf("#CUE", StringComparison.OrdinalIgnoreCase);
            if (cue > 0 && cue + 4 < path.Length && path[(cue + 4)..].IndexOfAnyExceptInRange('0', '9') < 0)
                path = path[..cue];
            var extension = Path.GetExtension(path);
            return extension.Equals(".flac", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".fla", StringComparison.OrdinalIgnoreCase) ? 5 : 0;
        }

        /// <summary>What a scan would do with a file, judged without changing the cache.</summary>
        public enum CacheState { Missing, Current, Modified, Outdated }

        /// <summary>
        /// Evidence no current build can produce, so a verdict built on it is stale. PerTh
        /// "Detected" is demoted to NotDetected when the worker reports it
        /// (<see cref="LocalNeuralDetectorPackService.DemotePerthDetection"/>); a cached record that
        /// still says Detected predates that rule. Targeted, so only those files are rescanned.
        /// </summary>
        public static bool HasOutdatedEvidence(AiDetectionReport? report) =>
            report?.Evidence.Any(e => e.DetectorId == "perth" && e.Outcome == AiEvidenceOutcome.Detected) == true;

        // Revision 6 needs per-window evidence that older full-band results did not retain.
        private static bool PredatesQuietEdgeRule(CacheEntry entry) =>
            entry.RulesRevision < 6 && entry.Status == (int)AudioStatus.Valid
            && AudioAnalyzer.CanReviewQuietEdge(entry.BitsPerSample,
                entry.AnalysisSampleRate > 0 ? entry.AnalysisSampleRate : entry.SampleRate,
                entry.EffectiveFrequency, entry.CutoffDropDb)
            && (entry.QualityEvidence == null || entry.QualityEvidence.RuleId == "lossless.full-band");

        /// <summary>
        /// Before revision 7 a WAV written without a length was read as hours long, and an integrity
        /// check called it Corrupt. Both leave a duration the file is too small to hold.
        /// </summary>
        internal static bool PredatesStreamedWaveRule(int revision, string? extension, double seconds, int kbps, long bytes, string? error) =>
            revision < 7 && extension?.ToLowerInvariant() is ".wav" or ".wave" or ".bwf"
            && (seconds * kbps * 125 > bytes * 1.5 || error == "WAVE container size exceeds the available data.");

        /// <summary>Before revision 7 a tag after the last FLAC frame failed the integrity check.</summary>
        internal static bool PredatesTaggedFlacRule(int revision, int status, string? extension) =>
            revision < 7 && status == (int)AudioStatus.Corrupt && extension?.ToLowerInvariant() is ".flac" or ".fla";

        /// <summary>
        /// Before revision 8 a raw AAC file and an MP3 without a length header had their length and
        /// bitrate guessed from the first frames, a DSF file included its padding, ALAC in an M4B or M4R
        /// was taken for AAC, and AC-3 and DTS showed a bitrate guessed from the cutoff. An MP3 is only
        /// suspect when its stored bitrate and the audio itself are far apart.
        /// </summary>
        internal static bool PredatesStreamLengthRule(int revision, string? extension, double seconds, int reported, int estimated, long bytes) =>
            revision < 8 && extension?.ToLowerInvariant() switch
            {
                ".aac" or ".dsf" => true,
                ".mp3" or ".mp2" => estimated > 0 && reported > 0 && (estimated >= reported * 2 || estimated * 2 <= reported),
                ".m4b" or ".m4r" => seconds > 0 && bytes / seconds >= 160 * 125,
                ".ac3" or ".eac3" or ".ec3" or ".dts" or ".dtshd" => reported <= 0,
                _ => false
            };

        private static bool RulesAreCurrent(CacheEntry entry, string filePath) =>
            entry.RulesRevision >= RequiredRulesRevision(filePath) && entry.RulesRevision <= DetectorRulesRevision
            && !PredatesUpsampleRule(entry.RulesRevision, entry.Status,
                entry.AnalysisSampleRate > 0 ? entry.AnalysisSampleRate : entry.SampleRate)
            && !PredatesUncalibratedCodecRule(entry.RulesRevision, entry.Status, entry.Extension, entry.ContainerCodec, entry.IsAlac)
            && !Predates32BitIntegerRule(entry.RulesRevision, entry.BitsPerSample, entry.Extension)
            && !PredatesQuietEdgeRule(entry)
            && !PredatesStreamedWaveRule(entry.RulesRevision, entry.Extension, entry.DurationSeconds, entry.ReportedBitrate,
                entry.FileSizeBytes, entry.ErrorMessage)
            && !PredatesTaggedFlacRule(entry.RulesRevision, entry.Status, entry.Extension)
            && !PredatesStreamLengthRule(entry.RulesRevision, entry.Extension, entry.DurationSeconds, entry.ReportedBitrate,
                entry.EstimatedSourceBitrate, entry.FileSizeBytes)
            && !(entry.RulesRevision < 5 && entry.ReportedBitrate <= 0
                && (string.Equals(entry.Extension, ".mka", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(entry.Extension, ".webm", StringComparison.OrdinalIgnoreCase)))
            && !HasOutdatedEvidence(entry.AiEvidenceReport);

        private static bool IsTransientError(int status, string? error) =>
            status == (int)AudioStatus.Unknown && !string.IsNullOrWhiteSpace(error);

        private static bool HasReusableEvidence(AiDetectionReport? report) =>
            report?.Evidence.Any(e => e.IsPending || e.Outcome is AiEvidenceOutcome.Error
                or AiEvidenceOutcome.TimedOut or AiEvidenceOutcome.Cancelled
                || e.Outcome == AiEvidenceOutcome.NotRun && e.DetectorId != "local-neural-pack"
                || e.Outcome == AiEvidenceOutcome.Unavailable
                    && e.DetectorId is "c2pa" or "audioseal" or "perth" or "local-neural-pack") != true;

        /// <summary>
        /// Classifies a file against its cache entry and hands back the previous result when there
        /// is one, so a caller can report what changed. Unlike <see cref="TryGet(string, long, DateTime, string?, out AudioFileInfo?)"/>
        /// it never evicts a modified entry. Format-specific rules (TrueHD selection, Dolby
        /// revision) are not checked, so a few Current files may still be reanalyzed.
        /// </summary>
        public static CacheState Classify(string filePath, long fileSizeBytes, DateTime lastWriteUtc, string? settingsFingerprint, out AudioFileInfo? previous)
        {
            previous = null;
            CacheEntry? indexed;
            lock (CacheLock)
                if (!_cache.TryGetValue(filePath, out indexed)) return CacheState.Missing;
            var entry = Materialize(indexed);
            if (entry == null) return CacheState.Missing;
            previous = entry.ToAudioFileInfo();
            if (entry.FileSizeBytes != fileSizeBytes || entry.LastWriteUtc != lastWriteUtc) return CacheState.Modified;
            if (IsTransientError(entry.Status, entry.ErrorMessage)
                || !HasReusableEvidence(entry.AiEvidenceReport)) return CacheState.Outdated;
            if (!RulesAreCurrent(entry, filePath)
                || (!string.IsNullOrEmpty(settingsFingerprint)
                    && !string.Equals(entry.SettingsFingerprint, settingsFingerprint, StringComparison.Ordinal)))
                return CacheState.Outdated;
            return CacheState.Current;
        }

        public static void EnsureLoaded()
        {
            if (Volatile.Read(ref _loaded)) return;
            lock (PersistenceLock)
            {
                if (_loaded) return;
                try
                {
                    CacheContents contents;
                    Guid generation;
                    bool skipped;
                    lock (DbLock)
                    {
                        skipped = ImportPreviousCache();
                        (contents, generation) = Open(create: false) is { } db ? ReadIndex(db) : (new CacheContents(), Guid.Empty);
                    }
                    lock (CacheLock)
                    {
                        if (generation == _generation) ApplyChanges(contents, Pending.Values);
                        else Pending.Clear();
                        _contents = contents;
                        _generation = generation;
                        _cacheSkipped = skipped;
                    }
                }
                catch (Exception ex) when (IsDamaged(ex))
                {
                    // Damage found past the header (a corrupt page while reading the index).
                    bool moved;
                    lock (DbLock) moved = Quarantine(ex);
                    _cacheSkipped = !moved;
                }
                catch (Exception ex)
                {
                    _cacheSkipped = true;
                    LocalCrashLogger.WriteRecoverable(RecoverableOperation.ScanCacheLoad, ex);
                }
                finally { Volatile.Write(ref _loaded, true); }
            }
        }

        private sealed class CacheContents
        {
            public ConcurrentDictionary<string, CacheEntry> Entries { get; } = new(PathComparer);
            private readonly LinkedList<string> _order = new();
            private readonly Dictionary<string, LinkedListNode<string>> _nodes = new(PathComparer);

            // What changed since this instance was read from the database, for the next save.
            public HashSet<string> Stored { get; } = new(PathComparer);
            public HashSet<string> Deleted { get; } = new(PathComparer);

            public IEnumerable<CacheEntry> InOrder() => _order.Select(path => Entries[path]);

            public string? Store(CacheEntry entry)
            {
                string? evicted = null;
                if (_nodes.Remove(entry.FilePath, out var previous))
                    _order.Remove(previous);
                else if (_nodes.Count == MaxCacheEntries && _order.First is { } oldest)
                {
                    evicted = oldest.Value;
                    Remove(evicted);
                }
                Entries[entry.FilePath] = entry;
                _nodes[entry.FilePath] = _order.AddLast(entry.FilePath);
                Stored.Add(entry.FilePath);
                Deleted.Remove(entry.FilePath);
                return evicted;
            }

            /// <summary>Adds a row read from the database, in stored order, without marking it changed.</summary>
            public void Load(CacheEntry entry)
            {
                Entries[entry.FilePath] = entry;
                _nodes[entry.FilePath] = _order.AddLast(entry.FilePath);
            }

            public void Remove(string path)
            {
                Entries.TryRemove(path, out _);
                if (_nodes.Remove(path, out var node)) _order.Remove(node);
                Stored.Remove(path);
                Deleted.Add(path);
            }

            /// <summary>Drops the full records of saved rows; they are read back on demand.</summary>
            public void Compact()
            {
                foreach (var path in Stored)
                    if (Entries.TryGetValue(path, out var entry)) Entries[path] = entry.ToIndex();
                Stored.Clear();
                Deleted.Clear();
            }
        }

        private sealed record CacheChange(long Revision, CacheEntry Entry, bool Remove);

        // ── Database ──

        private static string Key(string path) => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;

        /// <summary>
        /// Opens the database, creating it only when asked: reading never creates a file. Ends any
        /// read burst first, so the caller's commands and transactions run on a free connection.
        /// </summary>
        private static SqliteConnection? Open(bool create)
        {
            EndReadBurst();
            return Connect(create);
        }

        // Lookups share one read transaction for a few milliseconds. On its own, each statement
        // takes and drops the file lock, which measured ~80 µs on Windows against ~5 µs for the
        // read itself; a rescan of an unchanged library is one lookup per file. The lock is held
        // briefly, so another process's save waits at most that long (busy_timeout covers it).
        private const int ReadBurstMilliseconds = 25;
        private static SqliteTransaction? _readBurst;
        private static SqliteCommand? _recordQuery; // prepared once per connection
        private static Timer? _readBurstTimer;

        private static SqliteTransaction ReadBurst(SqliteConnection db)
        {
            if (_readBurst == null)
            {
                _readBurst = db.BeginTransaction(deferred: true);
                (_readBurstTimer ??= new Timer(_ => { lock (DbLock) EndReadBurst(); }))
                    .Change(ReadBurstMilliseconds, Timeout.Infinite);
            }
            return _readBurst;
        }

        private static void EndReadBurst()
        {
            var burst = _readBurst;
            _readBurst = null;
            burst?.Dispose();
        }

        private static SqliteConnection? Connect(bool create)
        {
            if (_db != null) return _db;
            if (!create && !File.Exists(CacheFile)) return null;
            SqliteConnection db;
            try { db = OpenDatabase(); }
            catch (SqliteException ex) when (IsDamaged(ex))
            {
                // A file that is not a usable database would otherwise fail every load, save and
                // clear until someone deleted it by hand. Set it aside and start an empty cache.
                if (!Quarantine(ex)) throw;
                if (!create) return null;
                db = OpenDatabase();
            }
            return _db = db;
        }

        // SQLITE_CORRUPT (11) and SQLITE_NOTADB (26), including their extended codes.
        private static bool IsDamaged(Exception ex) =>
            ex is SqliteException { SqliteErrorCode: var code } && (code & 0xFF) is 11 or 26;

        /// <summary>
        /// Closes the database and moves the damaged file to <c>scan_cache.db.damaged</c>. Callers
        /// hold <see cref="DbLock"/>. False when the file cannot be moved (another process has it open).
        /// </summary>
        private static bool Quarantine(Exception reason)
        {
            EndReadBurst();
            _recordQuery?.Dispose();
            _recordQuery = null;
            _db?.Dispose();
            _db = null;
            try
            {
                if (File.Exists(CacheFile)) File.Move(CacheFile, CacheFile + ".damaged", overwrite: true);
                // A leftover journal belongs to the damaged file; replayed onto a new one it would corrupt it.
                if (File.Exists(CacheFile + "-journal")) File.Delete(CacheFile + "-journal");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
            // The index in memory names rows of the old file, which no longer exists.
            lock (CacheLock) _generation = Guid.Empty;
            LocalCrashLogger.WriteRecoverable(RecoverableOperation.ScanCacheLoad, reason);
            return true;
        }

        private static SqliteConnection OpenDatabase()
        {
            Directory.CreateDirectory(CacheDir);
            var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = CacheFile,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString());
            try
            {
                db.Open();
                // The default rollback journal, not WAL: WAL needs shared memory, which a settings
                // folder redirected to a network share cannot provide.
                Execute(db, """
                    PRAGMA busy_timeout = 5000;
                    CREATE TABLE IF NOT EXISTS entries (
                        key TEXT PRIMARY KEY, path TEXT NOT NULL, seq INTEGER NOT NULL,
                        size INTEGER NOT NULL, mtime INTEGER NOT NULL, write_id BLOB NOT NULL,
                        fingerprint TEXT, rules INTEGER NOT NULL, status INTEGER NOT NULL,
                        rate INTEGER NOT NULL, analysis_rate INTEGER NOT NULL, data BLOB NOT NULL);
                    CREATE INDEX IF NOT EXISTS entries_seq ON entries (seq);
                    CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS fingerprints (
                        key TEXT PRIMARY KEY, size INTEGER NOT NULL, mtime INTEGER NOT NULL, data BLOB NOT NULL);
                    """);
            }
            catch
            {
                db.Dispose();
                throw;
            }
            return db;
        }

        private static void Execute(SqliteConnection db, string sql, SqliteTransaction? transaction = null)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        private static string? ReadMeta(SqliteConnection db, string key, SqliteTransaction? transaction = null)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT value FROM meta WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            return command.ExecuteScalar() as string;
        }

        private static void WriteMeta(SqliteConnection db, SqliteTransaction transaction, string key, string value)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT OR REPLACE INTO meta (key, value) VALUES ($key, $value)";
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$value", value);
            command.ExecuteNonQuery();
        }

        private static Guid ReadGeneration(SqliteConnection db, SqliteTransaction? transaction = null)
            => Guid.TryParse(ReadMeta(db, "generation", transaction), out var generation) ? generation : Guid.Empty;

        /// <summary>Reads every row's index columns, oldest stored first. No record is decoded.</summary>
        private static (CacheContents Contents, Guid Generation) ReadIndex(SqliteConnection db)
        {
            var contents = new CacheContents();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT path, size, mtime, write_id, fingerprint, rules, status, rate, analysis_rate FROM entries ORDER BY seq";
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    contents.Load(new CacheEntry
                    {
                        IsIndex = true,
                        FilePath = reader.GetString(0),
                        FileSizeBytes = reader.GetInt64(1),
                        LastWriteUtc = new DateTime(reader.GetInt64(2), DateTimeKind.Utc),
                        StoreWriteId = new Guid((byte[])reader[3]),
                        SettingsFingerprint = reader.IsDBNull(4) ? null : reader.GetString(4),
                        RulesRevision = reader.GetInt32(5),
                        Status = reader.GetInt32(6),
                        SampleRate = reader.GetInt32(7),
                        AnalysisSampleRate = reader.GetInt32(8)
                    });
                }
            }
            return (contents, ReadGeneration(db));
        }

        /// <summary>Every row's full record, oldest stored first. Rows that no longer decode are skipped.</summary>
        private static (CacheContents Contents, Guid Generation) ReadRecords(SqliteConnection db)
        {
            var contents = new CacheContents();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT data FROM entries ORDER BY seq";
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    CacheEntry? entry;
                    try { entry = Decode((byte[])reader[0]); }
                    catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException) { continue; }
                    if (entry != null && !string.IsNullOrEmpty(entry.FilePath)) contents.Load(entry);
                }
            }
            return (contents, ReadGeneration(db));
        }

        /// <summary>
        /// The full record behind an index row, or null when the row has since been replaced or
        /// removed (by this process's save or another process).
        /// </summary>
        private static CacheEntry? Materialize(CacheEntry entry)
        {
            if (!entry.IsIndex) return entry;
            byte[]? blob;
            try
            {
                lock (DbLock)
                {
                    if (Connect(create: false) is not { } db) return null;
                    if (_recordQuery == null)
                    {
                        _recordQuery = db.CreateCommand();
                        _recordQuery.CommandText = "SELECT data FROM entries WHERE key = $key AND write_id = $id";
                        _recordQuery.Parameters.Add("$key", SqliteType.Text);
                        _recordQuery.Parameters.Add("$id", SqliteType.Blob);
                    }
                    _recordQuery.Transaction = ReadBurst(db);
                    _recordQuery.Parameters[0].Value = Key(entry.FilePath);
                    _recordQuery.Parameters[1].Value = entry.StoreWriteId.ToByteArray();
                    blob = _recordQuery.ExecuteScalar() as byte[];
                }
                return blob == null ? null : Decode(blob);
            }
            catch
            {
                lock (DbLock) EndReadBurst();
                return null;
            }
        }

        // A row's record is its JSON, Brotli-compressed, behind a 4-byte little-endian length.
        private static byte[] Encode(CacheEntry entry)
        {
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(entry, RowJson);
            byte[] output = new byte[4 + BrotliEncoder.GetMaxCompressedLength(json.Length)];
            BinaryPrimitives.WriteInt32LittleEndian(output, json.Length);
            if (!BrotliEncoder.TryCompress(json, output.AsSpan(4), out int written, quality: 1, window: 16))
                throw new InvalidDataException("A scan cache record could not be compressed.");
            return output.AsSpan(0, 4 + written).ToArray();
        }

        private static CacheEntry? Decode(byte[] blob)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(blob);
            if (length < 0 || length > 64 * 1024 * 1024) throw new InvalidDataException("A scan cache record is damaged.");
            byte[] json = new byte[length];
            if (!BrotliDecoder.TryDecompress(blob.AsSpan(4), json, out int written) || written != length)
                throw new InvalidDataException("A scan cache record is damaged.");
            return JsonSerializer.Deserialize<CacheEntry>(json, RowJson);
        }

        private static void WriteRows(SqliteConnection db, SqliteTransaction transaction, IEnumerable<CacheEntry> stored, IEnumerable<string> deleted)
        {
            using (var delete = db.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM entries WHERE key = $key";
                var key = delete.Parameters.Add("$key", SqliteType.Text);
                foreach (var path in deleted)
                {
                    key.Value = Key(path);
                    delete.ExecuteNonQuery();
                }
            }

            long seq;
            using (var max = db.CreateCommand())
            {
                max.Transaction = transaction;
                max.CommandText = "SELECT IFNULL(MAX(seq), 0) FROM entries";
                seq = (long)max.ExecuteScalar()!;
            }

            using var insert = db.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT OR REPLACE INTO entries (key, path, seq, size, mtime, write_id, fingerprint, rules, status, rate, analysis_rate, data)
                VALUES ($key, $path, $seq, $size, $mtime, $id, $fingerprint, $rules, $status, $rate, $analysisRate, $data)
                """;
            // Untyped parameters: each binds as its value's type (INTEGER, TEXT or BLOB).
            var p = new[] { "$key", "$path", "$seq", "$size", "$mtime", "$id", "$fingerprint", "$rules", "$status", "$rate", "$analysisRate", "$data" }
                .Select(name => insert.Parameters.Add(new SqliteParameter { ParameterName = name })).ToArray();
            foreach (var entry in stored)
            {
                p[0].Value = Key(entry.FilePath);
                p[1].Value = entry.FilePath;
                p[2].Value = ++seq;
                p[3].Value = entry.FileSizeBytes;
                p[4].Value = entry.LastWriteUtc.Ticks;
                p[5].Value = entry.StoreWriteId.ToByteArray();
                p[6].Value = (object?)entry.SettingsFingerprint ?? DBNull.Value;
                p[7].Value = entry.RulesRevision;
                p[8].Value = entry.Status;
                p[9].Value = entry.SampleRate;
                p[10].Value = entry.AnalysisSampleRate;
                p[11].Value = Encode(entry);
                insert.ExecuteNonQuery();
            }

            // Oldest stored first, as the in-memory order evicts.
            using var trim = db.CreateCommand();
            trim.Transaction = transaction;
            trim.CommandText = "DELETE FROM entries WHERE seq <= (SELECT seq FROM entries ORDER BY seq DESC LIMIT 1 OFFSET $max)";
            trim.Parameters.AddWithValue("$max", MaxCacheEntries);
            trim.ExecuteNonQuery();
        }

        /// <summary>
        /// Imports a single-document cache from an earlier build into an empty database, once per
        /// version of that file. Returns true when the file was too large to read.
        /// </summary>
        private static bool ImportPreviousCache()
        {
            string? source = File.Exists(PreviousCacheFile) ? PreviousCacheFile : File.Exists(LegacyCacheFile) ? LegacyCacheFile : null;
            if (source == null) return false;
            var info = new FileInfo(source);
            string stamp = info.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":"
                + info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (Open(create: false) is { } existing && (HasRows(existing) || ReadMeta(existing, "imported") == stamp)) return false;

            var entries = CompressedJsonStore.LoadBounded<List<CacheEntry>>(source, MaxCacheSizeBytes,
                MaxCompressedCacheSizeBytes, MaxDecompressedCacheBytes, out bool sizeLimitExceeded);
            if (sizeLimitExceeded) return true;
            if (entries == null || entries.Any(e => e == null)) return false; // left untouched; scans run uncached until it is replaced

            using var fence = SharedFileWriteLock.Acquire(CacheFile);
            var db = Open(create: true)!;
            if (HasRows(db)) return false;
            // A leading entry with no path carries the generation. Older readers ignore it.
            Guid generation = entries.FirstOrDefault() is { FilePath.Length: 0 } marker ? marker.StoreGeneration : Guid.Empty;
            var contents = new CacheContents();
            foreach (var entry in entries.TakeLast(MaxCacheEntries))
                if (!string.IsNullOrEmpty(entry.FilePath))
                {
                    if (entry.StoreWriteId == Guid.Empty) entry.StoreWriteId = Guid.NewGuid();
                    contents.Store(entry);
                }
            using var transaction = db.BeginTransaction();
            WriteRows(db, transaction, contents.InOrder(), []);
            if (generation != Guid.Empty) WriteMeta(db, transaction, "generation", generation.ToString());
            WriteMeta(db, transaction, "imported", stamp);
            transaction.Commit();
            return false;
        }

        private static bool HasRows(SqliteConnection db)
        {
            using var command = db.CreateCommand();
            command.CommandText = "SELECT EXISTS (SELECT 1 FROM entries)";
            return (long)command.ExecuteScalar()! != 0;
        }

        private static void ApplyChanges(CacheContents contents, IEnumerable<CacheChange> changes)
        {
            foreach (var change in changes.OrderBy(change => change.Revision))
            {
                var entry = change.Entry;
                if (!change.Remove)
                    contents.Store(entry);
                else if (contents.Entries.TryGetValue(entry.FilePath, out var existing)
                    && (entry.StoreWriteId != Guid.Empty || existing.StoreWriteId != Guid.Empty
                        ? existing.StoreWriteId == entry.StoreWriteId
                        : existing.FileSizeBytes == entry.FileSizeBytes && existing.LastWriteUtc == entry.LastWriteUtc
                          && existing.RulesRevision == entry.RulesRevision && existing.SettingsFingerprint == entry.SettingsFingerprint))
                    contents.Remove(entry.FilePath);
            }
        }

        public static bool TryGet(string filePath, long fileSizeBytes, DateTime lastWriteUtc, out AudioFileInfo? result)
        {
            return TryGet(filePath, fileSizeBytes, lastWriteUtc, settingsFingerprint: null, out result);
        }

        public static bool TryGet(string filePath, long fileSizeBytes, DateTime lastWriteUtc, IAnalysisSettings settings, out AudioFileInfo? result)
        {
            ArgumentNullException.ThrowIfNull(settings);
            var settingsFingerprint = AnalysisSettingsSnapshot.From(settings).CacheFingerprint;
            return TryGet(filePath, fileSizeBytes, lastWriteUtc, settingsFingerprint, out result);
        }

        /// <summary>
        /// Cache lookup with a pre-computed settings fingerprint. Prefer this in batch scans:
        /// <see cref="AnalysisSettingsSnapshot.CacheFingerprint"/> is a computed property that
        /// builds ~20 interpolated strings and a string.Join on every read, and the value is
        /// identical for every file in a batch — so the IAnalysisSettings overload rebuilt it
        /// once per file, twice (lookup and store).
        /// </summary>
        public static bool TryGet(string filePath, long fileSizeBytes, DateTime lastWriteUtc, string? settingsFingerprint, out AudioFileInfo? result)
        {
            result = null;
            CacheEntry? indexed;
            lock (CacheLock)
            {
                if (!_cache.TryGetValue(filePath, out indexed)) return false;
                if (indexed.FileSizeBytes != fileSizeBytes ||
                    indexed.LastWriteUtc != lastWriteUtc)
                {
                    _contents.Remove(filePath);
                    Pending[filePath] = new(++_revision, indexed, Remove: true);
                    return false;
                }
                if (!string.IsNullOrEmpty(settingsFingerprint) &&
                    !string.Equals(indexed.SettingsFingerprint, settingsFingerprint, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            // Writers replace entries. Read, validate and copy the selected snapshot outside the lock.
            var entry = Materialize(indexed);
            if (entry == null) return false;
            if (IsTransientError(entry.Status, entry.ErrorMessage) || !HasReusableEvidence(entry.AiEvidenceReport)
                || !RulesAreCurrent(entry, filePath)) return false;
            if ((entry.TrueHd != null || TrueHdAudio.IsRaw(filePath) || TrueHdAudio.IsContainer(filePath))
                && entry.TrueHdSelection != TrueHdAudio.GetSelection(filePath)) return false;
            if (DolbyAudioService.IsCandidate(filePath) && entry.DolbyAudio?.DetectorRevision != DolbyAudioAnalysis.CurrentRevision) return false;
            if (entry.DolbyAudio?.VerifiedToolsUnavailable == true && FfmpegToolService.FindVerifiedProbe() != null) return false;
            if (entry.AudioDefects is { } defects)
            {
                try { AudioDefectScanner.Validate(defects); }
                catch (InvalidDataException) { return false; }
            }
            result = entry.ToAudioFileInfo();
            return true;
        }

        /// <summary>
        /// Roughly how many of these files a scan would have to analyze rather than serve from the
        /// cache. Looks at up to 400 evenly spaced paths and scales the miss rate, so a rescan of a
        /// library that is already cached is recognised without reading every file's timestamp.
        /// A hit here can still miss at scan time (extra validity rules, and AI evidence, which the
        /// index does not hold), which only makes the figure a slight underestimate.
        /// </summary>
        public static int EstimateUncachedCount(IReadOnlyList<string> paths, string? settingsFingerprint, bool cacheEnabled)
        {
            if (paths.Count == 0) return 0;
            if (!cacheEnabled) return paths.Count;
            int sample = Math.Min(paths.Count, 400), misses = 0;
            for (int i = 0; i < sample; i++)
            {
                string path = paths[(int)((long)i * paths.Count / sample)];
                if (!IsCachedAndCurrent(path, settingsFingerprint)) misses++;
            }
            return (int)Math.Ceiling(paths.Count * (double)misses / sample);
        }

        /// <summary>
        /// File size plus whether the scan will answer it from the cache, from one stat and the
        /// in-memory index (no row is decoded). For time-left estimates; false if the file is unreadable.
        /// </summary>
        public static bool TryProfile(string path, string? settingsFingerprint, bool cacheEnabled, out long bytes, out bool cached)
        {
            bytes = 0; cached = false;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return false;
                bytes = info.Length;
                cached = cacheEnabled && IsCachedAndCurrent(path, info, settingsFingerprint);
                return true;
            }
            catch { return false; }
        }

        private static bool IsCachedAndCurrent(string path, string? settingsFingerprint)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists && IsCachedAndCurrent(path, info, settingsFingerprint);
            }
            catch { return false; }
        }

        private static bool IsCachedAndCurrent(string path, FileInfo info, string? settingsFingerprint)
        {
            try
            {
                lock (CacheLock)
                {
                    return _cache.TryGetValue(path, out var entry)
                        && entry.FileSizeBytes == info.Length
                        && entry.LastWriteUtc == info.LastWriteTimeUtc
                        && HasReusableEvidence(entry.AiEvidenceReport)
                        && RulesAreCurrent(entry, path)
                        && (string.IsNullOrEmpty(settingsFingerprint)
                            || string.Equals(entry.SettingsFingerprint, settingsFingerprint, StringComparison.Ordinal));
                }
            }
            catch { return false; }
        }

        public static void Set(AudioFileInfo info)
        {
            Set(info, settingsFingerprint: null);
        }

        public static void Set(AudioFileInfo info, IAnalysisSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            var settingsFingerprint = AnalysisSettingsSnapshot.From(settings).CacheFingerprint;
            Set(info, settingsFingerprint);
        }

        /// <summary>Cache store with a pre-computed settings fingerprint — see the TryGet overload.</summary>
        public static void Set(AudioFileInfo info, string? settingsFingerprint)
        {
            Set(info, settingsFingerprint, fileSizeBytes: null, lastWriteUtc: null);
        }

        /// <summary>
        /// Cache store that reuses a stat the caller already took. The batch scanner stats every
        /// file for the cache lookup, so re-running FileInfo here doubled the syscalls per file.
        /// </summary>
        public static void Set(AudioFileInfo info, string? settingsFingerprint, long? fileSizeBytes, DateTime? lastWriteUtc)
        {
            if (string.IsNullOrEmpty(info.FilePath)) return;
            if (IsTransientError((int)info.Status, info.ErrorMessage) || !HasReusableEvidence(info.AiEvidenceReport))
            {
                Invalidate(info.FilePath, settingsFingerprint);
                return;
            }
            try
            {
                long size;
                DateTime written;
                if (fileSizeBytes.HasValue && lastWriteUtc.HasValue)
                {
                    size = fileSizeBytes.Value;
                    written = lastWriteUtc.Value;
                }
                else
                {
                    var fi = new FileInfo(info.FilePath);
                    if (!fi.Exists) return;
                    size = fi.Length;
                    written = fi.LastWriteTimeUtc;
                }
                var entry = CacheEntry.FromAudioFileInfo(info, size, written, settingsFingerprint);
                entry.StoreWriteId = Guid.NewGuid();
                EnsureLoaded();
                lock (CacheLock)
                {
                    string? evicted = _contents.Store(entry);
                    if (evicted != null && Pending.TryGetValue(evicted, out var old) && !old.Remove)
                        Pending.Remove(evicted);
                    Pending[entry.FilePath] = new(++_revision, entry, Remove: false);
                }
            }
            catch { }
        }

        internal static void InvalidateSource(AudioFileStamp source)
        {
            lock (CacheLock)
            {
                if (!_cache.TryGetValue(source.Path, out var existing) || existing.FileSizeBytes != source.Length
                    || existing.LastWriteUtc != source.LastWriteUtc) return;
                _contents.Remove(source.Path);
                Pending[source.Path] = new(++_revision, existing, Remove: true);
            }
        }

        private static void Invalidate(string filePath, string? settingsFingerprint)
        {
            EnsureLoaded();
            lock (CacheLock)
            {
                if (!_cache.TryGetValue(filePath, out var existing)
                    || !string.Equals(existing.SettingsFingerprint, settingsFingerprint, StringComparison.Ordinal)) return;
                _contents.Remove(filePath);
                Pending[filePath] = new(++_revision, existing, Remove: true);
            }
        }

        /// <summary>Persists pending entries and returns the failure, or null on success.</summary>
        public static Exception? SaveToDisk()
        {
            EnsureLoaded();
            lock (PersistenceLock)
            {
              for (int attempt = 0; ; attempt++)
              {
                CacheChange[] pending;
                long revision;
                Guid generation;
                lock (CacheLock)
                {
                    if (Pending.Count == 0) return null;
                    pending = Pending.Values.ToArray();
                    revision = _revision;
                    generation = _generation;
                }
                try
                {
                    using var fence = SharedFileWriteLock.Acquire(CacheFile);
                    lock (DbLock)
                    {
                        var db = Open(create: true)!;
                        var (contents, diskGeneration) = ReadIndex(db);
                        if (diskGeneration != generation)
                        {
                            Publish(contents, diskGeneration, discardAllPending: true, revision);
                            return null;
                        }
                        ApplyChanges(contents, pending);
                        using (var transaction = db.BeginTransaction())
                        {
                            WriteRows(db, transaction, contents.InOrder().Where(e => contents.Stored.Contains(e.FilePath)), contents.Deleted);
                            transaction.Commit();
                        }
                        contents.Compact();
                        Publish(contents, generation, discardAllPending: false, revision);
                        return null;
                    }
                }
                catch (Exception ex) when (attempt == 0 && IsDamaged(ex))
                {
                    // Set the damaged file aside and write the pending rows to a new one.
                    bool moved;
                    lock (DbLock) moved = Quarantine(ex);
                    if (!moved) return ex;
                }
                catch (Exception ex) { return ex; }
              }
            }
        }

        private static void Publish(CacheContents contents, Guid generation, bool discardAllPending, long revision, bool reloadAfter = false)
        {
            lock (CacheLock)
            {
                if (discardAllPending)
                    Pending.Clear();
                else
                {
                    foreach (var item in Pending.ToArray())
                        if (item.Value.Revision <= revision) Pending.Remove(item.Key);
                    ApplyChanges(contents, Pending.Values);
                }
                _contents = contents;
                _generation = generation;
                _cacheSkipped = false;
                Volatile.Write(ref _loaded, !reloadAfter || Pending.Count > 0);
            }
        }

        /// <summary>
        /// Writes the cache to <paramref name="destPath"/> as readable, indented plain JSON.
        /// The cache database can't be opened in a text editor — this backs the Settings
        /// "Edit Cache" action, paired with <see cref="ImportPlainJson"/>.
        /// </summary>
        public static bool ExportPlainJson(string destPath)
        {
            EnsureLoaded();
            try
            {
                // Read from the database, not this process's index: that index misses rows another
                // process (the CLI, a second window) saved since it loaded, and an import replaces
                // the whole database, so anything left out here would be deleted by the edit.
                List<CacheEntry> entries;
                lock (PersistenceLock)
                {
                    CacheContents contents;
                    Guid generation;
                    lock (DbLock)
                        (contents, generation) = Open(create: false) is { } db ? ReadRecords(db) : (new CacheContents(), Guid.Empty);
                    lock (CacheLock)
                    {
                        // This process's unsaved results, unless the cache was cleared under it.
                        if (generation == _generation) ApplyChanges(contents, Pending.Values);
                        entries = contents.InOrder().ToList();
                    }
                }
                var options = new JsonSerializerOptions
                {
                    WriteIndented = true,
                    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
                };
                using var output = File.Create(destPath);
                JsonSerializer.Serialize(output, entries, options);
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Replaces the cache with the contents of a plain-JSON file previously produced by
        /// <see cref="ExportPlainJson"/>, then persists it. A file that no longer parses is
        /// rejected outright rather than partially applied, so a bad hand-edit leaves the existing
        /// cache intact instead of shredding it.
        /// </summary>
        public static bool ImportPlainJson(string srcPath) => ImportPlainJson(srcPath, out _);

        public static bool ImportPlainJson(string srcPath, out bool persistenceFailed)
        {
            persistenceFailed = false;
            try
            {
                var entries = CompressedJsonStore.LoadBounded<List<CacheEntry>>(srcPath, long.MaxValue,
                    MaxCompressedCacheSizeBytes, MaxDecompressedCacheBytes, out _);
                if (entries == null) return false;

                var candidate = new CacheContents();
                foreach (var entry in entries.TakeLast(MaxCacheEntries))
                {
                    if (entry == null) return false;
                    if (!string.IsNullOrEmpty(entry.FilePath))
                    {
                        entry.StoreWriteId = Guid.NewGuid();
                        candidate.Store(entry);
                    }
                }
                persistenceFailed = !Replace(candidate);
                return !persistenceFailed;
            }
            catch { return false; }
        }

        public static void Clear() => TryClear();

        /// <summary>Removes every scan result and audio fingerprint and gives the freed space back to the disk.</summary>
        public static bool TryClear() => Replace(new CacheContents(), reloadAfter: true, clear: true);

        private static bool Replace(CacheContents candidate, bool reloadAfter = false, bool clear = false)
        {
            lock (PersistenceLock)
            {
                long revision;
                lock (CacheLock) revision = _revision;
                for (int attempt = 0; ; attempt++)
                try
                {
                    using var fence = SharedFileWriteLock.Acquire(CacheFile);
                    Guid generation = Guid.NewGuid();
                    lock (DbLock)
                    {
                        var db = Open(create: true)!;
                        using (var transaction = db.BeginTransaction())
                        {
                            Execute(db, "DELETE FROM entries", transaction);
                            if (clear) Execute(db, "DELETE FROM fingerprints", transaction);
                            WriteRows(db, transaction, candidate.InOrder(), []);
                            WriteMeta(db, transaction, "generation", generation.ToString());
                            transaction.Commit();
                        }
                        // Deleted rows only become free pages inside the file; VACUUM shrinks it.
                        // Optional: another process reading at this moment makes it fail, and the
                        // space is then reused by later saves instead.
                        if (clear)
                            try { Execute(db, "VACUUM"); } catch (SqliteException) { }
                    }
                    // The cache was replaced on purpose: an earlier build's copy is stale now.
                    foreach (var old in new[] { PreviousCacheFile, LegacyCacheFile })
                        try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    candidate.Compact();
                    Publish(candidate, generation, discardAllPending: false, revision, reloadAfter);
                    return true;
                }
                catch (Exception ex) when (attempt == 0 && IsDamaged(ex))
                {
                    // A damaged file is replaced rather than repaired, which is what a clear wants anyway.
                    bool moved;
                    lock (DbLock) moved = Quarantine(ex);
                    if (!moved) return false;
                }
                catch { return false; }
            }
        }

        /// <summary>
        /// On-disk size of the cache, including an earlier build's single-document copy that is
        /// still on disk, so Settings reports everything a clear would free.
        /// </summary>
        public static long GetCacheSizeBytes()
        {
            long total = 0;
            foreach (var path in new[] { PreviousCacheFile, LegacyCacheFile })
            {
                try { if (File.Exists(path)) total += new FileInfo(path).Length; }
                catch { }
            }
            try
            {
                lock (DbLock)
                {
                    // Fingerprints live in the same file, so they count even when no scan result does.
                    if (Open(create: false) is { } db && (HasRows(db) || HasFingerprints(db)))
                        foreach (var path in new[] { CacheFile, CacheFile + "-journal" })
                            if (File.Exists(path)) total += new FileInfo(path).Length;
                }
            }
            catch { }
            return total;
        }

        // ── Fingerprints for audio-match duplicate detection ──

        /// <summary>A stored Chromaprint fingerprint for this exact file version, or null.</summary>
        internal static uint[]? TryGetFingerprint(string filePath, long fileSizeBytes, DateTime lastWriteUtc)
        {
            try
            {
                lock (DbLock)
                {
                    if (Open(create: false) is not { } db) return null;
                    using var command = db.CreateCommand();
                    command.CommandText = "SELECT data FROM fingerprints WHERE key = $key AND size = $size AND mtime = $mtime";
                    command.Parameters.AddWithValue("$key", Key(filePath));
                    command.Parameters.AddWithValue("$size", fileSizeBytes);
                    command.Parameters.AddWithValue("$mtime", lastWriteUtc.Ticks);
                    if (command.ExecuteScalar() is not byte[] data || data.Length % 4 != 0) return null;
                    var values = new uint[data.Length / 4];
                    for (int i = 0; i < values.Length; i++) values[i] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i * 4));
                    return values;
                }
            }
            catch { return null; }
        }

        internal static void SetFingerprint(string filePath, long fileSizeBytes, DateTime lastWriteUtc, uint[] fingerprint)
        {
            try
            {
                byte[] data = new byte[fingerprint.Length * 4];
                for (int i = 0; i < fingerprint.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i * 4), fingerprint[i]);
                lock (DbLock)
                {
                    var db = Open(create: true)!;
                    using var command = db.CreateCommand();
                    command.CommandText = "INSERT OR REPLACE INTO fingerprints (key, size, mtime, data) VALUES ($key, $size, $mtime, $data)";
                    command.Parameters.AddWithValue("$key", Key(filePath));
                    command.Parameters.AddWithValue("$size", fileSizeBytes);
                    command.Parameters.AddWithValue("$mtime", lastWriteUtc.Ticks);
                    command.Parameters.AddWithValue("$data", data);
                    command.ExecuteNonQuery();
                    if (++_fingerprintWrites % FingerprintTrimInterval == 0) TrimFingerprints(db);
                }
            }
            catch { /* A fingerprint that is not kept is computed again next time. */ }
        }

        // About 4 KB each, so the same cap as scan results bounds the table near 200 MB. Rows of
        // renamed or deleted files are never looked up again and age out through this trim.
        private const int MaxFingerprints = MaxCacheEntries;
        private const int FingerprintTrimInterval = 64;
        private static int _fingerprintWrites;

        /// <summary>
        /// Keeps the newest <see cref="MaxFingerprints"/> rows. INSERT OR REPLACE gives a rewritten
        /// row a new rowid, so rowid order is write order.
        /// </summary>
        // Rowid order is only approximate after a VACUUM (the table has no INTEGER PRIMARY KEY);
        // add a seq column like the entries table has if exact age order ever matters.
        private static void TrimFingerprints(SqliteConnection db)
        {
            using var trim = db.CreateCommand();
            trim.CommandText = "DELETE FROM fingerprints WHERE rowid <= (SELECT rowid FROM fingerprints ORDER BY rowid DESC LIMIT 1 OFFSET $max)";
            trim.Parameters.AddWithValue("$max", MaxFingerprints);
            trim.ExecuteNonQuery();
        }

        private static bool HasFingerprints(SqliteConnection db)
        {
            using var command = db.CreateCommand();
            command.CommandText = "SELECT EXISTS (SELECT 1 FROM fingerprints)";
            return (long)command.ExecuteScalar()! != 0;
        }

        /// <summary>Forgets in-memory state and closes the database, as a restart would. For tests.</summary>
        internal static void ResetForTests()
        {
            lock (PersistenceLock)
            lock (DbLock)
            {
                EndReadBurst();
                _recordQuery?.Dispose();
                _recordQuery = null;
                _db?.Dispose();
                _db = null;
                lock (CacheLock)
                {
                    Pending.Clear();
                    _contents = new CacheContents();
                    _generation = Guid.Empty;
                    _cacheSkipped = false;
                    Volatile.Write(ref _loaded, false);
                }
            }
        }

        private class CacheEntry
        {
            /// <summary>
            /// True for a row read from the database's index columns only: the identity, stamp and
            /// rule fields are set and everything else is default until <see cref="Materialize"/>.
            /// </summary>
            [JsonIgnore] public bool IsIndex { get; init; }

            /// <summary>An index-only copy, so a saved row stops holding its full record in memory.</summary>
            public CacheEntry ToIndex() => IsIndex ? this : new CacheEntry
            {
                IsIndex = true,
                FilePath = FilePath,
                FileSizeBytes = FileSizeBytes,
                LastWriteUtc = LastWriteUtc,
                StoreWriteId = StoreWriteId,
                SettingsFingerprint = SettingsFingerprint,
                RulesRevision = RulesRevision,
                Status = Status,
                SampleRate = SampleRate,
                AnalysisSampleRate = AnalysisSampleRate
            };

            public Guid StoreGeneration { get; set; }
            public Guid StoreWriteId { get; set; }
            public string FilePath { get; set; } = "";
            public long FileSizeBytes { get; set; }
            public DateTime LastWriteUtc { get; set; }
            public string? SettingsFingerprint { get; set; }
            public int RulesRevision { get; set; }

            // Core analysis results
            public int Status { get; set; }
            public string? Artist { get; set; }
            public string? Title { get; set; }
            public string? Album { get; set; }
            public string? FileName { get; set; }
            public string? FolderPath { get; set; }
            public int SampleRate { get; set; }
            public int AnalysisSampleRate { get; set; }
            public int BitsPerSample { get; set; }
            public string? Duration { get; set; }
            public double DurationSeconds { get; set; }
            public string? FileSize { get; set; }
            public int ReportedBitrate { get; set; }
            public int ActualBitrate { get; set; }
            public int EstimatedSourceBitrate { get; set; }
            public string? Extension { get; set; }
            public int EffectiveFrequency { get; set; }
            public double CutoffDropDb { get; set; }
            public double MdctPeakRatio { get; set; }
            public string? MdctHypothesis { get; set; }
            public QualityEvidence? QualityEvidence { get; set; }
            public TrueHdAnalysis? TrueHd { get; set; }
            public DolbyAudioAnalysis? DolbyAudio { get; set; }
            public TrueHdSelection? TrueHdSelection { get; set; }
            public int MdctBestOffset { get; set; }
            public int Channels { get; set; }
            public DateTime DateModified { get; set; }
            public DateTime DateCreated { get; set; }

            // Clipping
            public bool HasClipping { get; set; }
            public double ClippingPercentage { get; set; }
            public long ClippingSamples { get; set; }
            public double MaxSampleLevel { get; set; }
            public double MaxSampleLevelDb { get; set; }
            public bool HasScaledClipping { get; set; }
            public double ScaledClippingPercentage { get; set; }

            // BPM / Replay Gain
            public int Bpm { get; set; }
            public double? ReportedBpm { get; set; }
            public BpmAnalysisResult? TempoAnalysis { get; set; }
            public AudioIntegrityResult? Integrity { get; set; }
            public AudioDefectResult? AudioDefects { get; set; }
            public double ReplayGain { get; set; }
            public bool HasReplayGain { get; set; }
            public int Frequency { get; set; }

            // MQA
            public bool IsMqa { get; set; }
            public bool IsMqaStudio { get; set; }
            public string? MqaOriginalSampleRate { get; set; }
            public string? MqaEncoder { get; set; }
            public ResolutionEvidence? Resolution { get; set; }
            public HdcdResult? Hdcd { get; set; }
            public SpatialMotionResult? SpatialMotion { get; set; }

            // AI detection
            public bool IsAiGenerated { get; set; }
            public string? AiSource { get; set; }
            public List<string>? AiSources { get; set; }
            public double AiConfidence { get; set; }
            public AiDetectionReport? AiEvidenceReport { get; set; }
            public bool ExperimentalAiSuspicious { get; set; }
            public double ExperimentalAiConfidence { get; set; }
            public List<string>? ExperimentalAiFlags { get; set; }

            // Other
            public bool HasAlbumCover { get; set; }
            public bool IsAlac { get; set; }
            public string? ContainerCodec { get; set; }
            public string? CodecProfile { get; set; }
            public string? ActualFormat { get; set; }
            public string? ErrorMessage { get; set; }

            // Silence
            public double LeadingSilenceMs { get; set; }
            public double TrailingSilenceMs { get; set; }
            public int MidTrackSilenceGaps { get; set; }
            public double TotalMidSilenceMs { get; set; }
            public bool HasExcessiveSilence { get; set; }

            /// <summary>Null in entries stored before this existed; their settings key says what was off.</summary>
            public string[]? ChecksNotRun { get; set; }
            private string[] SwitchedOffChecks() => SettingsFingerprint is not { Length: > 0 } key ? [] :
                new[] { ("clip", "clipping"), ("silence", "silence"), ("fakeStereo", "fakeStereo"), ("mqa", "mqa") }
                    .Where(check => key.Contains($"|{check.Item1}=0|", StringComparison.Ordinal)).Select(check => check.Item2).ToArray();

            // Dynamic Range
            public double DynamicRange { get; set; }
            public bool HasDynamicRange { get; set; }

            // Fake Stereo
            public bool IsFakeStereo { get; set; }
            public string? FakeStereoType { get; set; }
            public double StereoCorrelation { get; set; }

            // True Peak / LUFS
            public double TruePeakDbTP { get; set; }
            public bool HasTruePeak { get; set; }
            public double IntegratedLufs { get; set; }
            public bool HasLufs { get; set; }
            public double LoudnessRange { get; set; }
            public bool HasLoudnessRange { get; set; }
            public int TrackNumber { get; set; }
            public int DiscNumber { get; set; }

            // CD Rip Checker (cambia score for the log next to this file)
            //
            // Always serialized. The serializer's DefaultIgnoreCondition is WhenWritingDefault,
            // which compares against the TYPE default (0), not this initializer — so a genuine
            // worst-case score of 0 was omitted and came back as -1 ("no rip log") on reload,
            // while -1 was the only value actually written. Exactly inverted.
            [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
            public int RipLogScore { get; set; } = -1;
            public string? RipLogVerdict { get; set; }
            public bool HasRipLog { get; set; }

            public AudioFileInfo ToAudioFileInfo()
            {
                var info = BuildAudioFileInfo();
                info.SetChecksNotRun(ChecksNotRun ?? SwitchedOffChecks());
                // Entries from builds that used SH Labs may still carry its record. That service is
                // no longer used, so its old verdict must not keep deciding the AI column.
                info.AiEvidenceReport.Evidence.RemoveAll(e => e.DetectorId == "shlabs");
                return info;
            }

            private AudioFileInfo BuildAudioFileInfo()
            {
                return new AudioFileInfo
                {
                    Status = (AudioStatus)Status,
                    Artist = Artist ?? "",
                    Title = Title ?? "",
                    Album = Album ?? "",
                    FileName = FileName ?? "",
                    FilePath = FilePath,
                    FolderPath = FolderPath ?? "",
                    SampleRate = SampleRate,
                    AnalysisSampleRate = AnalysisSampleRate,
                    BitsPerSample = BitsPerSample,
                    Duration = Duration ?? "",
                    DurationSeconds = DurationSeconds,
                    FileSize = FileSize ?? "",
                    FileSizeBytes = FileSizeBytes,
                    ReportedBitrate = ReportedBitrate,
                    ActualBitrate = ActualBitrate,
                    EstimatedSourceBitrate = EstimatedSourceBitrate,
                    Extension = Extension ?? "",
                    EffectiveFrequency = EffectiveFrequency,
                    CutoffDropDb = CutoffDropDb,
                    MdctPeakRatio = MdctPeakRatio,
                    MdctHypothesis = MdctHypothesis ?? "",
                    MdctBestOffset = MdctBestOffset,
                    Channels = Channels,
                    DateModified = DateModified,
                    DateCreated = DateCreated,
                    HasClipping = HasClipping,
                    ClippingPercentage = ClippingPercentage,
                    ClippingSamples = ClippingSamples,
                    MaxSampleLevel = MaxSampleLevel,
                    MaxSampleLevelDb = MaxSampleLevelDb,
                    HasScaledClipping = HasScaledClipping,
                    ScaledClippingPercentage = ScaledClippingPercentage,
                    Bpm = Bpm,
                    ReportedBpm = ReportedBpm,
                    TempoAnalysis = TempoAnalysis,
                    Integrity = Integrity,
                    AudioDefects = AudioDefects?.Copy(),
                    ReplayGain = ReplayGain,
                    HasReplayGain = HasReplayGain,
                    Frequency = Frequency,
                    IsMqa = IsMqa,
                    IsMqaStudio = IsMqaStudio,
                    MqaOriginalSampleRate = MqaOriginalSampleRate ?? "",
                    MqaEncoder = MqaEncoder ?? "",
                    Resolution = Resolution is { } resolution ? resolution with { } : null,
                    Hdcd = Hdcd is { } hdcd ? hdcd with { } : null,
                    SpatialMotion = SpatialMotion is { } spatialMotion ? spatialMotion with { } : null,
                    IsAiGenerated = IsAiGenerated,
                    AiSource = AiSource ?? "",
                    AiSources = AiSources is null ? new() : new(AiSources),
                    AiConfidence = AiConfidence,
                    AiEvidenceReport = AiEvidenceReport?.Copy() ?? new(),
                    QualityEvidence = QualityEvidence?.Copy(),
                    TrueHd = TrueHd?.Copy(),
                    DolbyAudio = DolbyAudio?.Copy(),
                    TrueHdSelection = TrueHdSelection,
                    ExperimentalAiSuspicious = ExperimentalAiSuspicious,
                    ExperimentalAiConfidence = ExperimentalAiConfidence,
                    ExperimentalAiFlags = ExperimentalAiFlags is null ? new() : new(ExperimentalAiFlags),
                    HasAlbumCover = HasAlbumCover,
                    IsAlac = IsAlac,
                    ContainerCodec = ContainerCodec ?? "",
                    CodecProfile = CodecProfile ?? "",
                    ActualFormat = ActualFormat ?? "",
                    ErrorMessage = ErrorMessage ?? "",
                    LeadingSilenceMs = LeadingSilenceMs,
                    TrailingSilenceMs = TrailingSilenceMs,
                    MidTrackSilenceGaps = MidTrackSilenceGaps,
                    TotalMidSilenceMs = TotalMidSilenceMs,
                    HasExcessiveSilence = HasExcessiveSilence,
                    DynamicRange = DynamicRange,
                    HasDynamicRange = HasDynamicRange,
                    IsFakeStereo = IsFakeStereo,
                    FakeStereoType = FakeStereoType ?? "",
                    StereoCorrelation = StereoCorrelation,
                    TruePeakDbTP = TruePeakDbTP,
                    HasTruePeak = HasTruePeak,
                    IntegratedLufs = IntegratedLufs,
                    HasLufs = HasLufs,
                    LoudnessRange = LoudnessRange,
                    HasLoudnessRange = HasLoudnessRange,
                    TrackNumber = TrackNumber,
                    DiscNumber = DiscNumber,
                    RipLogScore = RipLogScore,
                    RipLogVerdict = RipLogVerdict ?? "",
                    HasRipLog = HasRipLog,
                };
            }

            public static CacheEntry FromAudioFileInfo(AudioFileInfo info, long sizeBytes, DateTime lastWriteUtc, string? settingsFingerprint = null)
            {
                static string? S(string? v) => string.IsNullOrEmpty(v) ? null : v;
                return new CacheEntry
                {
                    FilePath = info.FilePath,
                    FileSizeBytes = sizeBytes,
                    LastWriteUtc = lastWriteUtc,
                    SettingsFingerprint = settingsFingerprint,
                    RulesRevision = DetectorRulesRevision,
                    Status = (int)info.Status,
                    Artist = S(info.Artist),
                    Title = S(info.Title),
                    Album = S(info.Album),
                    FileName = S(info.FileName),
                    FolderPath = S(info.FolderPath),
                    SampleRate = info.SampleRate,
                    AnalysisSampleRate = info.AnalysisSampleRate,
                    BitsPerSample = info.BitsPerSample,
                    Duration = S(info.Duration),
                    DurationSeconds = info.DurationSeconds,
                    FileSize = S(info.FileSize),
                    ReportedBitrate = info.ReportedBitrate,
                    ActualBitrate = info.ActualBitrate,
                    EstimatedSourceBitrate = info.EstimatedSourceBitrate,
                    Extension = S(info.Extension),
                    EffectiveFrequency = info.EffectiveFrequency,
                    CutoffDropDb = info.CutoffDropDb,
                    MdctPeakRatio = info.MdctPeakRatio,
                    MdctHypothesis = S(info.MdctHypothesis),
                    MdctBestOffset = info.MdctBestOffset,
                    Channels = info.Channels,
                    DateModified = info.DateModified,
                    DateCreated = info.DateCreated,
                    HasClipping = info.HasClipping,
                    ClippingPercentage = info.ClippingPercentage,
                    ClippingSamples = info.ClippingSamples,
                    MaxSampleLevel = info.MaxSampleLevel,
                    MaxSampleLevelDb = info.MaxSampleLevelDb,
                    HasScaledClipping = info.HasScaledClipping,
                    ScaledClippingPercentage = info.ScaledClippingPercentage,
                    Bpm = info.Bpm,
                    ReportedBpm = info.ReportedBpm,
                    TempoAnalysis = info.TempoAnalysis,
                    Integrity = info.Integrity,
                    AudioDefects = info.AudioDefects?.Copy(),
                    ReplayGain = info.ReplayGain,
                    HasReplayGain = info.HasReplayGain,
                    Frequency = info.Frequency,
                    IsMqa = info.IsMqa,
                    IsMqaStudio = info.IsMqaStudio,
                    MqaOriginalSampleRate = S(info.MqaOriginalSampleRate),
                    MqaEncoder = S(info.MqaEncoder),
                    Resolution = info.Resolution is { } resolution ? resolution with { } : null,
                    Hdcd = info.Hdcd is { } hdcd ? hdcd with { } : null,
                    SpatialMotion = info.SpatialMotion is { } spatialMotion ? spatialMotion with { } : null,
                    IsAiGenerated = info.IsAiGenerated,
                    AiSource = S(info.AiSource),
                    AiSources = info.AiSources?.Count > 0 ? new(info.AiSources) : null,
                    AiConfidence = info.AiConfidence,
                    AiEvidenceReport = info.AiEvidenceReport.Copy(),
                    QualityEvidence = info.QualityEvidence?.Copy(),
                    TrueHd = info.TrueHd?.Copy(),
                    DolbyAudio = info.DolbyAudio?.Copy(),
                    TrueHdSelection = info.TrueHdSelection,
                    ExperimentalAiSuspicious = info.ExperimentalAiSuspicious,
                    ExperimentalAiConfidence = info.ExperimentalAiConfidence,
                    ExperimentalAiFlags = info.ExperimentalAiFlags?.Count > 0 ? new(info.ExperimentalAiFlags) : null,
                    HasAlbumCover = info.HasAlbumCover,
                    IsAlac = info.IsAlac,
                    ContainerCodec = S(info.ContainerCodec),
                    CodecProfile = S(info.CodecProfile),
                    ActualFormat = S(info.ActualFormat),
                    ErrorMessage = S(info.ErrorMessage),
                    LeadingSilenceMs = info.LeadingSilenceMs,
                    TrailingSilenceMs = info.TrailingSilenceMs,
                    MidTrackSilenceGaps = info.MidTrackSilenceGaps,
                    TotalMidSilenceMs = info.TotalMidSilenceMs,
                    HasExcessiveSilence = info.HasExcessiveSilence,
                    ChecksNotRun = info.GetChecksNotRun(),
                    DynamicRange = info.DynamicRange,
                    HasDynamicRange = info.HasDynamicRange,
                    IsFakeStereo = info.IsFakeStereo,
                    FakeStereoType = S(info.FakeStereoType),
                    StereoCorrelation = info.StereoCorrelation,
                    TruePeakDbTP = info.TruePeakDbTP,
                    HasTruePeak = info.HasTruePeak,
                    IntegratedLufs = info.IntegratedLufs,
                    HasLufs = info.HasLufs,
                    LoudnessRange = info.LoudnessRange,
                    HasLoudnessRange = info.HasLoudnessRange,
                    TrackNumber = info.TrackNumber,
                    DiscNumber = info.DiscNumber,
                    RipLogScore = info.RipLogScore,
                    RipLogVerdict = S(info.RipLogVerdict),
                    HasRipLog = info.HasRipLog,
                };
            }
        }
    }
}
