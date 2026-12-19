using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioQualityChecker.Services;

public sealed record UpdatePublicKey(string Id, string Modulus, string Exponent);
public sealed record UpdateKeyRing(int SchemaVersion, UpdatePublicKey[] Keys);
public sealed record SignedUpdateEnvelope(string KeyId, string Payload, string Signature);
public sealed record UpdatePackage(string Product, string Kind, string Rid, string Name, string Url, long Size, string Sha256);
public sealed record UpdateManifest(int SchemaVersion, string Version, string Tag, UpdatePackage[] Packages);
public sealed record SafetyAdvisory(string Id, int Revision, string Category, string[] Products,
    string MinVersion, string FixedVersion, string Title, string Message, string Action);
public sealed record SafetyAdvisoryFeed(int SchemaVersion, long Revision, SafetyAdvisory[] Advisories);

public static class UpdateMetadata
{
    public const string ManifestName = "AudioAuditor-updates.json";
    public const string ReleasesUrl = "https://github.com/Angel2mp3/AudioAuditor/releases/latest";
    public const string AdvisoryUrl = "https://raw.githubusercontent.com/Angel2mp3/AudioAuditor/main/updates/advisories.json";
    public const int MaxMetadataBytes = 1024 * 1024;
    public const long MaxPackageBytes = 512L * 1024 * 1024;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, MaxDepth = 16,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    public static IReadOnlyList<UpdatePublicKey> TrustedKeys { get; } = LoadKeys();

    private static UpdatePublicKey[] LoadKeys()
    {
        try
        {
            using var stream = typeof(UpdateMetadata).Assembly.GetManifestResourceStream("AudioAuditor.Core.Resources.update-trust.json");
            return stream == null ? [] : JsonSerializer.Deserialize<UpdateKeyRing>(stream, Json) is { SchemaVersion: 1, Keys: { } keys } ? keys : [];
        }
        catch { return []; }
    }

    public static T? Verify<T>(byte[] bytes, IReadOnlyList<UpdatePublicKey>? keys = null) where T : class
    {
        try
        {
            if (bytes.Length is 0 or > MaxMetadataBytes) return null;
            var envelope = JsonSerializer.Deserialize<SignedUpdateEnvelope>(bytes, Json);
            if (envelope == null) return null;
            var key = (keys ?? TrustedKeys).SingleOrDefault(key => key.Id == envelope.KeyId);
            if (key == null) return null;
            byte[] payload = Convert.FromBase64String(envelope.Payload);
            byte[] signature = Convert.FromBase64String(envelope.Signature);
            if (payload.Length > MaxMetadataBytes || signature.Length > 1024) return null;
            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = Convert.FromBase64String(key.Modulus), Exponent = Convert.FromBase64String(key.Exponent) });
            if (rsa.KeySize < 3072 || !rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) return null;
            return JsonSerializer.Deserialize<T>(payload, Json);
        }
        catch { return null; }
    }

    public static Version? VersionOf(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 32 || value.Any(c => c != '.' && c is not (>= '0' and <= '9'))
            || !Version.TryParse(value, out var parsed) || parsed.Build < 0) return null;
        return new Version(parsed.Major, parsed.Minor, parsed.Build, Math.Max(0, parsed.Revision));
    }

    public static string FormatVersion(Version version) => version.ToString(version.Revision > 0 ? 4 : 3);

    public static string AssetName(string product, string kind) => (product, kind) switch
    {
        ("gui", "portable") => "AudioAuditor.exe", ("gui", "installer") => "AudioAuditor-Setup.exe",
        ("cli", "portable") => "AudioAuditorCLI-win-x64.exe", ("cli", "installer") => "AudioAuditorCLI-Setup.exe", _ => ""
    };

    public static bool ValidManifest(UpdateManifest? manifest)
    {
        if (manifest is not { SchemaVersion: 1, Packages.Length: > 0 and <= 4 } || VersionOf(manifest.Version) == null
            || manifest.Tag is not { Length: > 1 and < 40 } || manifest.Tag[0] is not ('v' or 'V')
            || VersionOf(manifest.Tag[1..]) != VersionOf(manifest.Version)) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return manifest.Packages.All(package => package != null && package.Rid == "win-x64"
            && seen.Add(package.Product + ":" + package.Kind) && package.Name == AssetName(package.Product, package.Kind)
            && package.Name.Length > 0 && package.Size is > 0 and <= MaxPackageBytes && ValidHash(package.Sha256)
            && package.Url == $"https://github.com/Angel2mp3/AudioAuditor/releases/download/{manifest.Tag}/{package.Name}"
            && UpdateChecker.IsTrustedReleaseAssetUrl(package.Url));
    }

    public static bool ValidHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    public static bool ValidFeed(SafetyAdvisoryFeed? feed) => feed is { SchemaVersion: 1, Revision: > 0, Advisories.Length: <= 100 }
        && feed.Advisories.All(advisory => advisory != null)
        && feed.Advisories.Select(advisory => advisory.Id).Distinct(StringComparer.Ordinal).Count() == feed.Advisories.Length
        && feed.Advisories.All(advisory => advisory is { Revision: > 0, Products.Length: > 0 and <= 2 }
            && Token(advisory.Id) && advisory.Category is "security" or "safety"
            && advisory.Products.All(product => product is "gui" or "cli")
            && VersionOf(advisory.MinVersion) is { } min && VersionOf(advisory.FixedVersion) is { } fix && fix > min
            && PlainText(advisory.Title, 160) && PlainText(advisory.Message, 2000) && PlainText(advisory.Action, 500));

    private static bool Token(string? text) => text is { Length: > 0 and <= 80 }
        && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool PlainText(string? text, int max) => text is { Length: > 0 } && text.Length <= max
        && !text.Any(c => (char.IsControl(c) && c != '\n') || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format);

    public static SafetyAdvisory[] Applicable(SafetyAdvisoryFeed feed, string product, string version) =>
        VersionOf(version) is { } current && ValidFeed(feed)
            ? feed.Advisories.Where(advisory => advisory.Products.Contains(product, StringComparer.Ordinal)
                && current >= VersionOf(advisory.MinVersion)! && current < VersionOf(advisory.FixedVersion)!).ToArray() : [];

    public static async Task<bool> VerifyPackageAsync(string path, UpdatePackage package, CancellationToken ct = default)
    {
        try
        {
            if (!ValidHash(package.Sha256) || new FileInfo(path).Length != package.Size) return false;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).Equals(package.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
