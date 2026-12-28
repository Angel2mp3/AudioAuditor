using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace AudioQualityChecker.Services;

public sealed record InstalledUpdateScope(string Directory, bool AllUsers);
public sealed record UpdateLaunchRequest(StagedUpdate Staged, int ParentPid, long ParentStartTicks,
    bool Restart, string[] Arguments, string WorkingDirectory, bool AllowElevation, bool Manual, bool DownloadPending);
public sealed record UpdateApplyResult(bool Applied, string Message);

public static class UpdateInstallation
{
    public const string HelperSwitch = "--audioauditor-update-helper";
    public const string SkipOnceSwitch = "--skip-staged-update";
    public const string GuiAppId = "{8F1C5E4A-3B7D-4A2E-9C6F-AA10D2B7E944}";
    public const string CliAppId = "{C013DE7A-C1A3-4B68-A4B4-B9D91E370F64}";

    public static InstalledUpdateScope? Detect(string product, string executable)
    {
        if (!OperatingSystem.IsWindows() || product is not ("gui" or "cli")) return null;
        string id = product == "gui" ? GuiAppId : CliAppId;
        string name = product == "gui" ? "AudioAuditor.exe" : "audioauditor.exe";
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + id + "_is1");
                if (key?.GetValue("InstallLocation") is not string directory || string.IsNullOrWhiteSpace(directory)) continue;
                if (string.Equals(Path.GetFullPath(Path.Combine(directory, name)), Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase))
                    return new(Path.GetFullPath(directory), hive == RegistryHive.LocalMachine);
            }
            catch { }
        }
        return null;
    }

    public static bool IsProductExecutable(string product, string path)
    {
        try
        {
            if (product is not ("gui" or "cli") || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                || !File.Exists(path) || HasReparsePoint(path)) return false;
            return FileVersionInfo.GetVersionInfo(path).ProductName == (product == "gui" ? "AudioAuditor" : "AudioAuditorCLI");
        }
        catch { return false; }
    }

    public static bool PackageIdentityMatches(string path, UpdatePackage package, string version)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            string expected = package.Product == "gui" ? "AudioAuditor" : package.Kind == "installer" ? "AudioAuditor CLI" : "AudioAuditorCLI";
            var actual = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
            return info.ProductName?.Trim() == expected && actual == UpdateMetadata.VersionOf(version);
        }
        catch { return false; }
    }

    internal static bool HasReparsePoint(string path)
    {
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
        return false;
    }

    public static bool CanRunHelper => OperatingSystem.IsWindows() && Environment.ProcessPath is { } path && IsSingleFileBundle(path);

    internal static bool IsSingleFileBundle(string path)
    {
        try
        {
            // Fully extracted single-file builds have a nonempty Assembly.Location.
            // Read the apphost bundle marker and its patched header offset instead.
            using var input = File.OpenRead(path);
            if (input.Length > UpdateMetadata.MaxPackageBytes) return false;
            byte[] markerBytes = Convert.FromHexString("8B1202B96A612038727B930214D7A03213F5B9E6EFAE3318EE3B2DCE24B36AAE");
            byte[] buffer = new byte[65536];
            int carry = 0, read; long offset = 0;
            while ((read = input.Read(buffer, carry, buffer.Length - carry)) > 0)
            {
                int length = carry + read;
                int marker = buffer.AsSpan(0, length).IndexOf(markerBytes);
                if (marker >= 0)
                {
                    if (marker < 8) return false;
                    long header = BitConverter.ToInt64(buffer, marker - 8);
                    return header > offset + marker + 32 && header < input.Length - 12;
                }
                carry = Math.Min(40, length);
                buffer.AsSpan(length - carry, carry).CopyTo(buffer);
                offset += length - carry;
            }
            return false;
        }
        catch { return false; }
    }

    public static bool TryStart(StagedUpdate staged, bool restart, string[] arguments, bool allowElevation, bool manual = false, bool downloadPending = false)
    {
        if (!OperatingSystem.IsWindows() || !UpdatePreferences.Allowed(manual)
            || !CanRunHelper || !IsProductExecutable(staged.Product, staged.TargetExecutable)) return false;
        try
        {
            string source = Environment.ProcessPath!;
            if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(staged.TargetExecutable), StringComparison.OrdinalIgnoreCase)) return false;
            using var lease = UpdateCoordinator.LockJobs();
            if (UpdateCoordinator.ReadStaged(staged.Product, staged.TargetExecutable) != staged) return false;
            string folder = UpdateCoordinator.JobDirectory(staged.JobId);
            if (HasReparsePoint(folder)) return false;
            string runner = Path.Combine(folder, "runner.exe");
            if (HasReparsePoint(runner)) return false;
            File.Copy(source, runner, true);
            using var process = Process.GetCurrentProcess();
            var request = new UpdateLaunchRequest(staged, Environment.ProcessId, process.StartTime.ToUniversalTime().Ticks,
                restart, arguments.Where(arg => arg != SkipOnceSwitch).ToArray(), Environment.CurrentDirectory, allowElevation, manual, downloadPending);
            UpdateCoordinator.WriteAtomic(Path.Combine(folder, "request.json"), JsonSerializer.SerializeToUtf8Bytes(request, UpdateMetadata.Json));
            var start = new ProcessStartInfo(runner) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder };
            start.ArgumentList.Add(HelperSwitch); start.ArgumentList.Add(staged.JobId);
            using var helper = Process.Start(start);
            if (helper == null) return false;
            helper.StandardInput.Close();
            _ = helper.StandardOutput.ReadToEndAsync(); _ = helper.StandardError.ReadToEndAsync();
            return true;
        }
        catch { return false; }
    }

    public static async Task<int> RunHelperAsync(string id, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) return 1;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10)); ct = deadline.Token;
        UpdateLaunchRequest? request = null;
        bool validTarget = false;
        bool canRestart = false, installerStarted = false;
        FileStream? updateLock = null;
        try
        {
            string folder = UpdateCoordinator.JobDirectory(id);
            if (HasReparsePoint(folder) || new FileInfo(Path.Combine(folder, "request.json")).Length > 65536) return 1;
            request = JsonSerializer.Deserialize<UpdateLaunchRequest>(File.ReadAllBytes(Path.Combine(folder, "request.json")), UpdateMetadata.Json);
            if (request == null || request.Staged.JobId != id || !IsProductExecutable(request.Staged.Product, request.Staged.TargetExecutable)) return 1;
            validTarget = true;
            var staged = request.Staged;
            string lockId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(staged.TargetExecutable.ToUpperInvariant())));
            // A file lease survives async continuations; a named Mutex is owned by one thread.
            updateLock = SharedFileWriteLock.Acquire(Path.Combine(UpdateCoordinator.StateDirectory, "apply-" + lockId));
            var elapsed = Stopwatch.StartNew();
            while (ParentAlive(request) || OtherInstances(staged.TargetExecutable))
            {
                if (elapsed.Elapsed > TimeSpan.FromMinutes(5)) return Report(staged, false, "Update deferred: close other AudioAuditor instances and try again.");
                await Task.Delay(250, ct);
            }
            canRestart = true;
            if (!await UpdatePreferences.AllowedAsync(request.Manual, ct)) return 0;
            var manifest = UpdateCoordinator.ReadStagedManifest(staged);
            string packagePath = Path.Combine(folder, "package.exe");
            var package = manifest?.Packages.SingleOrDefault(package => package.Product == staged.Product && package.Kind == staged.Kind);
            if (package != null && request.DownloadPending && !File.Exists(packagePath)
                && !await UpdateCoordinator.DownloadQueuedAsync(package, packagePath, ct))
                return Report(staged, false, "The update download was deferred. The current version remains available.");
            while (OtherInstances(staged.TargetExecutable))
            {
                if (elapsed.Elapsed > TimeSpan.FromMinutes(10)) return Report(staged, false, "Update deferred: other instances are still running.");
                await Task.Delay(250, ct);
            }
            string? version = FileVersionInfo.GetVersionInfo(staged.TargetExecutable).FileVersion;
            if (!IsProductExecutable(staged.Product, staged.TargetExecutable) || package == null || UpdateMetadata.VersionOf(version) == null
                || UpdateMetadata.VersionOf(manifest!.Version) <= UpdateMetadata.VersionOf(version)
                || !await UpdateMetadata.VerifyPackageAsync(packagePath, package, ct)
                || !PackageIdentityMatches(packagePath, package, manifest.Version)) return Report(staged, false, "The staged update could not be verified.");
            var scope = Detect(staged.Product, staged.TargetExecutable);
            if ((scope == null ? "portable" : "installer") != staged.Kind) return Report(staged, false, "The installation changed. Download a new update.");
            UpdateApplyResult result;
            if (!await UpdatePreferences.AllowedAsync(request.Manual, ct)) return 0;
            if (scope == null) result = await ReplacePortableAsync(packagePath, staged.TargetExecutable, package, ct);
            else
            {
                var expected = manifest!.Packages.SingleOrDefault(p => p.Product == staged.Product && p.Kind == "portable");
                if (expected == null) return Report(staged, false, "The installer has no matching portable package.");
                if (scope.AllUsers && !request.AllowElevation) return Report(staged, false, "Update deferred: run audioauditor update from an interactive terminal to approve the installed update.");
                using var pinned = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!Convert.ToHexString(await SHA256.HashDataAsync(pinned, ct)).Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
                    return Report(staged, false, "The staged installer could not be verified.");
                var start = new ProcessStartInfo(packagePath) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden };
                if (scope.AllUsers) start.Verb = "runas";
                start.ArgumentList.Add("/VERYSILENT"); start.ArgumentList.Add("/SUPPRESSMSGBOXES");
                start.ArgumentList.Add("/NORESTART"); start.ArgumentList.Add("/SP-");
                start.ArgumentList.Add("/NOCLOSEAPPLICATIONS"); start.ArgumentList.Add("/NORESTARTAPPLICATIONS");
                start.ArgumentList.Add(scope.AllUsers ? "/ALLUSERS" : "/CURRENTUSER");
                start.ArgumentList.Add("/DIR=" + scope.Directory);
                if (!await UpdatePreferences.AllowedAsync(request.Manual, ct)) return 0;
                canRestart = false;
                Process? installerProcess;
                try { installerProcess = Process.Start(start); }
                catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223)
                {
                    canRestart = true;
                    throw;
                }
                using var installer = installerProcess;
                if (installer == null) return Report(staged, false, "The installer could not start.");
                installerStarted = true;
                // Cancellation must not release the pinned file or restart into a live installer.
                await WaitForInstallerExitAsync(installer, ct);
                canRestart = true;
                result = new(installer.ExitCode is 0 or 3010 && await UpdateMetadata.VerifyPackageAsync(staged.TargetExecutable, expected, CancellationToken.None),
                    "The installer did not complete. The current installation may need a manual update.");
            }
            if (result.Applied)
            {
                UpdateCoordinator.Complete(staged);
                try { File.Delete(packagePath); } catch { }
            }
            return Report(staged, result.Applied, result.Applied ? "Update installed." : result.Message);
        }
        catch { return request == null ? 1 : Report(request.Staged, false, installerStarted
            ? "The installer result could not be confirmed. Check the installation before trying again."
            : "The update could not be applied. The current version remains available."); }
        finally
        {
            if (request is { Restart: true } && validTarget && canRestart && !ParentAlive(request)
                && !OtherInstances(request.Staged.TargetExecutable) && IsProductExecutable(request.Staged.Product, request.Staged.TargetExecutable))
            {
                try
                {
                    var restart = new ProcessStartInfo(request.Staged.TargetExecutable) { UseShellExecute = false,
                        WorkingDirectory = Directory.Exists(request.WorkingDirectory) ? request.WorkingDirectory : Path.GetDirectoryName(request.Staged.TargetExecutable)! };
                    foreach (string arg in request.Arguments) restart.ArgumentList.Add(arg);
                    restart.ArgumentList.Add(SkipOnceSwitch);
                    Process.Start(restart)?.Dispose();
                }
                catch { }
            }
            updateLock?.Dispose();
        }
    }

    internal static async Task WaitForInstallerExitAsync(Process installer, CancellationToken cancellationToken)
    {
        try { await installer.WaitForExitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            await installer.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static bool ParentAlive(UpdateLaunchRequest request)
    {
        try { using var parent = Process.GetProcessById(request.ParentPid); return !parent.HasExited && parent.StartTime.ToUniversalTime().Ticks == request.ParentStartTicks; }
        catch { return false; }
    }
    private static bool OtherInstances(string executable)
    {
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id == Environment.ProcessId) continue;
                try { if (!process.HasExited && string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase)) return true; }
                catch { }
            }
        }
        return false;
    }

    internal static async Task<UpdateApplyResult> ReplacePortableAsync(string source, string target, UpdatePackage package, CancellationToken ct = default)
    {
        string temporary = target + ".update-" + Guid.NewGuid().ToString("N");
        string backup = target + ".previous-" + Guid.NewGuid().ToString("N");
        bool replaced = false;
        try
        {
            if (HasReparsePoint(source) || HasReparsePoint(target) || !await UpdateMetadata.VerifyPackageAsync(source, package, ct)) return new(false, "The staged update could not be verified.");
            File.Copy(source, temporary, false);
            if (!await UpdateMetadata.VerifyPackageAsync(temporary, package, ct)) return new(false, "The staged update could not be verified.");
            File.Replace(temporary, target, backup); replaced = true;
            if (!await UpdateMetadata.VerifyPackageAsync(target, package, ct))
            {
                File.Replace(backup, target, null); replaced = false;
                return new(false, "Update verification failed. The previous executable was restored.");
            }
            DeleteOlderBackups(target, keep: backup);
            return new(true, "Update installed. A previous executable is available beside it for recovery.");
        }
        catch
        {
            if (replaced && File.Exists(backup)) { try { File.Replace(backup, target, null); } catch { } }
            return new(false, "The update could not replace this file. Check folder permissions and close other instances.");
        }
        finally { try { File.Delete(temporary); } catch { } }
    }

    /// <summary>
    /// Keeps only the newest backup. Each update used to leave another full-size copy of the old
    /// executable beside the new one. Failures are ignored: an old copy may still be running.
    /// </summary>
    internal static void DeleteOlderBackups(string target, string keep)
    {
        try
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(target));
            if (directory == null) return;
            foreach (string old in Directory.EnumerateFiles(directory, Path.GetFileName(target) + ".previous-*"))
            {
                if (string.Equals(Path.GetFullPath(old), Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase)) continue;
                try { if (!HasReparsePoint(old)) File.Delete(old); } catch { }
            }
        }
        catch { }
    }

    private static int Report(StagedUpdate staged, bool applied, string message)
    {
        try
        {
            UpdateCoordinator.WriteAtomic(Path.Combine(UpdateCoordinator.StateDirectory, "result-" + staged.Product + ".json"),
                JsonSerializer.SerializeToUtf8Bytes(new UpdateApplyResult(applied, message), UpdateMetadata.Json));
        }
        catch { }
        return applied ? 0 : 1;
    }

    public static UpdateApplyResult? TakeResult(string product)
    {
        if (product is not ("gui" or "cli")) return null;
        try
        {
            string path = Path.Combine(UpdateCoordinator.StateDirectory, "result-" + product + ".json");
            if (!File.Exists(path) || new FileInfo(path).Length > 8192) return null;
            var result = JsonSerializer.Deserialize<UpdateApplyResult>(File.ReadAllBytes(path), UpdateMetadata.Json);
            File.Delete(path); return result;
        }
        catch { return null; }
    }
}
