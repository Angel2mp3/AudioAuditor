using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services
{
    public static class FavoritesService
    {
        private static readonly string DataDir = AppPaths.AppDataDirectory;
        private static readonly string FavFile = Path.Combine(DataDir, "favorites.json");

        // path → order (1-based; 0 means not in set)
        private static Dictionary<string, int> _map = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private static bool _loaded;
        private static Dictionary<string, int> _savedMap = new(_map.Comparer);
        private static readonly List<(string Source, string Destination)> PendingPathChanges = new();

        private record FavoriteEntry(string FilePath, int Order);

        // ── Load ──────────────────────────────────────────────────────────────
        private static void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (!File.Exists(FavFile)) return;
                var list = JsonSerializer.Deserialize<List<FavoriteEntry>>(File.ReadAllText(FavFile));
                if (list == null) return;
                foreach (var e in list)
                    _map[e.FilePath] = e.Order;
                _savedMap = new(_map, _map.Comparer);
            }
            catch { }
        }

        // ── Save ──────────────────────────────────────────────────────────────
        private static bool Save(bool clearAll = false)
        {
            string? temporary = null;
            try
            {
                Directory.CreateDirectory(DataDir);
                using var writeLock = SharedFileWriteLock.Acquire(FavFile);
                var merged = new Dictionary<string, int>(_map.Comparer);
                if (!clearAll && File.Exists(FavFile))
                {
                    var previous = JsonSerializer.Deserialize<List<FavoriteEntry>>(File.ReadAllText(FavFile))
                        ?? throw new InvalidDataException("The favorites file is invalid.");
                    foreach (var entry in previous) merged[entry.FilePath] = entry.Order;
                }
                // Apply moves to the latest disk state before merging local favorite edits.
                var baseline = _savedMap;
                if (PendingPathChanges.Count > 0)
                {
                    baseline = new Dictionary<string, int>(_savedMap, _map.Comparer);
                    ApplyPathChanges(baseline, PendingPathChanges);
                    ApplyPathChanges(merged, PendingPathChanges);
                }
                foreach (string removed in baseline.Keys.Where(path => !_map.ContainsKey(path))) merged.Remove(removed);
                foreach (var pair in _map)
                    if (clearAll || !baseline.TryGetValue(pair.Key, out int original) || original != pair.Value)
                        merged[pair.Key] = pair.Value;
                var list = merged.OrderBy(p => p.Value).ThenBy(p => p.Key, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                    .Select((pair, index) => new FavoriteEntry(pair.Key, index + 1)).ToList();
                temporary = FavFile + ".aa-tmp-" + Guid.NewGuid().ToString("N");
                File.WriteAllText(temporary, JsonSerializer.Serialize(list,
                    new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temporary, FavFile, overwrite: true);
                _map = list.ToDictionary(e => e.FilePath, e => e.Order, _map.Comparer);
                _savedMap = new(_map, _map.Comparer);
                PendingPathChanges.Clear();
                return true;
            }
            catch (Exception ex)
            {
                LocalCrashLogger.WriteRecoverable(RecoverableOperation.FavoritesSave, ex);
                return false;
            }
            finally { if (temporary != null) { try { File.Delete(temporary); } catch { } } }
        }

        // ── Apply saved favorites to a loaded file list ────────────────────────
        public static void MigratePaths(IReadOnlyList<(string Source, string Destination)> changes)
        {
            if (changes.Count == 0) return;
            EnsureLoaded();
            ApplyPathChanges(_map, changes);
            PendingPathChanges.AddRange(changes);
            Save();
        }

        internal static void ApplyPathChanges(Dictionary<string, int> favorites,
            IEnumerable<(string Source, string Destination)> changes)
        {
            foreach (var (source, destination) in changes)
            {
                // A cue image's tracks are favorited as "{image}#CUE{n}"; they follow the image.
                string trackPrefix = source + "#CUE";
                var tracks = favorites.Keys.Where(key => key.Length > trackPrefix.Length
                    && key.StartsWith(trackPrefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                    && key.AsSpan(trackPrefix.Length).IndexOfAnyExceptInRange('0', '9') < 0).ToList();
                foreach (string track in tracks)
                {
                    favorites.Remove(track, out int trackOrder);
                    string moved = destination + track[source.Length..];
                    favorites.Remove(moved);
                    favorites.Add(moved, trackOrder);
                }

                if (!favorites.Remove(source, out int order)) continue;
                favorites.Remove(destination);
                favorites.Add(destination, order);
            }
        }

        public static void Apply(IEnumerable<AudioFileInfo> files)
        {
            EnsureLoaded();
            foreach (var file in files) ApplySavedOrder(file);
        }

        public static void ApplyTo(AudioFileInfo file)
        {
            EnsureLoaded();
            ApplySavedOrder(file);
        }

        private static void ApplySavedOrder(AudioFileInfo file)
        {
            file.IsFavorite = _map.TryGetValue(file.FilePath, out int order);
            file.FavoriteOrder = order;
        }

        // ── Toggle favorite on/off ─────────────────────────────────────────────
        public static void Toggle(AudioFileInfo file) => ToggleRange([file]);

        public static void ToggleRange(IEnumerable<AudioFileInfo> files)
        {
            EnsureLoaded();
            var rows = files.ToList();
            if (rows.Count == 0) return;
            int nextOrder = _map.Values.DefaultIfEmpty().Max();
            foreach (string path in rows.Select(file => file.FilePath).Distinct(_map.Comparer))
            {
                if (!_map.Remove(path))
                    _map[path] = ++nextOrder;
            }
            Save();
            Apply(rows);
        }

        // ── Move up/down in favorite order ────────────────────────────────────
        public static void MoveUp(AudioFileInfo file, IEnumerable<AudioFileInfo> allFiles)
        {
            EnsureLoaded();
            if (!file.IsFavorite) return;
            var favorites = allFiles.Where(f => f.IsFavorite)
                                    .OrderBy(f => f.FavoriteOrder)
                                    .ToList();
            int idx = favorites.IndexOf(file);
            if (idx <= 0) return;
            SwapOrder(favorites[idx - 1], file);
            Save();
        }

        public static void MoveDown(AudioFileInfo file, IEnumerable<AudioFileInfo> allFiles)
        {
            EnsureLoaded();
            if (!file.IsFavorite) return;
            var favorites = allFiles.Where(f => f.IsFavorite)
                                    .OrderBy(f => f.FavoriteOrder)
                                    .ToList();
            int idx = favorites.IndexOf(file);
            if (idx < 0 || idx >= favorites.Count - 1) return;
            SwapOrder(file, favorites[idx + 1]);
            Save();
        }

        private static void SwapOrder(AudioFileInfo a, AudioFileInfo b)
        {
            int tmp = a.FavoriteOrder;
            a.FavoriteOrder = b.FavoriteOrder;
            b.FavoriteOrder = tmp;
            _map[a.FilePath] = a.FavoriteOrder;
            _map[b.FilePath] = b.FavoriteOrder;
        }

        // ── Clear all favorites ────────────────────────────────────────────────
        public static bool ClearAll(IEnumerable<AudioFileInfo>? allFiles = null)
        {
            EnsureLoaded();
            _map.Clear();
            if (allFiles != null)
                foreach (var f in allFiles) { f.IsFavorite = false; f.FavoriteOrder = 0; }
            return Save(clearAll: true);
        }

        public static IReadOnlyList<AudioFileInfo> GetAll()
        {
            EnsureLoaded();
            return _map.OrderBy(p => p.Value).Select(p => new AudioFileInfo
            {
                FilePath = p.Key, FileName = Path.GetFileName(p.Key), IsFavorite = true, FavoriteOrder = p.Value
            }).ToList();
        }

        public static string FavoritesFilePath => FavFile;

        /// <summary>Replaces the in-memory view with a favorites file edited outside this instance.</summary>
        public static void ReloadFromDisk()
        {
            _map.Clear();
            _savedMap.Clear();
            PendingPathChanges.Clear();
            _loaded = false;
            EnsureLoaded();
        }

        public static int Count { get { EnsureLoaded(); return _map.Count; } }

        public static long GetFileSizeBytes()
        {
            try { return File.Exists(FavFile) ? new FileInfo(FavFile).Length : 0; }
            catch { return 0; }
        }

    }
}
