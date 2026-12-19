namespace AudioQualityChecker.Services;

public static partial class C2paProvenanceDetector
{
    /// <summary>Whether the pinned offline verifier is present and passes its digest checks.</summary>
    public static AiDetectorPackStatus GetToolStatus() =>
        TryFindVerifiedTool(out ToolIdentity? identity, out string error)
            ? new(true, identity!.Version, "The pinned C2PA verifier is ready.")
            : new(false, "", error);

    private static bool TryFindVerifiedTool(out ToolIdentity? identity, out string error)
    {
        identity = null;
        error = "The verified C2PA verifier is not installed.";
        if (!OperatingSystem.IsWindows()) return TryFindNativeTool(out identity, out error);
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitOperatingSystem)
        {
            error = "This build does not include a verified C2PA verifier for the current platform.";
            return false;
        }

        var candidates = new List<string>();
        string? configured = Environment.GetEnvironmentVariable("AUDIOAUDITOR_C2PATOOL");
        if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(configured);
        foreach (string root in AppPaths.SidecarSearchDirectories)
        {
            candidates.Add(Path.Combine(root, "third-party", "c2pa", "c2patool.exe"));
            candidates.Add(Path.Combine(root, "c2patool.exe"));
        }

        foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string fullPath;
            try { fullPath = Path.GetFullPath(candidate); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            if (!File.Exists(fullPath)) continue;
            if (!VerifyPinnedFile(fullPath, WindowsX64Sha256, out error)) continue;

            string directory = Path.GetDirectoryName(fullPath)!;
            string trustList = Path.Combine(directory, "C2PA-TRUST-LIST.pem");
            string settings = Path.Combine(directory, "settings.json");
            if (!VerifyPinnedFile(trustList, TrustListSha256, out error)) continue;
            if (!VerifyPinnedFile(settings, SettingsSha256, out error)) continue;

            identity = new ToolIdentity(fullPath, trustList, settings, PinnedVersion);
            return true;
        }
        return false;
    }

    private sealed record ToolIdentity(string Path, string TrustListPath, string SettingsPath, string Version)
    {
        internal string? NativeSha256 { get; init; }
    }
    private sealed record ToolResult(int ExitCode, string Output, string Error);
}
