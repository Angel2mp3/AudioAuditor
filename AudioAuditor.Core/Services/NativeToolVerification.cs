using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace AudioQualityChecker.Services;

/// <summary>Verifies native tools staged by the release build, including their re-signed macOS binaries.</summary>
internal static class NativeToolVerification
{
    internal static bool VerifyFpcalc(string path) => VerifyReleaseTool(path, "1.6.2", ExpectedDigest(
        linuxX64: "4DC7E0BC8FFF76D07B15FD124D1FE45ED6B08CDD4D9AA14C6948524D4D7A9D96",
        linuxArm64: "3415A892BE65246899BD574B848E86FEA48BDB8719A7801A83E2D1835AFE24F7",
        macX64: "5977AF6EC6D675AFE3335B4ACADA01149F16A4EA3F1EF5B1D6CB9C2845820F41",
        macArm64: "5977AF6EC6D675AFE3335B4ACADA01149F16A4EA3F1EF5B1D6CB9C2845820F41"));

    internal static bool VerifyCambia(string path) => VerifyReleaseTool(path, "0.2.1", ExpectedDigest(
        linuxX64: "D7CEE5EED1CD649734BEDC2454C061AA534DABD581F28D33D4013AFB46D32761",
        linuxArm64: null,
        macX64: null,
        macArm64: "5FC494277E3ECF2AE0858B77790692566B5EA5E0865DB157FA2E7FEFA4C91EF9"));

    private static string? ExpectedDigest(string? linuxX64, string? linuxArm64, string? macX64, string? macArm64)
    {
        if (OperatingSystem.IsWindows()) return null;
        Architecture architecture = RuntimeInformation.ProcessArchitecture;
        if (OperatingSystem.IsLinux()) return architecture == Architecture.X64 ? linuxX64 : architecture == Architecture.Arm64 ? linuxArm64 : null;
        if (OperatingSystem.IsMacOS()) return architecture == Architecture.X64 ? macX64 : architecture == Architecture.Arm64 ? macArm64 : null;
        return null;
    }

    internal static string? ExpectedReleaseDigest(string path, string version, string? fallback)
    {
        try
        {
            string marker = path + ".audioauditor-release";
            if (!File.Exists(marker)) return fallback;
            string[] lines = File.ReadAllLines(marker);
            if (lines.Length is < 1 or > 2 || !lines[0].Trim().Equals(version, StringComparison.Ordinal)) return null;
            if (lines.Length == 1) return fallback;
            const string prefix = "sha256=";
            string digest = lines[1].Trim();
            if (!digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
            digest = digest[prefix.Length..];
            return digest.Length == 64 && digest.All(Uri.IsHexDigit) ? digest.ToUpperInvariant() : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool VerifyReleaseTool(string path, string version, string? expected)
    {
        if (OperatingSystem.IsWindows()) return true;
        if (!File.Exists(path + ".audioauditor-release")) return true;
        return Verify(path, ExpectedReleaseDigest(path, version, expected));
    }

    private static bool Verify(string path, string? expected)
    {
        if (OperatingSystem.IsWindows()) return true;
        if (expected is null) return false;
        try
        {
            if (!File.Exists(path)) return false;
            const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            if ((File.GetUnixFileMode(path) & execute) == 0) return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.SequentialScan);
            return Convert.ToHexString(SHA256.HashData(stream)).Equals(expected, StringComparison.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }
}
