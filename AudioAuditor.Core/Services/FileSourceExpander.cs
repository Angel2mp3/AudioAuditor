using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Turns whatever the user dropped on the app into a flat list of analysable audio paths:
    /// playlists become the tracks they reference, archives are extracted, cue sheets are passed
    /// through for the analyzer to expand, and everything else is filtered to supported audio.
    ///
    /// Lifted out of the WPF MainWindow (Windows/Analysis.cs) so the Avalonia build gets the same
    /// behaviour instead of a second implementation that would drift.
    /// </summary>
    public static partial class FileSourceExpander
    {
        internal const long MaxPlaylistBytes = 8L * 1024 * 1024;
        internal const int MaxPlaylistEntries = 10_000;
        internal const int MaxArchiveEntries = 10_000;
        private const long MaxArchiveEntryBytes = 2L * 1024 * 1024 * 1024;
        private const long MaxArchiveTotalBytes = 4L * 1024 * 1024 * 1024;

        /// <summary>
        /// Expands playlist files (.m3u, .m3u8, .pls) into their entries.
        /// Non-playlist paths pass through unchanged; unreadable playlists are skipped.
        /// </summary>
        public static List<string> ExpandPlaylists(IEnumerable<string> paths) => ExpandPlaylists(paths, CancellationToken.None);

        public static List<string> ExpandPlaylists(IEnumerable<string> paths, CancellationToken cancellationToken,
            Action<string, Exception>? onError = null)
            => ExpandPlaylists(paths, cancellationToken, onError, new PlaylistAudioAccess());

        public static List<string> ExpandPlaylists(IEnumerable<string> paths, CancellationToken cancellationToken,
            Action<string, Exception>? onError, PlaylistAudioAccess access)
            => ExpandPlaylistsCore(paths, cancellationToken, onError, access,
                new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal), 0);

        private static List<string> ExpandPlaylistsCore(IEnumerable<string> paths, CancellationToken cancellationToken,
            Action<string, Exception>? onError, PlaylistAudioAccess access, HashSet<string> visited, int depth,
            Action? onUnavailable = null)
        {
            var result = new List<string>();

            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string ext = Path.GetExtension(path);
                if (!SupportedFormats.PlaylistExtensions.Contains(ext))
                {
                    result.Add(path);
                    continue;
                }

                try
                {
                    string fullPlaylist = Path.GetFullPath(path);
                    if (!visited.Add(fullPlaylist)) continue;
                    if (depth >= 16) throw new InvalidDataException("Playlist nesting is too deep.");
                    if (access.Resolve(path, fullPlaylist, Path.GetDirectoryName(fullPlaylist)!, cancellationToken) == null)
                    {
                        onUnavailable?.Invoke();
                        onError?.Invoke(path, new IOException("Playlist is unavailable or network access was not approved."));
                        continue;
                    }
                    if (new FileInfo(path).Length > MaxPlaylistBytes) throw new InvalidDataException("Playlist is too large.");
                    int resultStart = result.Count;
                    var playlistDir = Path.GetDirectoryName(path) ?? "";
                    var lines = File.ReadLines(path);
                    int entryCount = 0;
                    bool rejected = false;
                    void AddEntry(string entry)
                    {
                        var resolved = access.Resolve(path, entry, playlistDir, cancellationToken);
                        if (resolved != null)
                        {
                            if (SupportedFormats.PlaylistExtensions.Contains(Path.GetExtension(resolved)))
                                result.AddRange(ExpandPlaylistsCore([resolved], cancellationToken, onError, access, visited, depth + 1));
                            else result.Add(resolved);
                        }
                        else if (!Uri.TryCreate(entry, UriKind.Absolute, out var uri) || uri.IsFile)
                            onError?.Invoke(path, new FileNotFoundException("Playlist entry is missing or access was not approved: " + entry));
                    }

                    if (ext.Equals(".pls", StringComparison.OrdinalIgnoreCase))
                    {
                        // PLS: File1=path, File2=path, ...
                        foreach (var line in lines)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (!line.StartsWith("File", StringComparison.OrdinalIgnoreCase) || !line.Contains('='))
                                continue;
                            if (++entryCount > MaxPlaylistEntries) { rejected = true; break; }

                            var entry = line[(line.IndexOf('=') + 1)..].Trim();
                            AddEntry(entry);
                        }
                    }
                    else
                    {
                        // M3U/M3U8: every non-comment, non-empty line is a path
                        foreach (var line in lines)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var trimmed = line.Trim();
                            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                            if (++entryCount > MaxPlaylistEntries) { rejected = true; break; }

                            AddEntry(trimmed);
                        }
                    }
                    if (rejected)
                    {
                        result.RemoveRange(resultStart, result.Count - resultStart);
                        onUnavailable?.Invoke();
                        onError?.Invoke(path, new InvalidDataException("Playlist contains too many entries."));
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    onUnavailable?.Invoke();
                    onError?.Invoke(path, ex);
                    // Unreadable playlist — nothing to contribute, and failing the whole
                    // drop because one playlist is broken would be worse.
                }
            }

            return result;
        }

        /// <summary>
        /// Resolves one playlist entry to a local file, or null when it is a stream URL or
        /// points at something that is not there.
        /// </summary>
        internal static string? ResolveEntry(string entry, string baseDir)
        {
            return new PlaylistAudioAccess().Resolve(Path.Combine(baseDir, "playlist.m3u"), entry, baseDir);
        }

        /// <summary>
        /// Extracts audio out of archives into a temp directory and returns those paths, along
        /// with any supported audio and cue sheets passed straight through. Anything else is
        /// dropped. Corrupt archives are skipped.
        /// </summary>
        public static List<string> ExtractAudioFromArchives(IEnumerable<string> paths) =>
            ExtractAudioFromArchives(paths, trackTempDirectory: null);

        public static List<string> ExtractAudioFromArchives(IEnumerable<string> paths, Action<string>? trackTempDirectory)
            => ExtractAudioFromArchives(paths, trackTempDirectory, CancellationToken.None);

        public static List<string> ExtractAudioFromArchives(IEnumerable<string> paths, Action<string>? trackTempDirectory, CancellationToken cancellationToken,
            Action<string, Exception>? onError = null)
            => ExtractAudioFromArchives(paths, trackTempDirectory, cancellationToken, onError, new ArchiveExtractionBatch());

        public static List<string> ExtractAudioFromArchives(IEnumerable<string> paths, Action<string>? trackTempDirectory,
            CancellationToken cancellationToken, Action<string, Exception>? onError, ArchiveExtractionBatch batch)
        {
            var result = new List<string>();

            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string ext = Path.GetExtension(path);

                if (SupportedFormats.ArchiveExtensions.Contains(ext) && File.Exists(path))
                {
                    try
                    {
                        result.AddRange(ExtractOne(path, ext, trackTempDirectory, cancellationToken, batch));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        onError?.Invoke(path, ex);
                        // Corrupt or unsupported archive — skip it, keep the rest of the drop.
                    }
                }
                else if (SupportedFormats.AudioExtensions.Contains(ext))
                {
                    result.Add(path);
                }
                else if (ext.Equals(".cue", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                {
                    // Passed through; the analysis pass expands it into per-track entries.
                    result.Add(path);
                }
            }

            return result;
        }

        private static IEnumerable<string> ExtractOne(string archivePath, string ext, Action<string>? trackTempDirectory,
            CancellationToken cancellationToken, ArchiveExtractionBatch batch)
        {
            batch.StartArchive();
            string tempDir = Path.Combine(Path.GetTempPath(), "AudioAuditor_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var extracted = new List<string>();
            var claimed = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            long totalBytes = 0;

            try
            {
                trackTempDirectory?.Invoke(tempDir);
                if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    using var archive = ZipFile.OpenRead(archivePath);
                    batch.ChargeEntries(archive.Entries.Count);
                    if (archive.Entries.Count > MaxArchiveEntries)
                        throw new InvalidDataException("Archive contains too many entries.");

                    foreach (var entry in archive.Entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (string.IsNullOrEmpty(entry.Name) || IsZipSymbolicLink(entry)) continue;
                        if (!SupportedFormats.AudioExtensions.Contains(Path.GetExtension(entry.Name))) continue;
                        if (entry.Length > MaxArchiveEntryBytes)
                            throw new InvalidDataException("Archive entry is too large.");

                        string destination = ClaimDestination(claimed, GetSafeDestination(tempDir, entry.FullName));
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        using var source = entry.Open();
                        ExtractBounded(source, destination, ref totalBytes, cancellationToken, batch);
                        extracted.Add(destination);
                    }
                }
                else
                {
                    using var archive = ArchiveFactory.OpenArchive(archivePath, new ReaderOptions());
                    int entryCount = 0;

                    foreach (var entry in archive.Entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        batch.ChargeEntries(1);
                        if (++entryCount > MaxArchiveEntries)
                            throw new InvalidDataException("Archive contains too many entries.");
                        if (entry.IsDirectory || entry.Key == null || entry.LinkTarget != null) continue;
                        if (!SupportedFormats.AudioExtensions.Contains(Path.GetExtension(entry.Key))) continue;
                        if (entry.Size > MaxArchiveEntryBytes)
                            throw new InvalidDataException("Archive entry is too large.");

                        string destination = ClaimDestination(claimed, GetSafeDestination(tempDir, entry.Key));
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        using var source = entry.OpenEntryStream();
                        ExtractBounded(source, destination, ref totalBytes, cancellationToken, batch);
                        extracted.Add(destination);
                    }
                }

                return extracted;
            }
            catch
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
                throw;
            }
        }

        private static string GetSafeDestination(string tempDir, string entryKey)
        {
            string safeBase = Path.GetFullPath(tempDir) + Path.DirectorySeparatorChar;
            string relative = entryKey.Replace('/', Path.DirectorySeparatorChar);
            string destination = Path.GetFullPath(Path.Combine(tempDir, relative));
            if (!destination.StartsWith(safeBase, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("Archive entry escapes the extraction directory.");
            return destination;
        }

        /// <summary>
        /// Makes a validated destination unique within this archive. Zip permits duplicate entry
        /// names, and two entries differing only in case collide on a Windows filesystem. Extraction
        /// opens with <see cref="FileMode.CreateNew"/> — kept deliberately, since it is what
        /// guarantees an entry can never overwrite something already written — so a collision threw
        /// and the outer handler rejected the *entire* archive. Suffixing the stem keeps both files
        /// instead of losing the whole import to an ordinary duplicate name.
        ///
        /// Runs after <see cref="GetSafeDestination"/>, so the escape check still applies to the
        /// path the archive actually asked for.
        /// </summary>
        private static string ClaimDestination(HashSet<string> claimed, string destination)
        {
            if (claimed.Add(destination)) return destination;

            string dir = Path.GetDirectoryName(destination) ?? "";
            string stem = Path.GetFileNameWithoutExtension(destination);
            string ext = Path.GetExtension(destination);

            for (int n = 2; ; n++)
            {
                string candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
                if (claimed.Add(candidate)) return candidate;
            }
        }

        private static bool IsZipSymbolicLink(ZipArchiveEntry entry) =>
            ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000;

        private static void ExtractBounded(Stream source, string destination, ref long totalBytes,
            CancellationToken cancellationToken, ArchiveExtractionBatch batch)
        {
            try
            {
                using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var buffer = new byte[81920];
                long entryBytes = 0;
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    entryBytes += read;
                    totalBytes += read;
                    batch.ChargeBytes(read);
                    if (entryBytes > MaxArchiveEntryBytes || totalBytes > MaxArchiveTotalBytes)
                        throw new InvalidDataException("Archive expands beyond the allowed size.");
                    output.Write(buffer, 0, read);
                }
            }
            catch
            {
                try { File.Delete(destination); } catch { }
                throw;
            }
        }

        /// <summary>Limits decompression for one discovery or import operation.</summary>
        public sealed class ArchiveExtractionBatch
        {
            private const long ReserveBytes = 512L * 1024 * 1024;
            private const long DiskCheckInterval = 16L * 1024 * 1024;
            private readonly int _maxEntries;
            private readonly long _maxBytes;
            private readonly Func<long> _availableSpace;
            private int _entries;
            private long _bytes, _spaceAtCheck, _bytesAtCheck;

            public ArchiveExtractionBatch()
                : this(20_000, 8L * 1024 * 1024 * 1024, GetTempSpace) { }

            internal ArchiveExtractionBatch(int maxEntries, long maxBytes, Func<long> availableSpace)
            {
                _maxEntries = maxEntries;
                _maxBytes = maxBytes;
                _availableSpace = availableSpace;
            }

            internal void StartArchive()
            {
                if (_entries >= _maxEntries || _bytes >= _maxBytes)
                    throw new InvalidDataException("This import has reached its archive extraction budget.");
                CheckSpace();
            }

            internal void ChargeEntries(int count)
            {
                if (count > _maxEntries - _entries)
                {
                    _entries = _maxEntries;
                    throw new InvalidDataException("This import contains too many archive entries.");
                }
                _entries += count;
            }

            internal void ChargeBytes(int bytes)
            {
                if (bytes > _maxBytes - _bytes)
                {
                    _bytes = _maxBytes;
                    throw new InvalidDataException("Archives in this import expand beyond the allowed size.");
                }
                if (_bytes - _bytesAtCheck >= DiskCheckInterval || bytes > _spaceAtCheck - (_bytes - _bytesAtCheck))
                    CheckSpace();
                if (bytes > _spaceAtCheck - (_bytes - _bytesAtCheck))
                    throw new IOException("The temporary volume has insufficient free space for archive extraction.");
                _bytes += bytes;
            }

            private void CheckSpace()
            {
                _spaceAtCheck = _availableSpace() - ReserveBytes;
                _bytesAtCheck = _bytes;
                if (_spaceAtCheck <= 0)
                    throw new IOException("The temporary volume has insufficient free space for archive extraction.");
            }

            private static long GetTempSpace()
            {
                string path = new DirectoryInfo(Path.GetTempPath()).ResolveLinkTarget(true)?.FullName ?? Path.GetTempPath();
                // The longest mounted root wins, including temp volumes mounted below '/'.
                var drive = DriveInfo.GetDrives()
                    .Where(item => Path.GetRelativePath(item.RootDirectory.FullName, path) is var relative
                        && !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    .MaxBy(item => item.RootDirectory.FullName.Length);
                return (drive ?? new DriveInfo(Path.GetPathRoot(path)!)).AvailableFreeSpace;
            }
        }
    }
}
