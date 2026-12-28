using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace AudioQualityChecker.Services;

public sealed class FfmpegPackage
{
    public string Rid { get; set; } = "";
    public string Version { get; set; } = "";
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Bytes { get; set; }
    public Dictionary<string, string> Files { get; set; } = new();
}
public sealed record FfmpegToolStatus(bool Available, string? Path, string Message, bool Managed);
public sealed record FfmpegInstallProgress(long Received, long Total, string Message);

/// <summary>Optional, hash-pinned FFmpeg packages built from verified official release sources.</summary>
public static class FfmpegToolService
{
    private sealed class Catalog { public int SchemaVersion { get; set; } public FfmpegPackage[] Packages { get; set; } = Array.Empty<FfmpegPackage>(); }
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly Lazy<FfmpegPackage[]> Packages = new(() =>
    {
        using var stream = typeof(FfmpegToolService).Assembly.GetManifestResourceStream("AudioQualityChecker.Resources.ffmpeg-packages.json")
            ?? throw new InvalidDataException("The extended-format package catalog is missing.");
        var catalog = JsonSerializer.Deserialize<Catalog>(stream, JsonOptions);
        if (catalog is not { SchemaVersion: 1, Packages: not null }) throw new InvalidDataException("Invalid extended-format package catalog.");
        return catalog.Packages;
    });
    private static readonly SemaphoreSlim InstallGate = new(1, 1);
    private static readonly object ProbeVerificationGate = new();
    private static (string Identity, string? Probe)? verifiedProbe;
    private const string ReleasePrefix = "https://github.com/Angel2mp3/AudioAuditor/releases/download/";
    public static string ToolsDirectory => Path.Combine(AppPaths.LocalAppDataDirectory, "tools", "ffmpeg");
    private static string MarkerPath => Path.Combine(ToolsDirectory, "current.json");
    private static string SettingsPath => AppPaths.AppDataPath("options.txt");
    private static string ExecutableName => OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
    public static string Platform => (OperatingSystem.IsWindows() ? "win-" : OperatingSystem.IsLinux() ? "linux-" : "osx-") + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
    public static bool CanInstall => Packages.Value.Any(p => p.Rid == Platform);

    internal static string? FindVerifiedProbe()
    {
        string? executable = AudioConversionService.FindFfmpeg();
        if (executable == null || !Path.IsPathFullyQualified(executable)) return null;
        return VerifyProbePair(executable);
    }

