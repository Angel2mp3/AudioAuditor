namespace AudioQualityChecker.Services;

internal static class ExternalToolPath
{
    internal static string? FindOnPath(string executable, string? searchPath = null)
    {
        if (Path.GetFileName(executable) != executable) throw new ArgumentException("Expected an executable filename.", nameof(executable));
        foreach (string entry in (searchPath ?? Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string directory = OperatingSystem.IsWindows() ? entry.Trim('"') : entry;
            if (!Path.IsPathFullyQualified(directory)) continue;
            try
            {
                string candidate = Path.GetFullPath(Path.Combine(directory, executable));
                if (File.Exists(candidate)) return candidate;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { }
        }
        return null;
    }
}
