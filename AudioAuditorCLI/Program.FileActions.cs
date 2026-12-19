using System.Diagnostics;
using System.Runtime.InteropServices;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    // ═══════════════════════════════════════════
    //  Search-bar file actions: open, reveal, copy path, spectrogram
    // ═══════════════════════════════════════════

    static string CurrentOs() => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

    /// <summary>
    /// The process that opens <paramref name="path"/> in its default app (<c>reveal</c> false) or
    /// shows it in the file manager. Arguments go through ArgumentList, never a shell string.
    /// </summary>
    static ProcessStartInfo FileActionStart(string path, bool reveal, string os)
    {
        ProcessStartInfo start;
        switch (os)
        {
            case "windows":
                // explorer parses /select itself. Windows paths cannot contain a double quote, so
                // quoting it here cannot be broken out of.
                start = reveal ? new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{path}\"" }
                               : new ProcessStartInfo(path) { UseShellExecute = true };
                return start;
            case "macos":
                start = new ProcessStartInfo("open");
                if (reveal) start.ArgumentList.Add("-R");
                start.ArgumentList.Add(path);
                break;
            default:
                // No portable "select this file" on Linux: open the containing folder.
                start = new ProcessStartInfo("xdg-open");
                start.ArgumentList.Add(reveal ? Path.GetDirectoryName(path) ?? path : path);
                break;
        }
        start.UseShellExecute = false;
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        return start;
    }

    /// <summary>Clipboard tools to try in order, outside Windows (which uses the Win32 API instead).</summary>
    static (string File, string[] Args)[] ClipboardCommands(string os) => os == "macos"
        ? new[] { ("pbcopy", Array.Empty<string>()) }
        : new[] { ("wl-copy", Array.Empty<string>()), ("xclip", new[] { "-selection", "clipboard" }), ("xsel", new[] { "-b", "-i" }) };

    /// <summary>The file on disk behind a result row: a CUE track resolves to its album file.</summary>
    static string RowFilePath(AudioFileInfo r) => r.IsCueVirtualTrack ? CueVirtualTracks.AudioPath(r) : r.FilePath;

    /// <summary>Runs one search-bar action and returns the status text to show in the bar.</summary>
    static string RunFileAction(char action, AudioFileInfo row)
    {
        string path = RowFilePath(row);
        if (action == 'c') return CopyToClipboard(path) ? "Copied path: " + path : "No clipboard tool found (install wl-copy, xclip or xsel).";
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "File no longer exists: " + row.FileName;
        try
        {
            switch (action)
            {
                case 'o': StartDetached(FileActionStart(path, reveal: false, CurrentOs())); return "Opened " + Path.GetFileName(path);
                case 'r': StartDetached(FileActionStart(path, reveal: true, CurrentOs())); return "Showing " + Path.GetFileName(path) + " in the file manager";
                case 's':
                    string? image = RenderSpectrogramQuietly(path);
                    if (image == null) return "Could not render a spectrogram for " + Path.GetFileName(path);
                    StartDetached(FileActionStart(image, reveal: false, CurrentOs()));
                    return "Saved spectrogram: " + image;
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return "Could not start the program for this action: " + e.Message;
        }
        return "";
    }

    static void StartDetached(ProcessStartInfo start)
    {
        using var process = Process.Start(start);
        if (process == null || !start.RedirectStandardOutput) return;
        // Drain so a chatty opener (xdg-open) cannot block on a full pipe or write into the search bar.
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
    }

    /// <summary>Renders through the spectrogram command into a fresh folder, with its console output captured.</summary>
    static string? RenderSpectrogramQuietly(string path)
    {
        string folder = Path.Combine(Path.GetTempPath(), "AudioAuditor-spectrograms", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        TextWriter output = Console.Out, errors = Console.Error;
        int exit;
        try
        {
            Console.SetOut(TextWriter.Null);
            Console.SetError(TextWriter.Null);
            exit = RunSpectrogram(new[] { path, "-o", folder });
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(errors);
        }
        return exit == 0 ? Directory.EnumerateFiles(folder, "*.png", SearchOption.AllDirectories).FirstOrDefault() : null;
    }

    static bool CopyToClipboard(string text)
    {
        if (OperatingSystem.IsWindows()) return WindowsClipboard.SetText(text);
        foreach (var (file, args) in ClipboardCommands(CurrentOs()))
        {
            try
            {
                var start = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (string arg in args) start.ArgumentList.Add(arg);
                using var process = Process.Start(start);
                if (process == null) continue;
                process.StandardInput.Write(text);
                process.StandardInput.Close();
                _ = process.StandardOutput.ReadToEndAsync();
                _ = process.StandardError.ReadToEndAsync();
                // wl-copy and xclip stay alive to serve the selection, so only a quick failure counts.
                if (!process.WaitForExit(500) || process.ExitCode == 0) return true;
            }
            catch (System.ComponentModel.Win32Exception) { }
        }
        return false;
    }

    /// <summary>
    /// CF_UNICODETEXT through user32. clip.exe reads the console code page, which mangles the
    /// non-ASCII characters common in music file names.
    /// </summary>
    static class WindowsClipboard
    {
        const uint CfUnicodeText = 13, GmemMoveable = 0x0002;

        [DllImport("user32.dll", SetLastError = true)] static extern bool OpenClipboard(IntPtr owner);
        [DllImport("user32.dll", SetLastError = true)] static extern bool CloseClipboard();
        [DllImport("user32.dll", SetLastError = true)] static extern bool EmptyClipboard();
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetClipboardData(uint format, IntPtr memory);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalLock(IntPtr memory);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GlobalUnlock(IntPtr memory);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalFree(IntPtr memory);

        public static bool SetText(string text)
        {
            // Another program can hold the clipboard for a moment; retry briefly rather than fail.
            bool opened = false;
            for (int attempt = 0; attempt < 10 && !(opened = OpenClipboard(IntPtr.Zero)); attempt++) Thread.Sleep(20);
            if (!opened) return false;
            try
            {
                if (!EmptyClipboard()) return false;
                int bytes = (text.Length + 1) * 2;
                IntPtr memory = GlobalAlloc(GmemMoveable, (UIntPtr)bytes);
                if (memory == IntPtr.Zero) return false;
                IntPtr target = GlobalLock(memory);
                if (target == IntPtr.Zero) { GlobalFree(memory); return false; }
                try
                {
                    Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
                    Marshal.WriteInt16(target, text.Length * 2, 0);
                }
                finally { GlobalUnlock(memory); }
                // On success the clipboard owns the memory; on failure it is still ours to free.
                if (SetClipboardData(CfUnicodeText, memory) != IntPtr.Zero) return true;
                GlobalFree(memory);
                return false;
            }
            finally { CloseClipboard(); }
        }
    }
}