    internal static string? VerifyProbePair(string executable)
    {
        try
        {
            string probe = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(executable))!, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
            var ffmpeg = new FileInfo(executable); var ffprobe = new FileInfo(probe);
            if (!ffmpeg.Exists || !ffprobe.Exists || (ffmpeg.Attributes & FileAttributes.ReparsePoint) != 0 ||
                (ffprobe.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            string identity = string.Join("|", ffmpeg.FullName, ffmpeg.Length, ffmpeg.LastWriteTimeUtc.Ticks,
                ffprobe.FullName, ffprobe.Length, ffprobe.LastWriteTimeUtc.Ticks);
            lock (ProbeVerificationGate)
            {
                if (verifiedProbe is { } cached && cached.Identity == identity) return cached.Probe;
                // Hashing a user-installed FFmpeg (often 200+ MB per binary) never matches the
                // catalog, and every new process used to pay for it again before the first cached
                // result could be served. Only rejections are remembered across processes: a forged
                // entry can at worst disable the optional tool, never vouch for one.
                if (IsKnownUnverified(identity))
                {
                    verifiedProbe = (identity, null);
                    return null;
                }
                ProbeHashing?.Invoke(ffmpeg.FullName);
                var packages = Packages.Value.Where(p => p.Rid == Platform).ToArray();
                using var first = ffmpeg.OpenRead(); using var second = ffprobe.OpenRead();
                string firstHash = Convert.ToHexString(SHA256.HashData(first));
                string secondHash = Convert.ToHexString(SHA256.HashData(second));
                if (!packages.Any(p => p.Files.TryGetValue(ffmpeg.Name, out var a) && firstHash.Equals(a, StringComparison.OrdinalIgnoreCase)
                    && p.Files.TryGetValue(ffprobe.Name, out var b) && secondHash.Equals(b, StringComparison.OrdinalIgnoreCase)))
                {
                    verifiedProbe = (identity, null);
                    RememberUnverified(identity);
                    return null;
                }
                verifiedProbe = (identity, probe);
                return probe;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>Called with the FFmpeg path each time a probe pair is actually hashed. Tests only.</summary>
    internal static Action<string>? ProbeHashing;
    internal static string? UnverifiedProbeStoreOverride;
    private const int MaxRememberedUnverified = 16;
    private static string UnverifiedProbeStore => UnverifiedProbeStoreOverride ?? AppPaths.AppDataPath("ffmpeg-unverified.txt");

    /// <summary>Forgets the in-process verdict, as a new process would. Tests only.</summary>
    internal static void ResetProbeVerdictForTests()
    {
        lock (ProbeVerificationGate) verifiedProbe = null;
    }

    // A catalog update can start vouching for a binary that was rejected before, so a remembered
    // rejection only counts against the catalog that made it.
    private static string StoreKey(string identity) =>
        string.Join(",", Packages.Value.Where(p => p.Rid == Platform).Select(p => p.Version)) + "|" + identity;

    private static bool IsKnownUnverified(string identity)
    {
        string key = StoreKey(identity);
        try { return File.Exists(UnverifiedProbeStore) && File.ReadLines(UnverifiedProbeStore).Any(line => line == key); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void RememberUnverified(string identity)
    {
        try
        {
            string path = UnverifiedProbeStore, key = StoreKey(identity);
            var lines = File.Exists(path) ? File.ReadLines(path).Where(l => l.Length > 0 && l != key).ToList() : new List<string>();
            lines.Add(key);
            if (lines.Count > MaxRememberedUnverified) lines.RemoveRange(0, lines.Count - MaxRememberedUnverified);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllLines(temporary, lines);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static string? SelectedExecutable
    {
        get
        {
            try { return File.ReadLines(SettingsPath).LastOrDefault(l => l.StartsWith("FfmpegPath=", StringComparison.Ordinal))?[11..] is { Length: > 0 } value ? value : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    public static async Task SelectExecutableAsync(string path, CancellationToken token = default)
    {
        path = Path.GetFullPath(path);
        string output = await ExternalMediaTool.RunAsync(path, new[] { "-version" }, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        if (!output.StartsWith("ffmpeg version ", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Select an FFmpeg executable.");
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        OptionsFileStore.Merge(SettingsPath, new Dictionary<string, string?> { ["FfmpegPath"] = path });
        AudioConversionService.ResetCache();
    }

    public static void UseAutomaticDiscovery()
    {
        OptionsFileStore.Merge(SettingsPath, new Dictionary<string, string?> { ["FfmpegPath"] = null });
        AudioConversionService.ResetCache();
    }

    public static FfmpegToolStatus GetStatus()
    {
        string? path = AudioConversionService.FindFfmpeg();
        bool managed = path != null && path.StartsWith(Path.GetFullPath(ToolsDirectory) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        return new(path != null, path, path == null ? "Extended formats are not enabled." : "Extended formats are available.", managed);
    }

    internal static string? GetManagedExecutable()
    {
        try
        {
            string id = JsonSerializer.Deserialize<string>(File.ReadAllText(MarkerPath)) ?? "";
            var package = Packages.Value.FirstOrDefault(p => PackageId(p) == id && p.Rid == Platform);
            if (package == null) return null;
            string directory = Path.Combine(ToolsDirectory, id);
            return VerifyDirectory(package, directory) ? Path.Combine(directory, ExecutableName) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static async Task InstallAsync(IProgress<FfmpegInstallProgress>? progress = null, CancellationToken token = default)
    {
        if (AudioAuditorSettings.OfflineMode) throw new InvalidOperationException("Turn off offline mode before downloading extended formats.");
        var package = Packages.Value.SingleOrDefault(p => p.Rid == Platform)
            ?? throw new NotSupportedException("Automatic extended-format setup is unavailable on this platform. Select an installed FFmpeg executable instead.");
        ValidatePackage(package);
        await InstallGate.WaitAsync(token).ConfigureAwait(false);
        string archive = Path.Combine(ToolsDirectory, ".download-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            Directory.CreateDirectory(ToolsDirectory);
            using var transaction = SharedFileWriteLock.Acquire(Path.Combine(ToolsDirectory, "install.lock"));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(10));
            using var http = new HttpClient();
            http.DefaultRequestHeaders.UserAgent.ParseAdd(AppVersion.UserAgent("extended-formats"));
            using var response = await http.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long size && size != package.Bytes) throw new InvalidDataException("The extended-format download has an unexpected size.");
            await using (var input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false))
            await using (var output = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[65536]; long received = 0;
                while (true)
                {
                    int count = await input.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
                    if (count == 0) break;
                    received += count;
                    if (received > package.Bytes) throw new InvalidDataException("The extended-format download exceeds its expected size.");
                    await output.WriteAsync(buffer.AsMemory(0, count), deadline.Token).ConfigureAwait(false);
                    progress?.Report(new(received, package.Bytes, "Downloading extended formats…"));
                }
            }
            progress?.Report(new(package.Bytes, package.Bytes, "Verifying extended formats…"));
            await InstallArchiveAsync(package, archive, ToolsDirectory, token, ValidateExecutablesAsync).ConfigureAwait(false);
            AudioConversionService.ResetCache();
            progress?.Report(new(package.Bytes, package.Bytes, "Extended formats are ready."));
        }
        finally { try { File.Delete(archive); } finally { InstallGate.Release(); } }
    }

    internal static async Task InstallArchiveAsync(FfmpegPackage package, string archive, string root, CancellationToken token,
        Func<string, CancellationToken, Task>? validate = null)
    {
        ValidatePackage(package);
        using (var file = File.OpenRead(archive))
            if (file.Length != package.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)).Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The extended-format package failed SHA-256 verification.");
        Directory.CreateDirectory(root);
        string staging = Path.Combine(root, ".staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            using var zip = ZipFile.OpenRead(archive);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long extracted = 0;
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                string name = entry.FullName;
                if (!package.Files.ContainsKey(name) || !seen.Add(name) || (entry.ExternalAttributes >> 16 & 0xf000) == 0xa000)
                    throw new InvalidDataException("Unexpected file in the extended-format package.");
                extracted = checked(extracted + entry.Length);
                if (extracted > 512L * 1024 * 1024) throw new InvalidDataException("The extended-format package is too large.");
                string target = SafePath(staging, name);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using var input = entry.Open();
                await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await input.CopyToAsync(output, token).ConfigureAwait(false);
            }
            if (seen.Count != package.Files.Count || !VerifyDirectory(package, staging)) throw new InvalidDataException("The installed files failed SHA-256 verification.");
            if (!OperatingSystem.IsWindows())
                foreach (string name in new[] { "ffmpeg", "ffprobe" }) File.SetUnixFileMode(Path.Combine(staging, name), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (validate != null) await validate(staging, token).ConfigureAwait(false);
            string destination = Path.Combine(root, PackageId(package));
            if (Directory.Exists(destination))
            {
                if (!VerifyDirectory(package, destination)) throw new IOException("Remove the damaged managed FFmpeg installation, then retry setup.");
            }
            else Directory.Move(staging, destination);
            string marker = Path.Combine(root, ".current-" + Guid.NewGuid().ToString("N"));
            try
            {
                await File.WriteAllTextAsync(marker, JsonSerializer.Serialize(PackageId(package)), token).ConfigureAwait(false);
                File.Move(marker, Path.Combine(root, "current.json"), overwrite: true);
            }
            finally { File.Delete(marker); }
        }
        finally { DeleteOwnedDirectory(staging); }
    }

    internal static async Task ValidateExecutablesAsync(string directory, CancellationToken token)
    {
        string suffix = OperatingSystem.IsWindows() ? ".exe" : "";
        foreach (string name in new[] { "ffmpeg", "ffprobe" })
        {
            string version = await ExternalMediaTool.RunAsync(Path.Combine(directory, name + suffix), new[] { "-version" }, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
            if (!version.StartsWith(name + " version 9.0.2", StringComparison.Ordinal)) throw new InvalidDataException("The verified extended-format tools could not run on this system.");
        }
        string license = await ExternalMediaTool.RunAsync(Path.Combine(directory, "ffmpeg" + suffix), new[] { "-L" }, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
        if (!license.Contains("GNU Lesser General Public", StringComparison.Ordinal)) throw new InvalidDataException("The extended-format tools reported an unexpected license.");
    }

    public static void RemoveManagedInstallation()
    {
        InstallGate.Wait();
        try
        {
            if (!Directory.Exists(ToolsDirectory)) return;
            using var transaction = SharedFileWriteLock.Acquire(Path.Combine(ToolsDirectory, "install.lock"));
            foreach (var package in Packages.Value.Where(p => p.Rid == Platform)) DeleteOwnedDirectory(Path.Combine(ToolsDirectory, PackageId(package)));
            File.Delete(MarkerPath);
            AudioConversionService.ResetCache();
        }
        finally { InstallGate.Release(); }
    }

    private static string PackageId(FfmpegPackage package) => package.Version + "-" + package.Rid + "-" + package.Sha256[..12].ToLowerInvariant();
    private static void ValidatePackage(FfmpegPackage package)
    {
        if (!package.Url.StartsWith(ReleasePrefix, StringComparison.Ordinal) || !Uri.TryCreate(package.Url, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || package.Sha256.Length != 64 || !package.Sha256.All(Uri.IsHexDigit) || package.Bytes is <= 0 or > 256L * 1024 * 1024
            || package.Files.Count is < 3 or > 1000 || package.Version.Length == 0 || package.Version.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '.')
            || package.Rid is not ("win-x64" or "linux-x64" or "linux-arm64")) throw new InvalidDataException("Invalid trusted extended-format package.");
        string suffix = package.Rid.StartsWith("win-", StringComparison.Ordinal) ? ".exe" : "";
        if (!package.Files.ContainsKey("ffmpeg" + suffix) || !package.Files.ContainsKey("ffprobe" + suffix) || !package.Files.ContainsKey("NOTICE.txt"))
            throw new InvalidDataException("The extended-format package is missing required files.");
        foreach (var pair in package.Files)
        {
            _ = SafePath(Path.GetTempPath(), pair.Key);
            if (pair.Value.Length != 64 || !pair.Value.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid file checksum.");
        }
    }
    private static string SafePath(string root, string name)
    {
        if (string.IsNullOrEmpty(name) || name.Contains('\\') || name.Contains(':') || Path.IsPathRooted(name) || name.Split('/').Any(p => p is "" or "." or ".."))
            throw new InvalidDataException("Invalid extended-format package path.");
        string directory = Path.GetFullPath(root);
        // Include the separator so a sibling with the same prefix cannot match.
        if (!Path.EndsInDirectorySeparator(directory)) directory += Path.DirectorySeparatorChar;
        string target = Path.GetFullPath(name, directory);
        if (!target.StartsWith(directory, StringComparison.Ordinal))
            throw new InvalidDataException("Invalid extended-format package path.");
        return target;
    }
    private static bool VerifyDirectory(FfmpegPackage package, string directory)
    {
        foreach (var pair in package.Files)
        {
            string path = SafePath(directory, pair.Key);
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            using var input = File.OpenRead(path);
            if (!Convert.ToHexString(SHA256.HashData(input)).Equals(pair.Value, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }
    private static void DeleteOwnedDirectory(string directory)
    {
        if (!Directory.Exists(directory)) return;
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw new IOException("The managed tools folder cannot be a symbolic link.");
        foreach (string child in Directory.EnumerateDirectories(directory))
            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) throw new IOException("The managed tools folder contains a symbolic link.");
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)) File.Delete(file);
        foreach (string child in Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories).OrderByDescending(p => p.Length)) Directory.Delete(child);
        Directory.Delete(directory);
    }
}
