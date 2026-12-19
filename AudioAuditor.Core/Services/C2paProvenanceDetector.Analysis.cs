using System.Security.Cryptography;
using System.Text.Json;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

public static partial class C2paProvenanceDetector
{
    private static readonly HashSet<string> SupportedExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".wav", ".mp3", ".m4a", ".mp4", ".m4b", ".m4r", ".3gp"
        };

    public static AiEvidenceRecord Analyze(string filePath, CancellationToken cancellationToken = default)
    {
        if (!SupportedExtensions.Contains(Path.GetExtension(filePath)))
            return Record(AiEvidenceOutcome.Unsupported, "C2PA is not supported for this audio container.");
        if (!TryFindVerifiedTool(out ToolIdentity? tool, out string unavailable))
            return Record(AiEvidenceOutcome.Unavailable, unavailable);

        try
        {
            ToolResult result = RunToolAsync(tool!, filePath, cancellationToken).GetAwaiter().GetResult();
            if (result.ExitCode != 0)
                return IsNoClaimMessage(result.Error)
                    ? Record(AiEvidenceOutcome.NotDetected, "No C2PA manifest was found.", tool!.Version)
                    : Record(AiEvidenceOutcome.Error, "C2PA validation could not be completed.", tool!.Version);
            return ParseToolJson(result.Output, tool!.Version);
        }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException)
        {
            return Record(AiEvidenceOutcome.TimedOut, "C2PA validation timed out.", tool!.Version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or InvalidOperationException or JsonException
                                   or CryptographicException)
        {
            return Record(AiEvidenceOutcome.Error, "C2PA validation failed safely.", tool!.Version);
        }
    }

    internal static bool VerifyPinnedFile(string path, string expectedSha256, out string error)
    {
        error = "";
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                error = "A required provenance component is missing.";
                return false;
            }
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                error = "A provenance component cannot be a link or reparse point.";
                return false;
            }
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            string actual = Convert.ToHexString(SHA256.HashData(stream));
            if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                error = "A provenance component failed its SHA-256 allowlist check.";
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or CryptographicException)
        {
            error = "A provenance component could not be verified.";
            return false;
        }
    }

    private static bool IsNoClaimMessage(string message) =>
        message.Contains("No claim found", StringComparison.OrdinalIgnoreCase)
        || message.Contains("manifest not found", StringComparison.OrdinalIgnoreCase)
        || message.Contains("no manifest", StringComparison.OrdinalIgnoreCase);
}
