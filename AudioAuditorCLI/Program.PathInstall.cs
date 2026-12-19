using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace AudioQualityChecker.CLI
{
    partial class Program
    {
        // ═══════════════════════════════════════════
        //  path add | remove | status
        // ═══════════════════════════════════════════

        // Shared with the setup program, which records its own PATH entry as AddedPath.
        const string CliOwnerKey = @"Software\AngelSoftware\AudioAuditorCLI";
        const string PortablePathValue = "PortablePath";

        static string CommandFileName => OperatingSystem.IsWindows() ? "audioauditor.exe" : "audioauditor";

        static string PortableCommandDirectory => OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioAuditor", "bin")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");

        static string NormalizePathEntry(string entry) =>
            Path.TrimEndingDirectorySeparator(Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"')));

        /// <summary>Whether a PATH value already lists <paramref name="directory"/>, compared as the installer does.</summary>
        static bool PathContains(string pathValue, string directory) =>
            pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Any(entry => string.Equals(NormalizePathEntry(entry), NormalizePathEntry(directory), PathComparison));

        static string PathWithEntry(string pathValue, string directory) =>
            PathContains(pathValue, directory) ? pathValue
                : pathValue.Length == 0 ? directory
                : pathValue.TrimEnd(Path.PathSeparator) + Path.PathSeparator + directory;

        static string PathWithoutEntry(string pathValue, string directory) =>
            string.Join(Path.PathSeparator, pathValue.Split(Path.PathSeparator)
                .Where(entry => entry.Length > 0 && !string.Equals(NormalizePathEntry(entry), NormalizePathEntry(directory), PathComparison)));

        static int RunPathCommand(string[] args)
        {
            string action = args.Length > 0 ? args[0].ToLowerInvariant() : "status";
            try
            {
                return action switch
                {
                    "add" or "install" => PathAdd(),
                    "remove" or "uninstall" => PathRemove(),
                    "status" => PathStatus(),
                    _ => PathUsage()
                };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return Error(error.Message);
            }
        }

        static int PathUsage()
        {
            Console.WriteLine(@"
USAGE: audioauditor path add | remove | status

  add      Copy this program to a per-user folder as 'audioauditor' and put that folder on PATH,
           so new PowerShell, Command Prompt and terminal windows can run it. No administrator
           rights are needed. The installer does this already for installed copies.
  remove   Undo 'path add': remove the copy and its PATH entry.
  status   Show which copy the 'audioauditor' command runs.");
            return 0;
        }

        /// <summary>The installer's PATH directory, if the installed CLI is present.</summary>
        static string? InstalledCommandDirectory()
        {
            if (!OperatingSystem.IsWindows()) return null;
            foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
            {
                using var key = hive.OpenSubKey(CliOwnerKey);
                if (key?.GetValue("AddedPath") is string dir && File.Exists(Path.Combine(dir, CommandFileName))) return dir;
            }
            return null;
        }

        [UnsupportedOSPlatform("windows")]
        static void SetPortableExecutableMode(string path) =>
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        static int PathAdd()
        {
            string? source = Environment.ProcessPath;
            if (source == null || !File.Exists(source)) return Error("The location of this program could not be determined.");
            // A development build runs from its DLLs beside the exe, so copying the exe alone would
            // not work. Released single-file builds carry everything inside the one file.
            if (File.Exists(Path.Combine(Path.GetDirectoryName(source)!, "AudioAuditor.Core.dll")))
                return Error("path add needs a released single-file build. Download AudioAuditorCLI from the releases page and run it from there.");
            if (InstalledCommandDirectory() is { } installed)
            {
                Console.WriteLine($"  The installed AudioAuditor CLI is already the audioauditor command ({installed}).");
                Console.WriteLine("  Uninstall it first if you want to use this portable copy instead.");
                return 0;
            }

            string directory = PortableCommandDirectory;
            string target = Path.Combine(directory, CommandFileName);
            Directory.CreateDirectory(directory);
            if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), PathComparison))
                WriteCliArtifact(target, new[] { source }, temporary =>
                {
                    File.Copy(source, temporary);
                    if (!OperatingSystem.IsWindows()) SetPortableExecutableMode(temporary);
                }, System.Threading.CancellationToken.None);
            else if (!OperatingSystem.IsWindows())
                SetPortableExecutableMode(target);
            if (!OperatingSystem.IsWindows())
            {
                Console.WriteLine($"  Copied to {target}.");
                if (PathContains(Environment.GetEnvironmentVariable("PATH") ?? "", directory))
                    Console.WriteLine("  That folder is already on your PATH. Run: audioauditor --version");
                else
                {
                    Console.WriteLine("  That folder is not on your PATH yet. Add this line to ~/.profile (or your shell's");
                    Console.WriteLine("  startup file), then open a new terminal:");
                    Console.WriteLine("    export PATH=\"$HOME/.local/bin:$PATH\"");
                }
                Console.WriteLine("  Tab completion for bash or zsh: audioauditor completion --help");
                return 0;
            }
            bool added = AddToUserPath(directory);
            Console.WriteLine($"  Copied to {target}.");
            Console.WriteLine(added ? "  Added that folder to your PATH." : "  That folder was already on your PATH.");
            Console.WriteLine("  Open a new PowerShell or Command Prompt window and run: audioauditor --version");
            Console.WriteLine("  This copy updates itself like the portable download. Undo with: audioauditor path remove");
            Console.WriteLine("  Tab completion in PowerShell: audioauditor completion --help");
            return 0;
        }

        static int PathRemove()
        {
            string directory = PortableCommandDirectory;
            string target = Path.Combine(directory, CommandFileName);
            if (OperatingSystem.IsWindows())
            {
                string? recorded = RemoveFromUserPath();
                if (recorded == null && !File.Exists(target))
                {
                    Console.WriteLine("  Nothing to remove: path add has not been used for this account.");
                    return 0;
                }
                if (recorded != null) Console.WriteLine($"  Removed {recorded} from your PATH.");
            }
            if (File.Exists(target))
            {
                if (string.Equals(Environment.ProcessPath, target, PathComparison))
                {
                    Console.WriteLine($"  {target} is the copy running now; delete it after this window closes.");
                    return 0;
                }
                File.Delete(target);
                Console.WriteLine($"  Deleted {target}.");
                if (OperatingSystem.IsWindows() && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            }
            else if (!OperatingSystem.IsWindows()) Console.WriteLine("  Nothing to remove.");
            return 0;
        }

        static int PathStatus()
        {
            Console.WriteLine($"  This program:  {Environment.ProcessPath}");
            var resolved = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(dir => { try { return Path.Combine(NormalizePathEntry(dir), CommandFileName); } catch (ArgumentException) { return ""; } })
                .FirstOrDefault(File.Exists);
            Console.WriteLine($"  audioauditor:  {resolved ?? "not on PATH in this window"}");
            if (InstalledCommandDirectory() is { } installed) Console.WriteLine($"  Installed copy: {installed}");
            string portable = Path.Combine(PortableCommandDirectory, CommandFileName);
            bool hasCopy = File.Exists(portable);
            if (hasCopy) Console.WriteLine($"  path add copy:  {portable}");
            if (resolved == null)
                Console.WriteLine(hasCopy || InstalledCommandDirectory() != null
                    ? "  This window started before the PATH change. Open a new terminal to use audioauditor."
                    : "  Run 'path add' from a downloaded copy, or use the installer.");
            return 0;
        }

        [SupportedOSPlatform("windows")]
        static bool AddToUserPath(string directory)
        {
            using var environment = Microsoft.Win32.Registry.CurrentUser.CreateSubKey("Environment", writable: true);
            string current = environment.GetValue("Path", "", Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
            using (var owner = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(CliOwnerKey, writable: true))
                owner.SetValue(PortablePathValue, directory);
            if (PathContains(current, directory)) return false;
            environment.SetValue("Path", PathWithEntry(current, directory), Microsoft.Win32.RegistryValueKind.ExpandString);
            BroadcastEnvironmentChange();
            return true;
        }

        /// <summary>Removes only the PATH entry that path add recorded. Returns it, or null when none was recorded.</summary>
        [SupportedOSPlatform("windows")]
        static string? RemoveFromUserPath()
        {
            using var owner = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(CliOwnerKey, writable: true);
            if (owner?.GetValue(PortablePathValue) is not string directory) return null;
            using (var environment = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Environment", writable: true))
            {
                if (environment?.GetValue("Path", "", Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) is string current
                    && PathContains(current, directory))
                    environment.SetValue("Path", PathWithoutEntry(current, directory), Microsoft.Win32.RegistryValueKind.ExpandString);
            }
            owner.DeleteValue(PortablePathValue, throwOnMissingValue: false);
            bool empty = owner.ValueCount == 0 && owner.SubKeyCount == 0;
            owner.Dispose();
            // The installer shares this key; delete it only when nothing else is recorded there.
            if (empty) Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(CliOwnerKey, throwOnMissingSubKey: false);
            using (var parent = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\AngelSoftware"))
                if (parent is { ValueCount: 0, SubKeyCount: 0 })
                {
                    parent.Dispose();
                    Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(@"Software\AngelSoftware", throwOnMissingSubKey: false);
                }
            BroadcastEnvironmentChange();
            return directory;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam,
            uint flags, uint timeout, out UIntPtr result);

        /// <summary>Tells Explorer and new terminals that PATH changed, so a sign-out isn't needed.</summary>
        static void BroadcastEnvironmentChange()
        {
            try { SendMessageTimeout((IntPtr)0xffff, 0x001A, UIntPtr.Zero, "Environment", 0x0002, 5000, out _); }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        }
    }
}
