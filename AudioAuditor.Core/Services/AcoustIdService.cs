using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AudioQualityChecker.Models;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AudioQualityChecker.Services
{
    public class AcoustIdResult
    {
        public string Title { get; set; } = "";
        public string Artist { get; set; } = "";
        public string Album { get; set; } = "";
        public string MusicBrainzRecordingId { get; set; } = "";
        public double Score { get; set; }     // 0.0 – 1.0
        public int? TrackNumber { get; set; }
        public int? Year { get; set; }
    }

    public static class AcoustIdService
    {
        // fpcalc's own default for -length.
        private const int FingerprintSeconds = 120;

        private static readonly HttpClient _http = new()
        {
            Timeout = TimeSpan.FromSeconds(20),
            DefaultRequestHeaders = { { "User-Agent", AppVersion.UserAgent("acoustid") } }
        };

        /// <summary>
        /// Path to fpcalc executable. Searched next to the app, then in PATH.
        /// </summary>
        private static readonly SemaphoreSlim _downloadLock = new(1, 1);

        public static string? FindFpcalc()
        {
            foreach (var name in FpcalcNames())
            {
                foreach (var appDir in AppPaths.SidecarSearchDirectories)
                {
                    var local = Path.Combine(appDir, name);
                    if (File.Exists(local) && NativeToolVerification.VerifyFpcalc(local)) return local;
                }

                var appDataPath = AppPaths.AppDataPath(name);
                if (File.Exists(appDataPath) && NativeToolVerification.VerifyFpcalc(appDataPath)) return appDataPath;
            }

            // Relative PATH entries (including empty ones) are skipped: they resolve against the
            // current folder, which may be a downloaded album holding a planted fpcalc.
            foreach (var name in FpcalcNames())
                if (ExternalToolPath.FindOnPath(name) is { } onPath) return onPath;

            return null;
        }

        /// <summary>
        /// Downloads fpcalc from the official Chromaprint releases if not already present.
        /// Returns the path to fpcalc.exe on success, or null on failure.
        /// </summary>
        public static async Task<string?> EnsureFpcalcAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var existing = FindFpcalc();
            if (existing != null) return existing;

            // Offline mode: don't attempt to download fpcalc
            if (AudioAuditorSettings.OfflineMode) return null;
            if (!OperatingSystem.IsWindows()) return null;

            await _downloadLock.WaitAsync(ct);
            string? tempZip = null;
            try
            {
                // Double-check after acquiring lock
                existing = FindFpcalc();
                if (existing != null) return existing;
                if (AudioAuditorSettings.OfflineMode) return null;

                var appData = AppPaths.AppDataDirectory;
                Directory.CreateDirectory(appData);
                var targetPath = Path.Combine(appData, "fpcalc.exe");
                tempZip = Path.Combine(appData, "chromaprint.zip");

                // Download the official Chromaprint 1.5.1 Windows release
                const string downloadUrl = "https://github.com/acoustid/chromaprint/releases/download/v1.5.1/chromaprint-fpcalc-1.5.1-windows-x86_64.zip";
                // SHA-256 of the official zip — verified against the GitHub release asset
                const string expectedZipSha256 = "36b478e16aa69f757f376645db0d436073a42c0097b6bb2677109e7835b59bbc";

                using var response = await _http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode) return null;

                // Save zip to temp file
                using (var fs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await response.Content.CopyToAsync(fs, ct);
                }

                // Verify integrity before extracting — rejects tampered or corrupted downloads
                if (!VerifyFileSha256(tempZip, expectedZipSha256)) return null;

                ct.ThrowIfCancellationRequested();
                // Extract fpcalc.exe from the zip
                using (var archive = System.IO.Compression.ZipFile.OpenRead(tempZip))
                {
                    var entry = archive.Entries.FirstOrDefault(e =>
                        e.Name.Equals("fpcalc.exe", StringComparison.OrdinalIgnoreCase));
                    if (entry == null) return null;
                    entry.ExtractToFile(targetPath, overwrite: true);
                }

                return File.Exists(targetPath) ? targetPath : null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                return null;
            }
            finally
            {
                if (tempZip != null) TryDelete(tempZip);
                _downloadLock.Release();
            }
        }

        private static IEnumerable<string> FpcalcNames()
        {
            if (OperatingSystem.IsWindows())
            {
                yield return "fpcalc.exe";
                yield return "fpcalc";
            }
            else
            {
                yield return "fpcalc";
                yield return "fpcalc.exe";
            }
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); } catch { }
        }

        private static bool VerifyFileSha256(string filePath, string expectedHex)
        {
            try
            {
                using var stream = File.OpenRead(filePath);
                var hash = System.Security.Cryptography.SHA256.HashData(stream);
                string actual = Convert.ToHexString(hash);
                return actual.Equals(expectedHex, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>
        /// Generate a Chromaprint fingerprint using fpcalc.
        /// Returns (fingerprint, duration_seconds) or null on failure.
        /// </summary>
        public static async Task<(string fingerprint, int duration)?> GetFingerprint(string audioPath, CancellationToken ct = default)
        {
            using var doc = await RunFpcalcAsync(audioPath, raw: false, ct).ConfigureAwait(false);
            if (doc == null) return null;
            try
            {
                var root = doc.RootElement;
                var fp = root.GetProperty("fingerprint").GetString();
                var dur = (int)root.GetProperty("duration").GetDouble();

                if (string.IsNullOrEmpty(fp)) return null;
                return (fp, dur);
            }
            catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
            {
                return null;
            }
        }

        /// <summary>fpcalc's JSON output for a file, or null when fpcalc is unavailable or fails.</summary>
        private static async Task<JsonDocument?> RunFpcalcAsync(string audioPath, bool raw, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            // Auto-downloads fpcalc where supported.
            var fpcalc = FindFpcalc() ?? await EnsureFpcalcAsync(ct).ConfigureAwait(false);
            if (fpcalc == null) return null;

            try
            {
                // The shared runner drains stderr too: fpcalc warns per damaged frame, and an unread
                // stderr pipe fills and stalls it forever. It also kills fpcalc on cancel or timeout.
                // A non-zero exit throws and lands in the catch below.
                string output = await ExternalMediaTool.RunAsync(fpcalc, raw ? ["-raw", "-json", audioPath] : ["-json", audioPath],
                    TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
                return JsonDocument.Parse(output);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Chromaprint's raw fingerprint (about eight 32-bit values a second) of what a grid row plays,
        /// over the same first two minutes AcoustID lookups read. Null when fpcalc is unavailable or fails.
        /// </summary>
        internal static async Task<uint[]?> GetRawFingerprint(AudioFileInfo file, CancellationToken ct = default)
        {
            if (!file.IsCueVirtualTrack) return await RawFingerprint(file.FilePath, ct);
            string temp = Path.Combine(Path.GetTempPath(), $"audioauditor_fp_{Guid.NewGuid():N}.wav");
            try
            {
                if (!await Task.Run(() => WriteCueTrackWav(file, temp, ct), ct)) return null;
                return await RawFingerprint(temp, ct);
            }
            finally
            {
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        private static async Task<uint[]?> RawFingerprint(string audioPath, CancellationToken ct)
        {
            using var doc = await RunFpcalcAsync(audioPath, raw: true, ct).ConfigureAwait(false);
            if (doc == null || !doc.RootElement.TryGetProperty("fingerprint", out var values)
                || values.ValueKind != JsonValueKind.Array) return null;
            var print = new uint[values.GetArrayLength()];
            int i = 0;
            foreach (var value in values.EnumerateArray())
            {
                // fpcalc builds differ on whether raw values print signed or unsigned.
                if (value.TryGetUInt32(out uint unsigned)) print[i++] = unsigned;
                else if (value.TryGetInt32(out int signed)) print[i++] = unchecked((uint)signed);
                else return null;
            }
            return print.Length == 0 ? null : print;
        }

        /// <summary>
        /// Fingerprints what a grid row plays. A CUE track gets its own audio and its own duration; handing
        /// fpcalc the album would identify every track of a sheet as the album's opening.
        /// </summary>
        public static async Task<(string fingerprint, int duration)?> GetFingerprint(AudioFileInfo file, CancellationToken ct = default)
        {
            if (!file.IsCueVirtualTrack) return await GetFingerprint(file.FilePath, ct);
            string temp = Path.Combine(Path.GetTempPath(), $"audioauditor_fp_{Guid.NewGuid():N}.wav");
            try
            {
                if (!await Task.Run(() => WriteCueTrackWav(file, temp, ct), ct)) return null;
                var fingerprint = await GetFingerprint(temp, ct);
                return fingerprint == null ? null : (fingerprint.Value.fingerprint, (int)file.DurationSeconds);
            }
            finally
            {
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        /// <summary>Writes the part of a CUE track fpcalc would read of a whole file. False when it can't be decoded.</summary>
        internal static bool WriteCueTrackWav(AudioFileInfo file, string path, CancellationToken ct = default)
        {
            // A damaged image, a file removed mid-run or a full temp disk must count as "could not
            // be fingerprinted" for this one track. Thrown out of here it faulted the whole
            // parallel duplicate search, and the next run failed at the same file again.
            try { return WriteCueTrackWavCore(file, path, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                if (AudioAuditorSettings.CrashLoggingEnabled) LocalCrashLogger.Write(error, "Fingerprint CUE track");
                return false;
            }
        }

        private static bool WriteCueTrackWavCore(AudioFileInfo file, string path, CancellationToken ct)
        {
            CueVirtualTracks.Register(file);
            if (!AudioDecoderFactory.TryOpenForPlayback(file.FilePath, out var decoded, ct)) return false;
            try
            {
                if (decoded.Source is not { } source) return false;
                var pcm = new SampleToWaveProvider16(source);
                using var writer = new WaveFileWriter(path, pcm.WaveFormat);
                byte[] buffer = new byte[pcm.WaveFormat.AverageBytesPerSecond];
                for (long remaining = (long)pcm.WaveFormat.AverageBytesPerSecond * FingerprintSeconds; remaining > 0;)
                {
                    ct.ThrowIfCancellationRequested();
                    int read = pcm.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                    if (read == 0) break;
                    writer.Write(buffer, 0, read);
                    remaining -= read;
                }
                return true;
            }
            finally { decoded.Dispose(); }
        }

        /// <summary>
        /// Look up a fingerprint on the AcoustID service.
        /// Requires an API key (register at https://acoustid.org/new-application).
        /// </summary>
        public static Task<List<AcoustIdResult>> Lookup(string fingerprint, int duration, string apiKey, CancellationToken ct = default)
            => Lookup(_http, fingerprint, duration, apiKey, ct);

        internal static async Task<List<AcoustIdResult>> Lookup(HttpClient client, string fingerprint, int duration, string apiKey, CancellationToken ct)
        {
            var results = new List<AcoustIdResult>();
            ct.ThrowIfCancellationRequested();
            if (AudioAuditorSettings.OfflineMode || string.IsNullOrWhiteSpace(apiKey)) return results;

            try
            {
                // AcoustID API v2
                var url = $"https://api.acoustid.org/v2/lookup?" +
                          $"client={Uri.EscapeDataString(apiKey)}" +
                          $"&duration={duration}" +
                          $"&fingerprint={Uri.EscapeDataString(fingerprint)}" +
                          $"&meta=recordings+releasegroups+compress";

                using var response = await client.GetAsync(url, ct);
                if (!response.IsSuccessStatusCode) return results;

                var json = await response.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (!root.TryGetProperty("results", out var resultsArr)) return results;

                foreach (var result in resultsArr.EnumerateArray())
                {
                    double score = result.TryGetProperty("score", out var s) ? s.GetDouble() : 0;
                    if (!result.TryGetProperty("recordings", out var recordings)) continue;

                    foreach (var rec in recordings.EnumerateArray())
                    {
                        var entry = new AcoustIdResult { Score = score };

                        if (rec.TryGetProperty("title", out var t))
                            entry.Title = t.GetString() ?? "";

                        if (rec.TryGetProperty("id", out var id))
                            entry.MusicBrainzRecordingId = id.GetString() ?? "";

                        if (rec.TryGetProperty("artists", out var artists))
                        {
                            var names = new List<string>();
                            foreach (var a in artists.EnumerateArray())
                                if (a.TryGetProperty("name", out var n))
                                    names.Add(n.GetString() ?? "");
                            entry.Artist = string.Join(", ", names);
                        }

                        // Try to get album + year from release groups
                        if (rec.TryGetProperty("releasegroups", out var rgs))
                        {
                            foreach (var rg in rgs.EnumerateArray())
                            {
                                if (rg.TryGetProperty("title", out var at))
                                    entry.Album = at.GetString() ?? "";

                                // Secondarytypes first release date
                                if (rg.TryGetProperty("releases", out var rels))
                                {
                                    foreach (var rel in rels.EnumerateArray())
                                    {
                                        if (rel.TryGetProperty("date", out var dateEl))
                                        {
                                            var dateObj = dateEl.TryGetProperty("year", out var yr)
                                                ? yr.GetInt32()
                                                : (int?)null;
                                            if (dateObj.HasValue)
                                                entry.Year = dateObj;
                                        }
                                        if (rel.TryGetProperty("mediums", out var meds))
                                        {
                                            foreach (var med in meds.EnumerateArray())
                                            {
                                                if (med.TryGetProperty("tracks", out var tracks))
                                                {
                                                    foreach (var trk in tracks.EnumerateArray())
                                                    {
                                                        if (trk.TryGetProperty("position", out var pos))
                                                            entry.TrackNumber = pos.GetInt32();
                                                    }
                                                }
                                            }
                                        }
                                        break; // first release is enough
                                    }
                                }
                                break; // first release group
                            }
                        }

                        results.Add(entry);
                        break; // first recording per result
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }

            return results.OrderByDescending(r => r.Score).ToList();
        }

        /// <summary>
        /// Full identify: fingerprint + lookup in one call.
        /// </summary>
        public static async Task<List<AcoustIdResult>> Identify(string audioPath, string apiKey, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (AudioAuditorSettings.OfflineMode) return new List<AcoustIdResult>();
            var fp = await GetFingerprint(audioPath, ct);
            if (fp == null) return new List<AcoustIdResult>();

            return await Lookup(fp.Value.fingerprint, fp.Value.duration, apiKey, ct);
        }
    }
}
