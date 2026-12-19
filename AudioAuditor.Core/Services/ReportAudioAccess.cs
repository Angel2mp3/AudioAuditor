using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

/// <summary>Session-only permission for source paths embedded in untrusted reports.</summary>
public sealed class ReportAudioAccess
{
    private readonly bool allowNetwork;
    private readonly StringComparer _pathComparer;
    private readonly HashSet<string> _approved;
    private readonly object _gate = new();

    public ReportAudioAccess(bool allowNetwork = false) : this(allowNetwork, null) { }

    internal ReportAudioAccess(bool allowNetwork, StringComparer? pathComparer)
    {
        this.allowNetwork = allowNetwork;
        _pathComparer = pathComparer ?? (OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        _approved = new HashSet<string>(_pathComparer);
    }
    private static readonly object UnixMountGate = new();
    private static DriveInfo[]? _unixMounts;
    private static DateTime _unixMountsReadUtc;

    public void ApproveShare(string reportPath, string share)
    {
        if (!TryClassify(share, out string? root) || root == null) throw new ArgumentException("Expected a network share.", nameof(share));
        lock (_gate) _approved.Add(Key(reportPath, root));
    }

    public string[] UnapprovedShares(AudioFileInfo row) => SourcePaths(row)
        .Select(path => TryClassify(path, out string? share) ? share : null)
        .Where(share => share != null && !NetworkAllowed(row.ImportedReportPath, share))
        .Select(share => share!).Distinct(_pathComparer).ToArray();

    public bool Allows(AudioFileInfo row)
    {
        foreach (string path in SourcePaths(row))
            if (!TryClassify(path, out string? share) || share != null && !NetworkAllowed(row.ImportedReportPath, share)) return false;
        return !string.IsNullOrWhiteSpace(row.FilePath);
    }

    private bool NetworkAllowed(string report, string share)
    {
        if (AudioAuditorSettings.OfflineMode) return false;
        if (allowNetwork) return true;
        if (string.IsNullOrWhiteSpace(report)) return false;
        lock (_gate) return _approved.Contains(Key(report, share));
    }

    private static string Key(string report, string share) => Path.GetFullPath(report) + "\n" + share;

    private static IEnumerable<string> SourcePaths(AudioFileInfo row)
    {
        yield return CueVirtualTracks.AudioPath(row);
        if (!string.IsNullOrWhiteSpace(row.CueSheetPath)) yield return row.CueSheetPath;
    }

    private static DriveInfo? FindUnixMount(string full)
    {
        lock (UnixMountGate)
        {
            try
            {
                if (_unixMounts == null || DateTime.UtcNow - _unixMountsReadUtc > TimeSpan.FromSeconds(5))
                {
                    _unixMounts = DriveInfo.GetDrives();
                    _unixMountsReadUtc = DateTime.UtcNow;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
            DriveInfo? best = null;
            int bestLength = -1;
            foreach (var mount in _unixMounts)
            {
                if (LongestMountPrefix(full, mount.Name) is not { } root || root.Length <= bestLength) continue;
                best = mount; bestLength = root.Length;
            }
            return best;
        }
    }

    internal static string? LongestMountPrefix(string full, string mount)
    {
        try
        {
            string root = Path.GetFullPath(mount);
            string trimmed = Path.TrimEndingDirectorySeparator(root);
            if (full.Equals(trimmed, StringComparison.Ordinal)) return root;
            string prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            return full.StartsWith(prefix, StringComparison.Ordinal) ? root : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException) { return null; }
    }

    internal static bool TryClassify(string path, out string? share)
    {
        share = null;
        try
        {
            if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl)) return false;
            string normalized = path.Replace('/', '\\');
            if (normalized.StartsWith(@"\\?\", StringComparison.Ordinal) || normalized.StartsWith(@"\\.\", StringComparison.Ordinal)
                || normalized.StartsWith(@"\??\", StringComparison.Ordinal)) return false;
            foreach (string part in normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                string name = part.Split('.')[0].TrimEnd(' ', '.').ToUpperInvariant();
                if (name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
                    || name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal))
                    && (name[3] is >= '1' and <= '9' or '¹' or '²' or '³')) return false;
            }
            if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
            {
                if (normalized.Contains(':')) return false;
                string[] parts = normalized[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || parts[0] is "." or ".." || parts[1] is "." or ".."
                    || parts[0].Contains(':') || parts[1].Contains(':')) return false;
                share = @"\\" + parts[0] + "\\" + parts[1] + "\\";
                return true;
            }
            string full = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows())
            {
                if (full.IndexOf(':', 2) >= 0) return false;
                string root = Path.GetPathRoot(full)!;
                if (new DriveInfo(root).DriveType == DriveType.Network) share = root;
            }
            else
            {
                if (full is "/dev" or "/proc" or "/sys" || full.StartsWith("/dev/", StringComparison.Ordinal)
                    || full.StartsWith("/proc/", StringComparison.Ordinal) || full.StartsWith("/sys/", StringComparison.Ordinal)) return false;
                if (FindUnixMount(full) is not { } mount || mount.DriveType is DriveType.Unknown or DriveType.NoRootDirectory) return false;
                if (mount.DriveType == DriveType.Network) share = Path.GetFullPath(mount.Name);
            }
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    internal static bool IsRegularFile(string path)
    {
        if (!HasNoReparseAncestors(path)) return false;
        var info = new FileInfo(Path.GetFullPath(path));
        return (info.Attributes & FileAttributes.Directory) == 0 && info.Length > 0;
    }

    internal static bool HasNoReparseAncestors(string path)
    {
        // Check ancestors before descendants so a local link cannot silently redirect to a server.
        string full = Path.GetFullPath(path), root = Path.GetPathRoot(full)!;
        string current = root;
        foreach (string component in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        }
        return true;
    }
}
