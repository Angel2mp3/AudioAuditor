using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AudioQualityChecker.Services;

public static partial class C2paProvenanceDetector
{
    internal const string LinuxX64Sha256 = "A893661F2D9FDC347182C86076B65BFD738F8EB4CE157354BEAC1B5839B63F21";
    internal const string MacUniversalSha256 = "DAA5C37631BA9388AE30AF18ECE470D2926F139FDA8641895AE65A2BAF7D6D57";
    internal static string? NativeDigest(bool linux, bool mac, Architecture architecture) =>
        linux && architecture == Architecture.X64 ? LinuxX64Sha256
        : mac && architecture is Architecture.X64 or Architecture.Arm64 ? MacUniversalSha256 : null;
    internal static string UnsupportedNativeMessage(bool linux, bool mac, Architecture architecture) =>
        $"A verified C2PA verifier is not bundled for {(linux ? "Linux" : mac ? "macOS" : "this platform")} " +
        $"{(architecture == Architecture.Arm64 ? "ARM64" : architecture == Architecture.X64 ? "x64" : architecture.ToString())}.";

    private static bool TryFindNativeTool(out ToolIdentity? identity, out string error)
    {
        identity = null; error = "The verified C2PA verifier is not installed.";
        string? expected = NativeDigest(OperatingSystem.IsLinux(), OperatingSystem.IsMacOS(), RuntimeInformation.ProcessArchitecture);
        if (expected == null) { error = UnsupportedNativeMessage(OperatingSystem.IsLinux(), OperatingSystem.IsMacOS(), RuntimeInformation.ProcessArchitecture); return false; }
        var candidates = new List<string>();
        string? configured = Environment.GetEnvironmentVariable("AUDIOAUDITOR_C2PATOOL");
        if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(configured);
        foreach (string root in AppPaths.SidecarSearchDirectories)
        {
            candidates.Add(Path.Combine(root, "third-party", "c2pa", "c2patool"));
            candidates.Add(Path.Combine(root, "c2patool"));
        }
        foreach (string candidate in candidates.Distinct(StringComparer.Ordinal))
        {
            string fullPath;
            try { fullPath = Path.GetFullPath(candidate); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            string? releaseDigest = NativeToolVerification.ExpectedReleaseDigest(fullPath, PinnedVersion, expected);
            if (!File.Exists(fullPath) || releaseDigest == null || !VerifyPinnedFile(fullPath, releaseDigest, out error)) continue;
            try
            {
                if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                    && (File.GetUnixFileMode(fullPath) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
                { error = "The verified C2PA verifier is not executable."; continue; }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { error = "The verified C2PA verifier permissions could not be read."; continue; }
            string directory = Path.GetDirectoryName(fullPath)!;
            string trustList = Path.Combine(directory, "C2PA-TRUST-LIST.pem"), settings = Path.Combine(directory, "settings.json");
            if (!VerifyPinnedFile(trustList, TrustListSha256, out error) || !VerifyPinnedFile(settings, SettingsSha256, out error)) continue;
            identity = new(fullPath, trustList, settings, PinnedVersion) { NativeSha256 = releaseDigest }; return true;
        }
        return false;
    }

    private static async Task<ToolResult> RunNativeToolAsync(ToolIdentity tool, string filePath, string expected, CancellationToken cancellationToken)
    {
        void Verify()
        {
            if (!VerifyPinnedFile(tool.Path, expected, out string error)
                || !VerifyPinnedFile(tool.TrustListPath, TrustListSha256, out error)
                || !VerifyPinnedFile(tool.SettingsPath, SettingsSha256, out error)) throw new InvalidOperationException(error);
        }
        Verify();
        var start = new ProcessStartInfo(tool.Path) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(tool.Path)! };
        start.ArgumentList.Add("--settings"); start.ArgumentList.Add(tool.SettingsPath); start.ArgumentList.Add(filePath);
        start.Environment["C2PATOOL_TRUST_ANCHORS"] = tool.TrustListPath;
        using var process = new Process { StartInfo = start };
        var result = await RunVerifierProcessAsync(process, ToolTimeout, MaxToolWorkingSetBytes, cancellationToken).ConfigureAwait(false);
        Verify();
        return new(result.ExitCode, result.Output, result.Error);
    }
}
