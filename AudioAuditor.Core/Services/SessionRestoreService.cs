using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Persists the user's working set (added roots + currently loaded file paths)
    /// so the app can repopulate the grid after a clean exit or a crash.
    ///
    /// This is intentionally separate from <see cref="ScanCacheService"/>:
    ///   - ScanCacheService remembers per-file analysis RESULTS keyed by path.
    ///   - SessionRestoreService remembers WHICH files/folders were loaded.
    ///
    /// They pair: when both are enabled, restore reloads the working set and the
    /// scan cache makes the re-scan instant for unchanged files.
    /// </summary>
    public static class SessionRestoreService
    {
        private static readonly string SessionFile =
            AppPaths.AppDataPath("last_session.json");

        // Crash-relaunch breadcrumb. Presence on next start = "we exited because of a crash".
        private static readonly string RecoveryMarker =
            AppPaths.AppDataPath("recovery_pending.json");

        private const int CurrentSchema = 1;
        private static long _saveRevision;
        private static readonly object SaveLock = new();
        private static readonly SemaphoreSlim SaveGate = new(1, 1);

        private static readonly JsonSerializerOptions JsonOpts = new(ReportSnapshotStore.JsonOptions)
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        public sealed class SessionState
        {
            public int Schema { get; set; } = CurrentSchema;
            public string AppVersion { get; set; } = "";
            public DateTime SavedUtc { get; set; }

            /// <summary>
            /// Top-level paths the user actually added (folders or individual files).
            /// Re-using these on restore picks up new files added since the last session.
            /// </summary>
            public List<string> Roots { get; set; } = new();

            /// <summary>
            /// Resolved file paths currently in the grid. Used as a fallback when a
            /// root is unavailable (offline drive, deleted folder, etc.) or when the
            /// user-chosen file list isn't easily expressible by roots.
            /// </summary>
            public List<string> Files { get; set; } = new();

            // Saved reports may refer to unavailable audio, so paths alone cannot restore these rows.
            public AudioFileInfo[] ImportedRows { get; set; } = Array.Empty<AudioFileInfo>();

            public bool WasCleanExit { get; set; }
            public bool WasCrashSnapshot { get; set; }

            public void ValidateForRestore()
            {
                if (Schema != CurrentSchema || Roots?.Any(string.IsNullOrWhiteSpace) == true
                    || Files?.Any(string.IsNullOrWhiteSpace) == true)
                    throw new InvalidDataException("Invalid session format or source path.");
                if (ImportedRows != null)
                    foreach (var row in ImportedRows) ReportSnapshotStore.Validate(row);
            }
        }

        public static string SessionFilePath => SessionFile;
        public static string RecoveryMarkerPath => RecoveryMarker;
        public static long SaveRevision => Volatile.Read(ref _saveRevision);

        public static bool HasSavedSession()
        {
            try { return File.Exists(SessionFile) && new FileInfo(SessionFile).Length > 0; }
            catch { return false; }
        }

        public static SessionState? Load()
        {
            try
            {
                if (!File.Exists(SessionFile)) return null;
                string json = File.ReadAllText(SessionFile);
                if (string.IsNullOrWhiteSpace(json)) return null;
                var state = JsonSerializer.Deserialize<SessionState>(json, JsonOpts);
                return state;
            }
            catch (Exception ex)
            {
                if (AudioAuditorSettings.CrashLoggingEnabled) LocalCrashLogger.Write(ex);
                return null;
            }
        }

        /// <summary>
        /// Atomically saves the working set. Call after each import batch finishes,
        /// when the user removes/clears files, on close, and on crash snapshots.
        /// </summary>
        public static void Save(IEnumerable<string> roots, IEnumerable<string> files,
                                bool cleanExit = false, bool crashSnapshot = false)
            => SaveCore(roots, files, cleanExit, crashSnapshot, Interlocked.Increment(ref _saveRevision));

        public static void Save(IEnumerable<string> roots, IEnumerable<string> files, AudioFileInfo[] importedRows,
                                bool cleanExit = false, bool crashSnapshot = false)
            => SaveCore(roots, files, cleanExit, crashSnapshot, Interlocked.Increment(ref _saveRevision), importedRows);

        /// <summary>Saves owned path snapshots off-thread. Newer requests supersede older writes.</summary>
        public static async Task SaveAsync(string[] roots, string[] files)
            => await SaveAsync(roots, files, Array.Empty<AudioFileInfo>()).ConfigureAwait(false);

        public static async Task SaveAsync(string[] roots, string[] files, AudioFileInfo[] importedRows)
        {
            long revision = Interlocked.Increment(ref _saveRevision);
            await SaveGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (revision != Volatile.Read(ref _saveRevision)) return;
                await Task.Run(() => SaveCore(roots, files, false, false, revision, importedRows)).ConfigureAwait(false);
            }
            finally { SaveGate.Release(); }
        }

        private static void SaveCore(IEnumerable<string> roots, IEnumerable<string> files,
            bool cleanExit, bool crashSnapshot, long revision, AudioFileInfo[]? importedRows = null)
        {
            string? tmp = null;
            try
            {
                if (revision != Volatile.Read(ref _saveRevision)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(SessionFile)!);

                string ver = System.Reflection.Assembly.GetExecutingAssembly()
                                 .GetName().Version?.ToString() ?? "0.0.0";
                var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

                var state = new SessionState
                {
                    Schema = CurrentSchema,
                    AppVersion = ver,
                    SavedUtc = DateTime.UtcNow,
                    ImportedRows = importedRows ?? Array.Empty<AudioFileInfo>(),
                    Roots = roots?.Where(p => !string.IsNullOrWhiteSpace(p))
                                  .Distinct(pathComparer)
                                  .ToList() ?? new(),
                    Files = files?.Where(p => !string.IsNullOrWhiteSpace(p))
                                  .Distinct(pathComparer)
                                  .ToList() ?? new(),
                    WasCleanExit = cleanExit,
                    WasCrashSnapshot = crashSnapshot,
                };

                string json = JsonSerializer.Serialize(state, JsonOpts);
                tmp = SessionFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tmp, json);
                lock (SaveLock)
                {
                    if (revision == Volatile.Read(ref _saveRevision))
                        File.Move(tmp, SessionFile, overwrite: true);
                }
            }
            catch (Exception ex)
            {
                if (AudioAuditorSettings.CrashLoggingEnabled) LocalCrashLogger.Write(ex);
            }
            finally
            {
                try { if (tmp != null) File.Delete(tmp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        public static void Clear()
        {
            Interlocked.Increment(ref _saveRevision);
            try { lock (SaveLock) { if (File.Exists(SessionFile)) File.Delete(SessionFile); } }
            catch (Exception ex)
            {
                if (AudioAuditorSettings.CrashLoggingEnabled) LocalCrashLogger.Write(ex);
            }
        }

        // ── Interrupted-scan record ──────────────────────────────────────
        // Written while a scan runs, independent of the restore-session preference, so a scan
        // that ends in a crash or a killed process can be offered for resumption once. Removed
        // when the scan completes, is cancelled, or the app exits cleanly.

        private static readonly string InterruptedScanFile =
            AppPaths.AppDataPath("interrupted_scan.json");
        private static readonly object InterruptedScanLock = new();

        public static string InterruptedScanPath => InterruptedScanFile;

        public static void SaveInterruptedScan(IEnumerable<string> roots)
        {
            string? tmp = null;
            try
            {
                var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                string[] list = roots.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(pathComparer).ToArray();
                if (list.Length == 0) return;
                Directory.CreateDirectory(Path.GetDirectoryName(InterruptedScanFile)!);
                tmp = InterruptedScanFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(new { Schema = CurrentSchema, SavedUtc = DateTime.UtcNow, Roots = list }, JsonOpts));
                lock (InterruptedScanLock) File.Move(tmp, InterruptedScanFile, overwrite: true);
            }
            catch (Exception ex)
            {
                if (AudioAuditorSettings.CrashLoggingEnabled) LocalCrashLogger.Write(ex);
            }
            finally
            {
                try { if (tmp != null) File.Delete(tmp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        public static void ClearInterruptedScan()
        {
            try { lock (InterruptedScanLock) if (File.Exists(InterruptedScanFile)) File.Delete(InterruptedScanFile); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>Reads and deletes the record. Offered once: a second launch never asks again.</summary>
        public static bool TryTakeInterruptedScan(out string[] roots)
        {
            roots = Array.Empty<string>();
            try
            {
                lock (InterruptedScanLock)
                {
                    if (!File.Exists(InterruptedScanFile)) return false;
                    string json = File.ReadAllText(InterruptedScanFile);
                    File.Delete(InterruptedScanFile);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("Roots", out var list) && list.ValueKind == JsonValueKind.Array)
                        roots = list.EnumerateArray()
                            .Where(e => e.ValueKind == JsonValueKind.String)
                            .Select(e => e.GetString()!)
                            .Where(p => !string.IsNullOrWhiteSpace(p))
                            .ToArray();
                }
                return roots.Length > 0;
            }
            catch { return false; }
        }

        // ── Crash-relaunch breadcrumb ────────────────────────────────────

        public static void WriteRecoveryMarker(string reason)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RecoveryMarker)!);
                var payload = new
                {
                    Schema = CurrentSchema,
                    UtcStamp = DateTime.UtcNow,
                    Reason = reason ?? "",
                };
                File.WriteAllText(RecoveryMarker, JsonSerializer.Serialize(payload, JsonOpts));
            }
            catch { /* best-effort, never escalate from a crash handler */ }
        }

        public static bool ConsumeRecoveryMarker(out DateTime stampUtc, out string reason)
        {
            stampUtc = default;
            reason = "";
            try
            {
                if (!File.Exists(RecoveryMarker)) return false;
                string json = File.ReadAllText(RecoveryMarker);
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("UtcStamp", out var s) &&
                        s.TryGetDateTime(out var dt)) stampUtc = dt;
                    if (doc.RootElement.TryGetProperty("Reason", out var r))
                        reason = r.GetString() ?? "";
                }
                catch { /* malformed marker still counts as "we crashed" */ }
                File.Delete(RecoveryMarker);
                return true;
            }
            catch { return false; }
        }
    }
}
