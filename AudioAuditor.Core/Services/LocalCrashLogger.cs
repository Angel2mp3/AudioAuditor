using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Writes unhandled exception details to local text files.
    /// Only active when the user explicitly opts in via Settings.
    /// All data stays on the user's PC — nothing is transmitted.
    /// </summary>
    public static partial class LocalCrashLogger
    {
        private static readonly string CrashLogDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AudioAuditor", "crash-logs");

        private const int MaxLogFiles = 20;
        private static readonly RecoverableLogWriter RecoverableLogs = new(CrashLogDir);

        /// <summary>
        /// Optional hook a UI component can set to contribute live, non-private app state
        /// to crash logs (e.g. "Analyzing=true; Files=128"). Kept as a delegate so this
        /// logger has no dependency on the WPF window and stays safe to call from anywhere.
        /// Must never throw and must never return file paths or audio metadata.
        /// </summary>
        public static Func<string?>? AppStateProvider;

        public static void EnsureDirectory()
        {
            if (!Directory.Exists(CrashLogDir))
                Directory.CreateDirectory(CrashLogDir);
        }

        public static void Write(Exception ex) => Write(ex, null);

        /// <param name="channel">
        /// Which crash channel caught this — e.g. "UI thread (Dispatcher)", "Background task",
        /// or "AppDomain". Helps tell a recoverable UI-thread fault from a fatal one.
        /// </param>
        public static void Write(Exception ex, string? channel)
        {
            if (ex == null) return;
            try
            {
                if (!ShouldWrite(LastWritten, ex, channel, Environment.TickCount64)) return;
                EnsureDirectory();

                // Milliseconds + a random suffix: two channels can report within the same second,
                // and a seconds-only name made the second report overwrite the first.
                string timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff");
                string fileName = $"crash-{timestamp}-{Guid.NewGuid().ToString("N")[..8]}.txt";
                string filePath = Path.Combine(CrashLogDir, fileName);

                var sb = new StringBuilder();
                sb.AppendLine("══════════════════════════════════════════");
                sb.AppendLine("  AudioAuditor Local Crash Log");
                sb.AppendLine("══════════════════════════════════════════");
                sb.AppendLine("// No file paths, user data, or audio metadata are collected.");
                sb.AppendLine($"Timestamp:   {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                sb.AppendLine($"Version:     {Assembly.GetExecutingAssembly().GetName().Version}");
                sb.AppendLine($"OS:          {Environment.OSVersion}");
                sb.AppendLine($"64-bit OS:   {Environment.Is64BitOperatingSystem}");
                sb.AppendLine($"64-bit Proc: {Environment.Is64BitProcess}");
                sb.AppendLine($"CLR:         {Environment.Version}");
                sb.AppendLine("──────────────────────────────────────────");
                sb.AppendLine($"Channel:     {channel ?? "(unspecified)"}");
                sb.AppendLine($"Uptime:      {DescribeUptime()}");
                sb.AppendLine($"Theme:       {SafeTheme()}");
                sb.AppendLine($"Memory:      {DescribeMemory()}");
                sb.AppendLine($"Thread:      {DescribeThread()}");
                string? appState = SafeAppState();
                if (!string.IsNullOrWhiteSpace(appState))
                    sb.AppendLine($"App state:   {Sanitize(appState)}");
                sb.AppendLine("──────────────────────────────────────────");
                sb.AppendLine($"Exception:   {ex.GetType().FullName}");
                sb.AppendLine($"Message:     {Sanitize(ex.Message)}");
                sb.AppendLine("──────────────────────────────────────────");
                sb.AppendLine("Stack Trace:");
                sb.AppendLine(Sanitize(ex.StackTrace) ?? "(none)");

                if (ex.InnerException != null)
                {
                    sb.AppendLine("──────────────────────────────────────────");
                    sb.AppendLine("Inner Exception:");
                    sb.AppendLine($"  Type:    {ex.InnerException.GetType().FullName}");
                    sb.AppendLine($"  Message: {Sanitize(ex.InnerException.Message)}");
                    sb.AppendLine($"  Stack:   {Sanitize(ex.InnerException.StackTrace) ?? "(none)"}");
                }

                sb.AppendLine("══════════════════════════════════════════");

                File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
                PurgeOldLogs();
            }
            catch
            {
                // If crash logging itself fails, silently fail — don't crash the crash handler
            }
        }

        private static readonly Dictionary<string, long> LastWritten = new();

        /// <summary>
        /// False when the same failure was already logged in the last minute. Something that fails on
        /// every frame or every file would otherwise write reports nonstop, only for
        /// <see cref="PurgeOldLogs()"/> to delete them again.
        /// </summary>
        internal static bool ShouldWrite(Dictionary<string, long> lastWritten, Exception ex, string? channel, long nowMs)
        {
            // The message can name a different file each time, so it only counts when there is no stack.
            string key = channel + "|" + ex.GetType().FullName + "|" + (ex.StackTrace ?? ex.Message);
            lock (lastWritten)
            {
                if (lastWritten.TryGetValue(key, out long previous) && nowMs - previous < 60_000) return false;
                if (lastWritten.Count >= 256) lastWritten.Clear();
                lastWritten[key] = nowMs;
                return true;
            }
        }

        // ── Non-private diagnostic context helpers ───────────────────────
        // Each is wrapped so a failure here can never break crash logging.

        private static string DescribeUptime()
        {
            try
            {
                var span = DateTime.Now - Process.GetCurrentProcess().StartTime;
                if (span.TotalSeconds < 0) span = TimeSpan.Zero;
                return span.TotalHours >= 1
                    ? $"{(int)span.TotalHours}h {span.Minutes}m {span.Seconds}s"
                    : span.TotalMinutes >= 1
                        ? $"{span.Minutes}m {span.Seconds}s"
                        : $"{span.Seconds}s";
            }
            catch { return "(unknown)"; }
        }

        private static string SafeTheme()
        {
            try { return AudioAuditorSettings.CurrentThemeName ?? "(unknown)"; }
            catch { return "(unknown)"; }
        }

        private static string DescribeMemory()
        {
            try
            {
                long managed = GC.GetTotalMemory(forceFullCollection: false);
                long working = Process.GetCurrentProcess().WorkingSet64;
                return $"managed {managed / (1024 * 1024)} MB, working set {working / (1024 * 1024)} MB";
            }
            catch { return "(unknown)"; }
        }

        private static string DescribeThread()
        {
            try
            {
                var t = Thread.CurrentThread;
                string name = string.IsNullOrEmpty(t.Name) ? "(unnamed)" : t.Name!;
                return $"#{Environment.CurrentManagedThreadId} {name}{(t.IsThreadPoolThread ? " [pool]" : "")}";
            }
            catch { return "(unknown)"; }
        }

        private static string? SafeAppState()
        {
            try { return AppStateProvider?.Invoke(); }
            catch { return null; }
        }

        /// <summary>
        /// Strips potential PII from exception strings: local file paths,
        /// user profile paths, and UNC paths are replaced with [REDACTED].
        /// </summary>
        private static string Sanitize(string? input)
        {
            if (string.IsNullOrEmpty(input)) return input ?? "";

            // Redact through the end of the line. Stopping at whitespace leaves the rest of a
            // person's folder name visible, and guessing where an unquoted path ends is unsafe.
            // The drive letter must not follow another letter, or "https://" would match at
            // "s:/" and every URL in a report would be wiped.
            return Regex.Replace(input,
                @"(?m)(?:(?<![A-Za-z])[A-Za-z]:[\\/]|\\\\|/(?:Users|home|tmp|var|opt|mnt|media)/|~/|%[A-Za-z_]+%[\\/])[^\n\r]*",
                "[REDACTED]");
        }

        public static void PurgeOldLogs() => PurgeOldLogs(CrashLogDir);

        private const string RecoverablePrefix = "crash-recoverable-";

        /// <summary>
        /// Keeps the newest <see cref="MaxLogFiles"/> crash reports and, separately, the newest
        /// <see cref="MaxLogFiles"/> recoverable-failure records. One shared pool let a run of
        /// recoverable records push out the crash report that explains a real failure.
        /// </summary>
        internal static void PurgeOldLogs(string directory)
        {
            try
            {
                if (!Directory.Exists(directory)) return;
                var files = Directory.GetFiles(directory, "crash-*.txt").Select(f => new FileInfo(f)).ToList();
                foreach (var pool in files.GroupBy(f => f.Name.StartsWith(RecoverablePrefix, StringComparison.OrdinalIgnoreCase)))
                    foreach (var f in pool.OrderByDescending(f => f.LastWriteTimeUtc).Skip(MaxLogFiles))
                    {
                        try { f.Delete(); } catch { }
                    }
            }
            catch { }
        }

        public static string GetLogDirectory() => CrashLogDir;

        public static void ClearAllLogs()
        {
            try
            {
                if (!Directory.Exists(CrashLogDir)) return;
                foreach (var f in Directory.GetFiles(CrashLogDir, "crash-*.txt"))
                    try { File.Delete(f); } catch { }
            }
            catch { }
        }

        public static (int count, long totalBytes) GetLogStats()
        {
            try
            {
                if (!Directory.Exists(CrashLogDir)) return (0, 0);
                var files = Directory.GetFiles(CrashLogDir, "crash-*.txt");
                long total = files.Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
                return (files.Length, total);
            }
            catch { return (0, 0); }
        }
    }
}
