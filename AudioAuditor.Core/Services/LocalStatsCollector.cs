using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Collects listening and analysis statistics locally.
    /// OFF by default — only collects when user explicitly opts in.
    /// All data stays on the user's PC in a single JSON file.
    /// </summary>
    public static class LocalStatsCollector
    {
        private static readonly string StatsFile = AppPaths.AppDataPath("stats.json.gz");
        internal static string StatsFilePath => StatsFile;

        // Pre-compression filename. Read once on upgrade, then deliberately LEFT IN PLACE and never
        // written to again: unlike the scan cache, listening history cannot be regenerated, so this
        // frozen copy is what a user who rolls back to an older build falls back on. Do not "clean
        // it up" — it stops a downgrade from silently zeroing someone's Wrapped stats.
        private static readonly string LegacyStatsFile = AppPaths.AppDataPath("stats.json");

        private static StatsData? _data;
        private static StatsData? _pending;
        private static readonly object _lock = new();
        private static readonly object WriteLock = new();

        // Every recorded event used to rewrite the whole file synchronously, and
        // RecordAnalysisResult runs once per analysed file on the UI thread — so a 10,000-file scan
        // meant 10,000 full serialise-and-write passes. Events now just mark the data dirty and
        // Flush() persists at the points that matter (scan end, app exit, periodic tick).
        private static bool _automaticFlushQueued;

        /// <summary>Minimum gap between automatic flushes triggered by recorded events.</summary>
        private static readonly TimeSpan AutoFlushInterval = TimeSpan.FromMinutes(2);
        private static DateTime _lastFlushAttemptUtc = DateTime.UtcNow;

        private static readonly JsonSerializerOptions SaveOptions = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
        };

        public static bool IsEnabled => AudioAuditorSettings.StatsCollectionEnabled;

        private static StatsData Data
        {
            get
            {
                if (_data == null)
                {
                    _data = Load();
                }
                return _data;
            }
        }

        // ─── Public API ───

        public static void RecordScan(int fileCount, long totalBytes)
        {
            if (!IsEnabled) return;
            lock (_lock)
            {
                var scan = new ScanEvent { Time = DateTime.Now, FileCount = fileCount, Bytes = totalBytes };
                ApplyScan(Data, scan);
                ApplyScan(Pending(scan.Time), scan);
                MarkDirty();
            }
        }

        private static StatsData Pending(DateTime time) => _pending ??= new StatsData
        {
            FirstActivityDate = time,
            LastActivityDate = time
        };

        private static void ApplyScan(StatsData data, ScanEvent scan)
        {
            data.TotalFilesScanned += scan.FileCount;
            data.TotalLibraryBytes += scan.Bytes;
            data.ScanSessionCount++;
            data.LastActivityDate = scan.Time;
            AppendEvent(data.ScanEvents, scan);
        }

        public static void RecordTrackPlayed(AudioFileInfo? track, double secondsListened)
        {
            if (!IsEnabled || track == null) return;
            lock (_lock)
            {
                var play = new PlayEvent
                {
                    Time = DateTime.Now,
                    Artist = track.Artist ?? "Unknown",
                    Title = track.DisplayTitle,
                    Album = track.Album ?? "",
                    Format = Path.GetExtension(track.FilePath)?.TrimStart('.').ToUpperInvariant() ?? "UNKNOWN",
                    Seconds = secondsListened
                };
                string key = $"{play.Artist}|{play.Title}";
                bool countArtist = !string.IsNullOrEmpty(track.Artist);
                ApplyPlay(Data, play, key, countArtist);
                ApplyPlay(Pending(play.Time), play, key, countArtist);

                MarkDirty();
            }
        }

        private static void ApplyPlay(StatsData data, PlayEvent play, string key, bool countArtist)
        {
            data.TotalListeningSeconds += play.Seconds;
            data.LastActivityDate = play.Time;
            if (!data.TrackPlayCounts.TryGetValue(key, out var track))
                data.TrackPlayCounts[key] = track = new TrackStats
                { Artist = play.Artist, Title = play.Title, Album = play.Album, Format = play.Format };
            track.PlayCount++;
            track.SecondsListened += play.Seconds;
            if (countArtist) Increment(data.ArtistPlayCounts, play.Artist);
            if (play.Album.Length > 0) Increment(data.AlbumPlayCounts, play.Album);
            Increment(data.FormatCounts, play.Format);
            AppendEvent(data.PlayEvents, play);
        }

        public static void RecordAnalysisResult(AudioFileInfo track)
        {
            if (!IsEnabled) return;
            lock (_lock)
            {
                var analysis = new AnalysisEvent
                {
                    Time = DateTime.Now,
                    Format = Path.GetExtension(track.FilePath)?.TrimStart('.').ToUpperInvariant() ?? "UNKNOWN",
                    Bitrate = track.ActualBitrate > 0 ? track.ActualBitrate : 0,
                    Lufs = track.HasLufs ? track.IntegratedLufs : null,
                    Dr = track.HasDynamicRange ? track.DynamicRange : null,
                    Clipping = track.HasClipping,
                    SampleRate = track.SampleRate,
                    BitsPerSample = track.BitsPerSample,
                    Mqa = track.IsMqa,
                    Channels = track.Channels
                };
                string? sampleRate = analysis.SampleRate > 0 ? FormatSampleRate(analysis.SampleRate) : null;
                string? bitDepth = analysis.BitsPerSample > 0 ? $"{analysis.BitsPerSample}-bit" : null;
                string? channels = analysis.Channels > 0 ? FormatChannels(analysis.Channels) : null;
                ApplyAnalysis(Data, analysis, sampleRate, bitDepth, channels);
                ApplyAnalysis(Pending(analysis.Time), analysis, sampleRate, bitDepth, channels);

                MarkDirty();
            }
        }

        private static void ApplyAnalysis(StatsData data, AnalysisEvent analysis, string? sampleRate, string? bitDepth, string? channels)
        {
            data.LastActivityDate = analysis.Time;
            Increment(data.FormatCounts, analysis.Format);
            if (analysis.Bitrate > 0) { data.BitrateSum += analysis.Bitrate; data.BitrateCount++; }
            if (analysis.Lufs is double lufs) { data.LufsSum += lufs; data.LufsCount++; }
            if (analysis.Dr is double dr) { data.DrSum += dr; data.DrCount++; }
            if (analysis.Clipping) data.ClippingDetectedCount++;
            if (analysis.Mqa) data.MqaCount++;
            data.AnalyzedFileCount++;
            if (sampleRate != null) Increment(data.SampleRateCounts, sampleRate);
            if (bitDepth != null) Increment(data.BitDepthCounts, bitDepth);
            if (channels != null) Increment(data.ChannelCounts, channels);
            AppendEvent(data.AnalysisEvents, analysis);
        }

        private static void Increment(Dictionary<string, int> counts, string key, int amount = 1)
            => counts[key] = counts.GetValueOrDefault(key) + amount;

        // Append an event, trimming the oldest if the list exceeds its cap. Keeps stats.json bounded
        // for heavy users (events are only used for date-range Wrapped views; the running aggregates
        // above remain the source of truth for All Time).
        private static void AppendEvent<T>(List<T> list, T ev)
        {
            list.Add(ev);
            if (list.Count >= MaxEventsPerKind + EventPruneBatch)
                list.RemoveRange(0, list.Count - MaxEventsPerKind);
        }

        private const int MaxEventsPerKind = 100_000;
        private const int EventPruneBatch = 1024;

        /// <summary>Labels a channel count for display (1 → "Mono", 2 → "Stereo", else "Nch").</summary>
        private static string FormatChannels(int channels) => channels switch
        {
            1 => "Mono",
            2 => "Stereo",
            _ => $"{channels}ch"
        };

        /// <summary>Formats a sample rate in Hz as a compact kHz label (e.g. 44100 → "44.1 kHz", 48000 → "48 kHz").</summary>
        private static string FormatSampleRate(int hz)
        {
            double khz = hz / 1000.0;
            string num = Math.Abs(khz - Math.Round(khz)) < 0.05
                ? ((int)Math.Round(khz)).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : khz.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            return $"{num} kHz";
        }

        public static void Reset()
        {
            lock (WriteLock) Save(reset: true);
        }

        public static StatsData GetSnapshot()
        {
            StatsData snapshot;
            lock (_lock) snapshot = Data.CopyForPersistence(MaxEventsPerKind);
            // Events never change after publication, but outside callers get their own copies.
            return JsonSerializer.Deserialize<StatsData>(JsonSerializer.Serialize(snapshot))!;
        }

        /// <summary>
        /// Builds a <see cref="StatsData"/> aggregated from only the timestamped events that fall in
        /// [<paramref name="fromInclusive"/>, <paramref name="toExclusive"/>). Used by the Wrapped
        /// date-range views. Mirrors the live recording logic so a range reads the same as All Time
        /// would for that window. Events predate the timestamped-log feature only for All Time, so a
        /// range over older history returns an empty (no-data) snapshot — that's expected.
        /// </summary>
        public static StatsData GetSnapshotForRange(DateTime fromInclusive, DateTime toExclusive)
        {
            lock (_lock)
            {
                var d = new StatsData();
                bool any = false;
                DateTime first = DateTime.MaxValue, last = DateTime.MinValue;

                bool InRange(DateTime t) => t >= fromInclusive && t < toExclusive;
                void Mark(DateTime t)
                {
                    any = true;
                    if (t < first) first = t;
                    if (t > last) last = t;
                }

                foreach (var s in Data.ScanEvents.TakeLast(MaxEventsPerKind))
                {
                    if (!InRange(s.Time)) continue;
                    Mark(s.Time);
                    d.TotalFilesScanned += s.FileCount;
                    d.TotalLibraryBytes += s.Bytes;
                    d.ScanSessionCount++;
                }

                foreach (var p in Data.PlayEvents.TakeLast(MaxEventsPerKind))
                {
                    if (!InRange(p.Time)) continue;
                    Mark(p.Time);
                    d.TotalListeningSeconds += p.Seconds;

                    string key = $"{(string.IsNullOrEmpty(p.Artist) ? "Unknown" : p.Artist)}|{(string.IsNullOrEmpty(p.Title) ? "Unknown" : p.Title)}";
                    if (!d.TrackPlayCounts.TryGetValue(key, out var ts))
                        d.TrackPlayCounts[key] = ts = new TrackStats
                        {
                            Artist = string.IsNullOrEmpty(p.Artist) ? "Unknown" : p.Artist,
                            Title = string.IsNullOrEmpty(p.Title) ? "Unknown" : p.Title,
                            Album = p.Album,
                            Format = p.Format
                        };
                    ts.PlayCount++;
                    ts.SecondsListened += p.Seconds;

                    if (!string.IsNullOrEmpty(p.Artist))
                        d.ArtistPlayCounts[p.Artist] = d.ArtistPlayCounts.GetValueOrDefault(p.Artist) + 1;
                    if (!string.IsNullOrEmpty(p.Album))
                        d.AlbumPlayCounts[p.Album] = d.AlbumPlayCounts.GetValueOrDefault(p.Album) + 1;
                    if (!string.IsNullOrEmpty(p.Format))
                        d.FormatCounts[p.Format] = d.FormatCounts.GetValueOrDefault(p.Format) + 1;
                }

                foreach (var a in Data.AnalysisEvents.TakeLast(MaxEventsPerKind))
                {
                    if (!InRange(a.Time)) continue;
                    Mark(a.Time);
                    if (!string.IsNullOrEmpty(a.Format))
                        d.FormatCounts[a.Format] = d.FormatCounts.GetValueOrDefault(a.Format) + 1;
                    if (a.Bitrate > 0) { d.BitrateSum += a.Bitrate; d.BitrateCount++; }
                    if (a.Lufs.HasValue) { d.LufsSum += a.Lufs.Value; d.LufsCount++; }
                    if (a.Dr.HasValue) { d.DrSum += a.Dr.Value; d.DrCount++; }
                    if (a.Clipping) d.ClippingDetectedCount++;
                    d.AnalyzedFileCount++;
                    if (a.SampleRate > 0)
                    {
                        string srKey = FormatSampleRate(a.SampleRate);
                        d.SampleRateCounts[srKey] = d.SampleRateCounts.GetValueOrDefault(srKey) + 1;
                    }
                    if (a.BitsPerSample > 0)
                    {
                        string bdKey = $"{a.BitsPerSample}-bit";
                        d.BitDepthCounts[bdKey] = d.BitDepthCounts.GetValueOrDefault(bdKey) + 1;
                    }
                    if (a.Mqa) d.MqaCount++;
                    if (a.Channels > 0)
                    {
                        string chKey = FormatChannels(a.Channels);
                        d.ChannelCounts[chKey] = d.ChannelCounts.GetValueOrDefault(chKey) + 1;
                    }
                }

                // Activity dates frame the subtitle/“days active”: use the real span of events in
                // range when present, otherwise the requested window so the header still reads right.
                d.FirstActivityDate = any ? first : fromInclusive;
                d.LastActivityDate = any ? last : (toExclusive > fromInclusive ? toExclusive.AddTicks(-1) : fromInclusive);
                return d;
            }
        }

        // ─── Time-series (for Wrapped charts) ───

        private enum StatsBucket { Hour, Day, Month }

        private static StatsBucket ChooseBucket(DateTime from, DateTime to)
        {
            var span = to - from;
            if (span <= TimeSpan.FromDays(2)) return StatsBucket.Hour;
            if (span <= TimeSpan.FromDays(92)) return StatsBucket.Day;
            return StatsBucket.Month;
        }

        private static DateTime BucketKey(DateTime t, StatsBucket b) => b switch
        {
            StatsBucket.Hour => new DateTime(t.Year, t.Month, t.Day, t.Hour, 0, 0),
            StatsBucket.Day => t.Date,
            _ => new DateTime(t.Year, t.Month, 1)
        };

        private static DateTime BucketNext(DateTime cur, StatsBucket b) => b switch
        {
            StatsBucket.Hour => cur.AddHours(1),
            StatsBucket.Day => cur.AddDays(1),
            _ => cur.AddMonths(1)
        };

        // Contiguous bucket starts spanning [from, to) so charts get a continuous x-axis (gaps = 0).
        private static List<DateTime> EnumerateBuckets(DateTime from, DateTime to, StatsBucket b)
        {
            var list = new List<DateTime>();
            var cur = BucketKey(from, b);
            int guard = 0;
            while (cur < to && guard++ < 100_000)
            {
                list.Add(cur);
                cur = BucketNext(cur, b);
            }
            if (list.Count == 0) list.Add(BucketKey(from, b));
            return list;
        }

        private static Dictionary<DateTime, int> IndexBuckets(List<DateTime> buckets)
        {
            var map = new Dictionary<DateTime, int>(buckets.Count);
            for (int i = 0; i < buckets.Count; i++) map[buckets[i]] = i;
            return map;
        }

        /// <summary>Plays and listening-minutes per time bucket across [from, to). Bucket size is
        /// chosen from the span (hourly ≤2d, daily ≤92d, else monthly). Powers the activity chart.</summary>
        public static List<(DateTime bucketStart, int plays, double minutes)> GetActivitySeries(DateTime from, DateTime to)
        {
            lock (_lock)
            {
                var bucket = ChooseBucket(from, to);
                var buckets = EnumerateBuckets(from, to, bucket);
                var index = IndexBuckets(buckets);
                var plays = new int[buckets.Count];
                var minutes = new double[buckets.Count];

                foreach (var p in Data.PlayEvents.TakeLast(MaxEventsPerKind))
                {
                    if (p.Time < from || p.Time >= to) continue;
                    if (index.TryGetValue(BucketKey(p.Time, bucket), out int i))
                    {
                        plays[i]++;
                        minutes[i] += p.Seconds / 60.0;
                    }
                }

                var result = new List<(DateTime, int, double)>(buckets.Count);
                for (int i = 0; i < buckets.Count; i++) result.Add((buckets[i], plays[i], minutes[i]));
                return result;
            }
        }

        /// <summary>Average bitrate and dynamic range per time bucket across [from, to) (same bucketing
        /// as <see cref="GetActivitySeries"/>). <c>n</c> is the analyzed-file count in the bucket (0 = gap).</summary>
        public static List<(DateTime bucketStart, double avgBitrate, double avgDr, int n)> GetQualityTrend(DateTime from, DateTime to)
        {
            lock (_lock)
            {
                var bucket = ChooseBucket(from, to);
                var buckets = EnumerateBuckets(from, to, bucket);
                var index = IndexBuckets(buckets);
                var brSum = new double[buckets.Count];
                var brN = new int[buckets.Count];
                var drSum = new double[buckets.Count];
                var drN = new int[buckets.Count];

                foreach (var a in Data.AnalysisEvents.TakeLast(MaxEventsPerKind))
                {
                    if (a.Time < from || a.Time >= to) continue;
                    if (!index.TryGetValue(BucketKey(a.Time, bucket), out int i)) continue;
                    if (a.Bitrate > 0) { brSum[i] += a.Bitrate; brN[i]++; }
                    if (a.Dr.HasValue) { drSum[i] += a.Dr.Value; drN[i]++; }
                }

                var result = new List<(DateTime, double, double, int)>(buckets.Count);
                for (int i = 0; i < buckets.Count; i++)
                    result.Add((buckets[i],
                        brN[i] > 0 ? brSum[i] / brN[i] : 0,
                        drN[i] > 0 ? drSum[i] / drN[i] : 0,
                        Math.Max(brN[i], drN[i])));
                return result;
            }
        }

        /// <summary>Earliest recorded event time (used to frame the All Time chart window), or null
        /// when no timestamped events exist yet.</summary>
        public static DateTime? EarliestEventTime()
        {
            lock (_lock)
            {
                DateTime? min = null;
                void Consider(DateTime t) { if (min == null || t < min) min = t; }
                foreach (var p in Data.PlayEvents.TakeLast(MaxEventsPerKind)) Consider(p.Time);
                foreach (var a in Data.AnalysisEvents.TakeLast(MaxEventsPerKind)) Consider(a.Time);
                foreach (var s in Data.ScanEvents.TakeLast(MaxEventsPerKind)) Consider(s.Time);
                return min;
            }
        }

        // ─── Persistence ───

        private static StatsData Load()
        {
            // Falls back to the pre-compression stats.json when the gzipped file isn't there yet,
            // so upgrading keeps every play, scan and analysis already recorded.
            return CompressedJsonStore.Load<StatsData>(StatsFile, LegacyStatsFile) ?? new StatsData();
        }

        /// <summary>
        /// Marks the collected data as needing a write, and persists it only if enough time has
        /// passed since the last one. Callers hold <see cref="_lock"/>.
        /// </summary>
        private static void MarkDirty()
        {
            if (_automaticFlushQueued || DateTime.UtcNow - _lastFlushAttemptUtc < AutoFlushInterval) return;
            _automaticFlushQueued = true;
            _ = Task.Run(() =>
            {
                try { Flush(); }
                finally
                {
                    lock (_lock) _automaticFlushQueued = false;
                }
            });
        }

        /// <summary>
        /// Writes pending stats to disk. Safe and cheap to call when nothing changed. Call at the
        /// end of a scan and on app shutdown so nothing recorded since the last flush is lost.
        /// </summary>
        public static void Flush()
        {
            lock (WriteLock)
            {
                Save();
            }
        }

        // WriteLock orders snapshots, writes, and reset. Recording only takes _lock.
        private static void Save(bool reset = false)
        {
            StatsData? pending;
            Guid generation;
            lock (_lock)
            {
                if (!reset && _pending == null) return;
                _lastFlushAttemptUtc = DateTime.UtcNow;
                generation = Data.StoreGeneration;
                pending = _pending;
                _pending = null;
            }

            bool committed = false;
            try
            {
                using var transaction = SharedFileWriteLock.Acquire(StatsFile);
                var disk = reset ? new StatsData { StoreGeneration = Guid.NewGuid() } : ReadForMerge(pending!, generation);
                if (!reset && generation != disk.StoreGeneration)
                {
                    lock (_lock)
                    {
                        _pending = null;
                        _data = disk;
                    }
                    committed = true;
                    return;
                }

                if (!reset) MergeInto(disk, pending);
                if (!CompressedJsonStore.Save(StatsFile, disk, SaveOptions)) return;
                committed = true;
                if (reset)
                    try { File.Delete(LegacyStatsFile); } catch { }
                lock (_lock)
                {
                    MergeInto(disk, _pending);
                    _data = disk;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally
            {
                if (!committed && pending != null)
                {
                    lock (_lock)
                    {
                        MergeInto(pending, _pending);
                        _pending = pending;
                    }
                }
            }
        }

        // Consecutive flushes that found the statistics file openable but unparseable.
        private static int _unparseableFlushes;

        private static StatsData ReadForMerge(StatsData pending, Guid generation)
        {
            string? path = File.Exists(StatsFile) ? StatsFile : File.Exists(LegacyStatsFile) ? LegacyStatsFile : null;
            if (path == null)
                return new StatsData { FirstActivityDate = pending.FirstActivityDate, LastActivityDate = pending.LastActivityDate };
            if (CompressedJsonStore.Load<StatsData>(path) is { } loaded)
            {
                _unparseableFlushes = 0;
                return loaded;
            }

            // Refusing to merge into an unreadable file protects the history from one bad read.
            // But a file that opens fine and still does not parse on a second flush is damaged,
            // and refusing forever meant statistics silently stopped saving for good. Set it
            // aside (it stays on disk) and start a new file from what this session recorded.
            if (!CanOpen(path) || ++_unparseableFlushes < 2)
                throw new IOException("The existing statistics file could not be read.");
            _unparseableFlushes = 0;
            JsonStoreFile.SetAside(path, new InvalidDataException("The statistics file could not be parsed and was set aside."));
            return new StatsData { StoreGeneration = generation, FirstActivityDate = pending.FirstActivityDate, LastActivityDate = pending.LastActivityDate };
        }

        private static bool CanOpen(string path)
        {
            try { using var stream = File.OpenRead(path); return true; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static void MergeInto(StatsData target, StatsData? delta)
        {
            if (delta == null) return;
            target.FirstActivityDate = target.FirstActivityDate <= delta.FirstActivityDate ? target.FirstActivityDate : delta.FirstActivityDate;
            target.LastActivityDate = target.LastActivityDate >= delta.LastActivityDate ? target.LastActivityDate : delta.LastActivityDate;
            target.TotalFilesScanned += delta.TotalFilesScanned;
            target.TotalLibraryBytes += delta.TotalLibraryBytes;
            target.TotalListeningSeconds += delta.TotalListeningSeconds;
            target.ScanSessionCount += delta.ScanSessionCount;
            target.BitrateSum += delta.BitrateSum;
            target.BitrateCount += delta.BitrateCount;
            target.LufsSum += delta.LufsSum;
            target.LufsCount += delta.LufsCount;
            target.DrSum += delta.DrSum;
            target.DrCount += delta.DrCount;
            target.ClippingDetectedCount += delta.ClippingDetectedCount;
            target.AnalyzedFileCount += delta.AnalyzedFileCount;
            target.MqaCount += delta.MqaCount;
            MergeCounts(target.SampleRateCounts, delta.SampleRateCounts);
            MergeCounts(target.BitDepthCounts, delta.BitDepthCounts);
            MergeCounts(target.ChannelCounts, delta.ChannelCounts);
            MergeCounts(target.ArtistPlayCounts, delta.ArtistPlayCounts);
            MergeCounts(target.AlbumPlayCounts, delta.AlbumPlayCounts);
            MergeCounts(target.FormatCounts, delta.FormatCounts);
            foreach (var (key, value) in delta.TrackPlayCounts)
            {
                if (!target.TrackPlayCounts.TryGetValue(key, out var track))
                    target.TrackPlayCounts[key] = value.Copy();
                else
                {
                    track.PlayCount += value.PlayCount;
                    track.SecondsListened += value.SecondsListened;
                }
            }
            target.ScanEvents = MergeEvents(target.ScanEvents, delta.ScanEvents, item => item.Time);
            target.PlayEvents = MergeEvents(target.PlayEvents, delta.PlayEvents, item => item.Time);
            target.AnalysisEvents = MergeEvents(target.AnalysisEvents, delta.AnalysisEvents, item => item.Time);
        }

        private static void MergeCounts(Dictionary<string, int> target, Dictionary<string, int> counts)
        {
            foreach (var (key, count) in counts) Increment(target, key, count);
        }

        private static List<T> MergeEvents<T>(List<T> existing, List<T> additions, Func<T, DateTime> time)
        {
            if (additions.Count == 0 && existing.Count <= MaxEventsPerKind) return existing;
            return existing.TakeLast(MaxEventsPerKind).Concat(additions.TakeLast(MaxEventsPerKind))
                .OrderBy(item => time(item).ToUniversalTime()).TakeLast(MaxEventsPerKind).ToList();
        }
    }

    public class StatsData
    {
        [JsonPropertyName("storeGeneration")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public Guid StoreGeneration { get; set; }
        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        [JsonPropertyName("firstActivity")] public DateTime FirstActivityDate { get; set; } = DateTime.Now;
        [JsonPropertyName("lastActivity")] public DateTime LastActivityDate { get; set; } = DateTime.Now;
        [JsonPropertyName("filesScanned")] public int TotalFilesScanned { get; set; }
        [JsonPropertyName("libraryBytes")] public long TotalLibraryBytes { get; set; }
        [JsonPropertyName("listeningSeconds")] public double TotalListeningSeconds { get; set; }
        [JsonPropertyName("scanSessions")] public int ScanSessionCount { get; set; }
        [JsonPropertyName("bitrateSum")] public long BitrateSum { get; set; }
        [JsonPropertyName("bitrateCount")] public int BitrateCount { get; set; }
        [JsonPropertyName("lufsSum")] public double LufsSum { get; set; }
        [JsonPropertyName("lufsCount")] public int LufsCount { get; set; }
        [JsonPropertyName("drSum")] public double DrSum { get; set; }
        [JsonPropertyName("drCount")] public int DrCount { get; set; }
        [JsonPropertyName("clippingCount")] public int ClippingDetectedCount { get; set; }
        [JsonPropertyName("analyzedCount")] public int AnalyzedFileCount { get; set; }
        [JsonPropertyName("mqaCount")] public int MqaCount { get; set; }
        [JsonPropertyName("sampleRates")] public Dictionary<string, int> SampleRateCounts { get; set; } = new();
        [JsonPropertyName("bitDepths")] public Dictionary<string, int> BitDepthCounts { get; set; } = new();
        [JsonPropertyName("channels")] public Dictionary<string, int> ChannelCounts { get; set; } = new();
        [JsonPropertyName("tracks")] public Dictionary<string, TrackStats> TrackPlayCounts { get; set; } = new();
        [JsonPropertyName("artists")] public Dictionary<string, int> ArtistPlayCounts { get; set; } = new();
        [JsonPropertyName("albums")] public Dictionary<string, int> AlbumPlayCounts { get; set; } = new();
        [JsonPropertyName("formats")] public Dictionary<string, int> FormatCounts { get; set; } = new();

        // Timestamped event log (added in v2). Powers date-range Wrapped views (Day/Week/Month/Year/
        // Custom). Only data recorded after this feature shipped has timestamps; the aggregate fields
        // above stay authoritative for All Time and include the full untimestamped history.
        [JsonPropertyName("playEvents")] public List<PlayEvent> PlayEvents { get; set; } = new();
        [JsonPropertyName("analysisEvents")] public List<AnalysisEvent> AnalysisEvents { get; set; } = new();
        [JsonPropertyName("scanEvents")] public List<ScanEvent> ScanEvents { get; set; } = new();

        internal StatsData CopyForPersistence(int eventLimit)
        {
            var copy = (StatsData)MemberwiseClone();
            copy.SampleRateCounts = new(SampleRateCounts, SampleRateCounts.Comparer);
            copy.BitDepthCounts = new(BitDepthCounts, BitDepthCounts.Comparer);
            copy.ChannelCounts = new(ChannelCounts, ChannelCounts.Comparer);
            copy.ArtistPlayCounts = new(ArtistPlayCounts, ArtistPlayCounts.Comparer);
            copy.AlbumPlayCounts = new(AlbumPlayCounts, AlbumPlayCounts.Comparer);
            copy.FormatCounts = new(FormatCounts, FormatCounts.Comparer);
            copy.TrackPlayCounts = TrackPlayCounts.ToDictionary(pair => pair.Key, pair => pair.Value.Copy(), TrackPlayCounts.Comparer);
            copy.PlayEvents = PlayEvents.TakeLast(eventLimit).ToList();
            copy.AnalysisEvents = AnalysisEvents.TakeLast(eventLimit).ToList();
            copy.ScanEvents = ScanEvents.TakeLast(eventLimit).ToList();
            return copy;
        }
    }

    public class PlayEvent
    {
        [JsonPropertyName("t")] public DateTime Time { get; set; }
        [JsonPropertyName("ar")] public string Artist { get; set; } = "";
        [JsonPropertyName("ti")] public string Title { get; set; } = "";
        [JsonPropertyName("al")] public string Album { get; set; } = "";
        [JsonPropertyName("fmt")] public string Format { get; set; } = "";
        [JsonPropertyName("sec")] public double Seconds { get; set; }
    }

    public class AnalysisEvent
    {
        [JsonPropertyName("t")] public DateTime Time { get; set; }
        [JsonPropertyName("fmt")] public string Format { get; set; } = "";
        [JsonPropertyName("br")] public int Bitrate { get; set; }
        [JsonPropertyName("lu")] public double? Lufs { get; set; }
        [JsonPropertyName("dr")] public double? Dr { get; set; }
        [JsonPropertyName("cl")] public bool Clipping { get; set; }
        [JsonPropertyName("sr")] public int SampleRate { get; set; }
        [JsonPropertyName("bd")] public int BitsPerSample { get; set; }
        [JsonPropertyName("mqa")] public bool Mqa { get; set; }
        [JsonPropertyName("ch")] public int Channels { get; set; }
    }

    public class ScanEvent
    {
        [JsonPropertyName("t")] public DateTime Time { get; set; }
        [JsonPropertyName("fc")] public int FileCount { get; set; }
        [JsonPropertyName("by")] public long Bytes { get; set; }
    }

    public class TrackStats
    {
        [JsonPropertyName("artist")] public string Artist { get; set; } = "";
        [JsonPropertyName("title")] public string Title { get; set; } = "";
        [JsonPropertyName("album")] public string Album { get; set; } = "";
        [JsonPropertyName("format")] public string Format { get; set; } = "";
        [JsonPropertyName("plays")] public int PlayCount { get; set; }
        [JsonPropertyName("seconds")] public double SecondsListened { get; set; }
        internal TrackStats Copy() => (TrackStats)MemberwiseClone();
    }
}
