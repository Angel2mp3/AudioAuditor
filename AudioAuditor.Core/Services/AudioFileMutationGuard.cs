namespace AudioQualityChecker.Services;

/// <summary>Coordinates queued local analysis with writes made by this process.</summary>
public static class AudioFileMutationGuard
{
    private static readonly object Gate = new();
    private static readonly StringComparer Comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly Dictionary<string, int> Readers = new(Comparer);
    private static readonly Dictionary<string, int> Writers = new(Comparer);
    public const string PendingMessage = "Local AI analysis is pending. Wait for it to finish before changing this file.";
    private const string WriteInProgressMessage = "This file is being changed. Wait for the operation to finish.";

    public static bool IsProtected(string path)
    {
        lock (Gate)
        {
            if (Readers.Count == 0) return false;
            try { return Readers.ContainsKey(Path.GetFullPath(path)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        }
    }

    public static IDisposable ProtectForLocalAi(string path) => Acquire(new[] { path }, protecting: true);
    public static IDisposable AcquireWrite(params string[] paths) => Acquire(paths, protecting: false);

    private static IDisposable Acquire(string[] paths, bool protecting)
    {
        var keys = paths.Select(Path.GetFullPath).Distinct(Comparer).ToArray();
        lock (Gate)
        {
            if (keys.Any(Writers.ContainsKey))
                throw new IOException(protecting
                    ? "This file is being changed. Refresh it after the operation finishes."
                    : WriteInProgressMessage);
            if (!protecting && keys.Any(Readers.ContainsKey))
                throw new IOException(PendingMessage);
            var counts = protecting ? Readers : Writers;
            foreach (string key in keys) counts[key] = counts.GetValueOrDefault(key) + 1;
            return new Lease(keys, counts);
        }
    }

    private sealed class Lease(string[] keys, Dictionary<string, int> counts) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (Gate)
                foreach (string key in keys)
                    if (counts[key] == 1) counts.Remove(key);
                    else counts[key]--;
        }
    }
}
