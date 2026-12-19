using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace AudioQualityChecker.Services;

public sealed record FileDiscoveryResult(List<string> Roots, List<string> Files, int SkippedSources)
{
    public List<string> TemporaryDirectories { get; init; } = new();
    public void DiscardExtractedFiles()
    {
        string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        foreach (string directory in TemporaryDirectories)
        {
            string full = Path.GetFullPath(directory);
            if (!string.Equals(Path.GetDirectoryName(full), temp, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(full).StartsWith("AudioAuditor_", StringComparison.Ordinal)) continue;
            try { Directory.Delete(full, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

public static partial class FileSourceExpander
{
    /// <summary>Builds one unique manifest. Call on a worker thread; callbacks run on that thread.</summary>
    public static FileDiscoveryResult DiscoverSources(IEnumerable<string> paths, CancellationToken cancellationToken = default,
        Action<int>? progress = null, Action<string, Exception>? onError = null)
        => DiscoverSources(paths, cancellationToken, progress, onError, new PlaylistAudioAccess());

    public static FileDiscoveryResult DiscoverSources(IEnumerable<string> paths, CancellationToken cancellationToken,
        Action<int>? progress, Action<string, Exception>? onError, PlaylistAudioAccess playlistAccess)
        => DiscoverSourcesCore(paths, cancellationToken, progress, onError, playlistAccess, null);

    public static FileDiscoveryResult DiscoverSessionSources(IEnumerable<string> roots, IReadOnlyList<string> savedAudio,
        CancellationToken cancellationToken, Action<int>? progress, Action<string, Exception>? onError,
        PlaylistAudioAccess playlistAccess)
        => DiscoverSourcesCore(roots, cancellationToken, progress, onError, playlistAccess, savedAudio);

    private static FileDiscoveryResult DiscoverSourcesCore(IEnumerable<string> paths, CancellationToken cancellationToken,
        Action<int>? progress, Action<string, Exception>? onError, PlaylistAudioAccess playlistAccess,
        IReadOnlyList<string>? savedAudio)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var roots = new List<string>();
        var files = new List<string>();
        var rootSet = new HashSet<string>(comparer);
        var sources = new HashSet<string>(comparer);
        var directories = new HashSet<string>(comparer);
        var output = new HashSet<string>(comparer);
        var temporaryDirectories = new List<string>();
        var archiveBatch = new ArchiveExtractionBatch();
        int skipped = 0;
        bool rootUnavailable = false;
        int availableRoots = 0;
        var failedRoots = new HashSet<string>(comparer);
        var failedDirectories = new List<string>();
        var availableDirectories = new List<string>();
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool IsBelow(string path, string directory) => path.Length > directory.Length
            && path.StartsWith(directory, comparison)
            && (Path.EndsInDirectorySeparator(directory) || Path.DirectorySeparatorChar == path[directory.Length]
                || Path.AltDirectorySeparatorChar == path[directory.Length]);
        void Failed(string path, Exception error) { skipped++; onError?.Invoke(path, error); }
        void AddFile(string path, bool isRoot = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string extension = Path.GetExtension(path);
            if (!SupportedFormats.AudioExtensions.Contains(extension) && !SupportedFormats.ArchiveExtensions.Contains(extension)
                && !SupportedFormats.PlaylistExtensions.Contains(extension) && !extension.Equals(".cue", StringComparison.OrdinalIgnoreCase)) return;
            if (SupportedFormats.AudioExtensions.Contains(extension) || extension.Equals(".cue", StringComparison.OrdinalIgnoreCase))
            {
                if (output.Add(path)) files.Add(path);
            }
            else
            {
                if (!sources.Add(path)) return;
                var expanded = isRoot && savedAudio != null
                    ? ExpandPlaylistsCore([path], cancellationToken, Failed, playlistAccess, new HashSet<string>(comparer), 0,
                        () => rootUnavailable = true)
                    : ExpandPlaylists(new[] { path }, cancellationToken, Failed, playlistAccess);
                foreach (var file in ExtractAudioFromArchives(expanded, temporaryDirectories.Add, cancellationToken, Failed, archiveBatch))
                    if (output.Add(file)) files.Add(file);
            }
            progress?.Invoke(files.Count);
        }
        void Walk(string root)
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.TryPop(out var directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool isRoot = comparer.Equals(directory, root);
                try
                {
                    // Enumerate through the resolved directory so aliases of its children share keys too.
                    directory = new DirectoryInfo(directory).ResolveLinkTarget(true)?.FullName ?? directory;
                    directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
                    if (!directories.Add(directory)) continue;
                    // Enumeration supplies cached attributes; avoid a second metadata request per entry.
                    using var entries = new DirectoryInfo(directory).EnumerateFileSystemInfos().GetEnumerator();
                    while (entries.MoveNext())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var entry = entries.Current;
                        try
                        {
                            if ((entry.Attributes & FileAttributes.Directory) != 0) pending.Push(entry.FullName);
                            else AddFile(entry.FullName);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Failed(entry.FullName, ex); }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (isRoot) rootUnavailable = true;
                    Failed(directory, ex);
                }
            }
        }
        try
        {
            foreach (string path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(path)) continue;
                string? registeredRoot = null;
                bool directoryRoot = false;
                rootUnavailable = false;
                try
                {
                    string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                    if (!rootSet.Add(fullPath)) continue;
                    registeredRoot = fullPath;
                    string extension = Path.GetExtension(fullPath);
                    // Attributes can be unavailable for an offline directory. Known file
                    // types still carry no evidence of ownership over paths below them.
                    directoryRoot = !SupportedFormats.AudioExtensions.Contains(extension)
                        && !SupportedFormats.PlaylistExtensions.Contains(extension)
                        && !SupportedFormats.ArchiveExtensions.Contains(extension)
                        && !extension.Equals(".cue", StringComparison.OrdinalIgnoreCase);
                    if (savedAudio != null) roots.Add(fullPath);
                    var attributes = File.GetAttributes(fullPath);
                    if (savedAudio == null) roots.Add(fullPath);
                    directoryRoot = (attributes & FileAttributes.Directory) != 0;
                    if (directoryRoot) Walk(fullPath);
                    else AddFile(fullPath, isRoot: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    rootUnavailable = true;
                    Failed(path, ex);
                }
                if (savedAudio != null && registeredRoot != null)
                {
                    if (rootUnavailable)
                    {
                        failedRoots.Add(registeredRoot);
                        if (directoryRoot) failedDirectories.Add(registeredRoot);
                    }
                    else
                    {
                        availableRoots++;
                        if (directoryRoot) availableDirectories.Add(registeredRoot);
                    }
                }
            }
            if (savedAudio is { Count: > 0 } && (failedRoots.Count > 0 || availableRoots == 0))
            {
                string session = SessionRestoreService.SessionFilePath;
                string baseDirectory = Path.GetDirectoryName(session)!;
                foreach (string path in savedAudio)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
                        || !SupportedFormats.AudioExtensions.Contains(Path.GetExtension(path)) || output.Contains(path)) continue;
                    string fullPath;
                    try { fullPath = Path.GetFullPath(path); }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { continue; }
                    if (availableRoots > 0
                        && (availableDirectories.Any(root => IsBelow(fullPath, root))
                            || (!failedRoots.Contains(fullPath) && !failedDirectories.Any(root => IsBelow(fullPath, root)))))
                        continue;
                    if (playlistAccess.Resolve(session, fullPath, baseDirectory, cancellationToken) is { } resolved)
                        AddFile(resolved);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new FileDiscoveryResult(roots, files, skipped) { TemporaryDirectories = temporaryDirectories };
        }
        catch
        {
            new FileDiscoveryResult(roots, files, skipped) { TemporaryDirectories = temporaryDirectories }.DiscardExtractedFiles();
            throw;
        }
    }
}
