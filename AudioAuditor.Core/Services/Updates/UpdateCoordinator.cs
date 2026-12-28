using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AudioQualityChecker.Services;

public sealed record AvailableUpdate(UpdateManifest Manifest, UpdatePackage Package, byte[] SignedManifest);
public sealed record StagedUpdate(string JobId, string Product, string TargetExecutable, string Kind);

public static class UpdateCoordinator
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    public static string StateDirectory => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AUDIOAUDITOR_SETTINGS_DIR"))
        ? Path.Combine(AppPaths.LocalAppDataDirectory, "updates") : AppPaths.AppDataPath("updates");
    public static string CurrentVersion => UpdateMetadata.FormatVersion(typeof(UpdateCoordinator).Assembly.GetName().Version!);

    internal static FileStream LockJobs() => SharedFileWriteLock.Acquire(Path.Combine(StateDirectory, "jobs"));

    private static bool IsReferenced(string id)
    {
        foreach (string path in Directory.EnumerateFiles(StateDirectory, "pending-*.json"))
        {
            if (UpdateInstallation.HasReparsePoint(path) || new FileInfo(path).Length > 16384) return true;
            var staged = JsonSerializer.Deserialize<StagedUpdate>(File.ReadAllBytes(path), UpdateMetadata.Json);
            if (!Guid.TryParseExact(staged?.JobId, "N", out _) || string.Equals(id, staged.JobId, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    // Only the owner of a new job or the writer superseding a verified pending pointer
    // can retire it. Never infer ownership from a directory's age or name alone.
    private static void Retire(string id)
    {
        try
        {
            string folder = JobDirectory(id);
            if (UpdateInstallation.HasReparsePoint(folder) || IsReferenced(id)) return;
            foreach (string path in Directory.EnumerateFileSystemEntries(folder))
                if (Path.GetFileName(path) is not ("manifest.json" or "package.exe" or "retired")
                    || Directory.Exists(path) || UpdateInstallation.HasReparsePoint(path)) return;
            WriteAtomic(Path.Combine(folder, "retired"), []);
            File.Delete(Path.Combine(folder, "package.exe"));
            File.Delete(Path.Combine(folder, "manifest.json"));
            File.Delete(Path.Combine(folder, "retired"));
            Directory.Delete(folder, false);
        }
        catch { }
    }

    private static bool CommitPending(StagedUpdate staged, bool manual)
    {
        using var lease = LockJobs();
        var prior = ReadStaged(staged.Product, staged.TargetExecutable);
        if (!UpdatePreferences.Allowed(manual)) return false;
        if (prior != null && ReadStagedManifest(prior) is { } current && ReadStagedManifest(staged) is { } incoming
            && UpdateMetadata.VersionOf(current.Version) > UpdateMetadata.VersionOf(incoming.Version)) return false;
        WriteAtomic(PendingPath(staged.Product, staged.TargetExecutable), JsonSerializer.SerializeToUtf8Bytes(staged, UpdateMetadata.Json));
        if (prior != null) Retire(prior.JobId);
        return true;
    }

    internal static void Complete(StagedUpdate staged)
    {
        using var lease = LockJobs();
        WriteAtomic(Path.Combine(JobDirectory(staged.JobId), "completed"), []);
        if (ReadStaged(staged.Product, staged.TargetExecutable)?.JobId == staged.JobId)
            File.Delete(PendingPath(staged.Product, staged.TargetExecutable));
    }

    internal static void CleanupCompleted()
    {
        try
        {
            if (!Directory.Exists(StateDirectory) || UpdateInstallation.HasReparsePoint(StateDirectory)) return;
            using var lease = LockJobs();
            foreach (string path in Directory.EnumerateFiles(StateDirectory, "apply-*.lock"))
            {
                if (UpdateInstallation.HasReparsePoint(path)) return;
                using var probe = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            foreach (string folder in Directory.EnumerateDirectories(StateDirectory))
            {
                if (!Guid.TryParseExact(Path.GetFileName(folder), "N", out _) || UpdateInstallation.HasReparsePoint(folder)) continue;
                string id = Path.GetFileName(folder);
                if (File.Exists(Path.Combine(folder, "retired"))) { Retire(id); continue; }
                string marker = Path.Combine(folder, "completed");
                if (!File.Exists(marker) || UpdateInstallation.HasReparsePoint(marker)
                    || File.GetLastWriteTimeUtc(marker) > DateTime.UtcNow.AddMinutes(-1) || IsReferenced(id)) continue;
                foreach (string name in new[] { "package.exe", "manifest.json", "request.json", "runner.exe", "completed" })
                {
                    string file = Path.Combine(folder, name);
                    if (UpdateInstallation.HasReparsePoint(file)) break;
                    try { File.Delete(file); } catch { break; }
                }
                try { Directory.Delete(folder, false); } catch { }
            }
        }
        catch { }
    }

    public static async Task<AvailableUpdate?> FindAsync(string product, string executable, CancellationToken ct = default, bool manual = false)
    {
        var policy = UpdatePreferences.Read();
        if (!OperatingSystem.IsWindows() || policy.Offline || (!manual && !policy.CheckForUpdates)) return null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await UpdateChecker.CheckForUpdateAsync(CurrentVersion, timeout.Token);
            // GitHub counts every fetch of the manifest as a release download, so skip it when up to date.
            if (UpdateMetadata.VersionOf(UpdateChecker.LatestVersion) <= UpdateMetadata.VersionOf(CurrentVersion)) return null;
            string? url = UpdateChecker.LatestSignedManifestUrl;
            if (!UpdateChecker.IsTrustedReleaseAssetUrl(url)) return null;
            byte[]? bytes = await DownloadMetadataAsync(url!, false, timeout.Token);
            if (bytes == null) return null;
            var manifest = UpdateMetadata.Verify<UpdateManifest>(bytes);
            if (!UpdateMetadata.ValidManifest(manifest) || UpdateMetadata.VersionOf(manifest!.Version) <= UpdateMetadata.VersionOf(CurrentVersion)
                || UpdateMetadata.VersionOf(manifest.Version) != UpdateMetadata.VersionOf(UpdateChecker.LatestVersion)
                || (product == "gui" && UpdateChecker.LatestDownloadUrl == null)) return null;
            string kind = UpdateInstallation.Detect(product, executable) == null ? "portable" : "installer";
            var package = manifest.Packages.SingleOrDefault(package => package.Product == product && package.Kind == kind);
            if (package == null || !manifest.Packages.Any(package => package.Product == product && package.Kind == "portable")) return null;
            return new(manifest, package, bytes);
        }
        catch { return null; }
    }

    public static async Task<SafetyAdvisory[]> AdvisoriesAsync(string product, string version, CancellationToken ct = default)
    {
        var policy = UpdatePreferences.Read();
        if (policy.Offline || !policy.Advisories) return [];
        string cache = Path.Combine(StateDirectory, "advisories.json");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(8));
            byte[]? bytes = await DownloadMetadataAsync(UpdateMetadata.AdvisoryUrl, true, timeout.Token);
            var incoming = bytes == null ? null : UpdateMetadata.Verify<SafetyAdvisoryFeed>(bytes);
            if (UpdateMetadata.ValidFeed(incoming) && UpdatePreferences.Read() is { Offline: false, Advisories: true })
            {
                Directory.CreateDirectory(StateDirectory);
                using var guard = SharedFileWriteLock.Acquire(cache);
                var previous = ReadFeed(cache);
                if (previous == null || incoming!.Revision >= previous.Revision)
                {
                    WriteAtomic(cache, bytes!);
                    return UpdateMetadata.Applicable(incoming!, product, version);
                }
            }
        }
        catch { }
        if (UpdatePreferences.Read() is not { Offline: false, Advisories: true }) return [];
        var cached = ReadFeed(cache);
        return cached != null && File.GetLastWriteTimeUtc(cache) >= DateTime.UtcNow.AddDays(-1)
            ? UpdateMetadata.Applicable(cached, product, version) : [];
    }

    /// <summary>
    /// The advisories from the last verified feed on disk, without a network request. Null when the
    /// cache is missing, unreadable or older than <paramref name="maxAge"/>, so the caller knows to
    /// fetch with <see cref="AdvisoriesAsync"/>.
    /// </summary>
    public static SafetyAdvisory[]? CachedAdvisories(string product, string version, TimeSpan maxAge)
    {
        if (UpdatePreferences.Read() is not { Offline: false, Advisories: true }) return [];
        string cache = Path.Combine(StateDirectory, "advisories.json");
        try
        {
            if (!File.Exists(cache) || File.GetLastWriteTimeUtc(cache) < DateTime.UtcNow - maxAge) return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        var feed = ReadFeed(cache);
        return feed == null ? null : UpdateMetadata.Applicable(feed, product, version);
    }

    private static SafetyAdvisoryFeed? ReadFeed(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > UpdateMetadata.MaxMetadataBytes) return null;
            var feed = UpdateMetadata.Verify<SafetyAdvisoryFeed>(File.ReadAllBytes(path));
            return UpdateMetadata.ValidFeed(feed) ? feed : null;
        }
        catch { return null; }
    }

    internal static async Task<byte[]?> DownloadMetadataAsync(string url, bool advisory, CancellationToken ct)
    {
        if (UpdatePreferences.Read().Offline) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("AudioAuditor-Updates/1");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        string? final = response.RequestMessage?.RequestUri?.AbsoluteUri;
        if (!response.IsSuccessStatusCode || (advisory ? final != UpdateMetadata.AdvisoryUrl : !UpdateChecker.IsTrustedAssetUrl(final))) return null;
        if (response.Content.Headers.ContentLength > UpdateMetadata.MaxMetadataBytes) return null;
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        using var dest = new MemoryStream();
        byte[] buffer = new byte[8192]; int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            if (dest.Length + read > UpdateMetadata.MaxMetadataBytes) return null;
            dest.Write(buffer, 0, read);
        }
        return dest.ToArray();
    }

    public static async Task<StagedUpdate?> StageAsync(AvailableUpdate update, string product, string executable,
        IProgress<double>? progress = null, CancellationToken ct = default, bool manual = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5)); ct = deadline.Token;
        if (!await UpdatePreferences.AllowedAsync(manual, ct) || !UpdateMetadata.ValidManifest(update.Manifest)
            || update.Package.Product != product || !update.Manifest.Packages.Contains(update.Package)) return null;
        var verified = UpdateMetadata.Verify<UpdateManifest>(update.SignedManifest);
        if (!UpdateMetadata.ValidManifest(verified) || JsonSerializer.Serialize(verified, UpdateMetadata.Json) != JsonSerializer.Serialize(update.Manifest, UpdateMetadata.Json)) return null;
        var existing = ReadStaged(product, executable);
        if (existing != null && existing.Kind == update.Package.Kind && ReadStagedManifest(existing)?.Version == update.Manifest.Version)
        {
            string cachedPackage = Path.Combine(JobDirectory(existing.JobId), "package.exe");
            if (await UpdateMetadata.VerifyPackageAsync(cachedPackage, update.Package, ct)
                && UpdateInstallation.PackageIdentityMatches(cachedPackage, update.Package, update.Manifest.Version)
                && await UpdatePreferences.AllowedAsync(manual, ct)) return existing;
        }
        string id = Guid.NewGuid().ToString("N"), folder = JobDirectory(id);
        string packagePath = Path.Combine(folder, "package.exe");
        bool completed = false;
        try
        {
            Directory.CreateDirectory(folder);
            if (UpdateInstallation.HasReparsePoint(folder)) return null;
            using var response = await Http.GetAsync(update.Package.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode || !UpdateChecker.IsTrustedAssetUrl(response.RequestMessage?.RequestUri?.AbsoluteUri)
                || response.Content.Headers.ContentLength > update.Package.Size) return null;
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(packagePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920]; long total = 0; int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > update.Package.Size || !await UpdatePreferences.AllowedAsync(manual, ct)) return null;
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    progress?.Report((double)total / update.Package.Size);
                }
                await output.FlushAsync(ct);
            }
            if (!await UpdateMetadata.VerifyPackageAsync(packagePath, update.Package, ct)
                || !UpdateInstallation.PackageIdentityMatches(packagePath, update.Package, update.Manifest.Version)
                || !await UpdatePreferences.AllowedAsync(manual, ct)) return null;
            WriteAtomic(Path.Combine(folder, "manifest.json"), update.SignedManifest);
            var staged = new StagedUpdate(id, product, Path.GetFullPath(executable), update.Package.Kind);
            completed = CommitPending(staged, manual);
            return completed ? staged : null;
        }
        catch { return null; }
        finally
        {
            if (!completed) { try { using var lease = LockJobs(); Retire(id); } catch { } }
        }
    }

    public static StagedUpdate? ReadStaged(string product, string executable)
    {
        try
        {
            string path = PendingPath(product, executable);
            if (!File.Exists(path) || new FileInfo(path).Length > 16384) return null;
            var staged = JsonSerializer.Deserialize<StagedUpdate>(File.ReadAllBytes(path), UpdateMetadata.Json);
            return staged != null && staged.Product == product && string.Equals(Path.GetFullPath(staged.TargetExecutable), Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase)
                && Guid.TryParseExact(staged.JobId, "N", out _) && staged.Kind is "portable" or "installer"
                && ReadStagedManifest(staged) is { } manifest && UpdateMetadata.VersionOf(manifest.Version) > UpdateMetadata.VersionOf(CurrentVersion) ? staged : null;
        }
        catch { return null; }
    }

    public static StagedUpdate? QueueForDownload(AvailableUpdate update, string product, string executable)
    {
        if (UpdatePreferences.Read() is not { AutomaticUpdates: true, Offline: false } || !UpdateMetadata.ValidManifest(update.Manifest)
            || update.Package.Product != product || !update.Manifest.Packages.Contains(update.Package)) return null;
        var signed = UpdateMetadata.Verify<UpdateManifest>(update.SignedManifest);
        if (!UpdateMetadata.ValidManifest(signed) || JsonSerializer.Serialize(signed, UpdateMetadata.Json) != JsonSerializer.Serialize(update.Manifest, UpdateMetadata.Json)) return null;
        try
        {
            var existing = ReadStaged(product, executable);
            if (existing != null && ReadStagedManifest(existing)?.Version == update.Manifest.Version) return existing;
            var staged = new StagedUpdate(Guid.NewGuid().ToString("N"), product, Path.GetFullPath(executable), update.Package.Kind);
            bool committed = false;
            try
            {
                WriteAtomic(Path.Combine(JobDirectory(staged.JobId), "manifest.json"), update.SignedManifest);
                committed = CommitPending(staged, false);
                return committed ? staged : null;
            }
            finally
            {
                if (!committed) { using var lease = LockJobs(); Retire(staged.JobId); }
            }
        }
        catch { return null; }
    }

    internal static async Task<bool> DownloadQueuedAsync(UpdatePackage package, string path, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5)); ct = deadline.Token;
        if (!await UpdatePreferences.AllowedAsync(false, ct)) return false;
        string part = path + ".part-" + Guid.NewGuid().ToString("N");
        try
        {
            using var response = await Http.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode || !UpdateChecker.IsTrustedAssetUrl(response.RequestMessage?.RequestUri?.AbsoluteUri)
                || response.Content.Headers.ContentLength > package.Size) return false;
            await using (var source = await response.Content.ReadAsStreamAsync(ct))
            await using (var dest = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920]; long total = 0; int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > package.Size || !await UpdatePreferences.AllowedAsync(false, ct)) return false;
                    await dest.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
            if (!await UpdateMetadata.VerifyPackageAsync(part, package, ct) || !await UpdatePreferences.AllowedAsync(false, ct)) return false;
            File.Move(part, path, true); return true;
        }
        catch { return false; }
        finally { try { File.Delete(part); } catch { } }
    }

    public static UpdateManifest? ReadStagedManifest(StagedUpdate staged)
    {
        try
        {
            string path = Path.Combine(JobDirectory(staged.JobId), "manifest.json");
            if (new FileInfo(path).Length > UpdateMetadata.MaxMetadataBytes) return null;
            var manifest = UpdateMetadata.Verify<UpdateManifest>(File.ReadAllBytes(path));
            return UpdateMetadata.ValidManifest(manifest) ? manifest : null;
        }
        catch { return null; }
    }

    public static string JobDirectory(string id) => Guid.TryParseExact(id, "N", out _) ? Path.Combine(StateDirectory, id) : throw new ArgumentException("Invalid update identifier.");
    internal static string PendingPath(string product, string executable)
    {
        if (product is not ("gui" or "cli")) throw new ArgumentException("Invalid update product.");
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(executable).ToUpperInvariant())));
        return Path.Combine(StateDirectory, "pending-" + product + "-" + hash + ".json");
    }
    internal static void WriteAtomic(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(temp, bytes); File.Move(temp, path, true); }
        finally { try { File.Delete(temp); } catch { } }
    }
}
