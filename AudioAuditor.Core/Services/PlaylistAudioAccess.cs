namespace AudioQualityChecker.Services;

/// <summary>Session-only permission for filesystem references embedded in playlists.</summary>
public sealed class PlaylistAudioAccess
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly object _gate = new();
    private readonly Dictionary<string, bool> _decisions = new(PathComparer);
    private readonly HashSet<string> _allowedShares = new(PathComparer);
    private readonly Func<string, string, bool>? _approve;
    private readonly Func<string, bool> _exists;
    private readonly Func<string, bool> _noLinks;

    public PlaylistAudioAccess(Func<string, string, bool>? approve = null, IEnumerable<string>? allowedShares = null)
        : this(approve, allowedShares, File.Exists, ReportAudioAccess.HasNoReparseAncestors) { }

    internal PlaylistAudioAccess(Func<string, string, bool>? approve, IEnumerable<string>? allowedShares,
        Func<string, bool> exists, Func<string, bool> noLinks)
    {
        _approve = approve;
        _exists = exists;
        _noLinks = noLinks;
        foreach (string path in allowedShares ?? [])
        {
            if (!ReportAudioAccess.TryClassify(path, out string? share) || share == null
                || !PathComparer.Equals(NormalizeShareRoot(path), NormalizeShareRoot(share)))
                throw new ArgumentException("Playlist network permission requires a share root.", nameof(allowedShares));
            _allowedShares.Add(NormalizeShareRoot(share));
        }
    }

    internal static string NormalizeShareRoot(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    public bool Allows(string playlist, string path)
    {
        if (!ReportAudioAccess.TryClassify(path, out string? share)) return false;
        if (share == null) return true;
        if (AudioAuditorSettings.OfflineMode) return false;
        lock (_gate)
        {
            string key = Path.GetFullPath(playlist) + "\n" + share;
            if (!_decisions.TryGetValue(key, out bool granted))
            {
                granted = _allowedShares.Contains(NormalizeShareRoot(share)) || (_approve?.Invoke(playlist, share) ?? false);
                _decisions[key] = granted;
            }
            return granted && !AudioAuditorSettings.OfflineMode;
        }
    }

    internal string? Resolve(string playlist, string entry, string baseDirectory, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        try
        {
            if (Uri.TryCreate(entry, UriKind.Absolute, out var uri))
            {
                if (!uri.IsFile) return null;
                entry = uri.LocalPath;
            }
            if (!ReportAudioAccess.TryClassify(entry, out string? share)) return null;
            // Unix path resolution can turn a UNC reference into a local filename.
            // Mounted network shares have native absolute paths and still go through Allows.
            if (!OperatingSystem.IsWindows() && share?.StartsWith(@"\\", StringComparison.Ordinal) == true) return null;
            string full = Path.GetFullPath(Path.Combine(baseDirectory, entry));
            if (!Allows(playlist, full)) return null;
            cancellation.ThrowIfCancellationRequested();
            if (!_noLinks(full) || !Allows(playlist, full)) return null;
            return _exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
    }
}
