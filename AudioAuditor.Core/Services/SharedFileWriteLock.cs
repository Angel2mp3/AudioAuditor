using System.Diagnostics;

namespace AudioQualityChecker.Services;

/// <summary>Serializes a shared file's complete read/merge/replace transaction across processes.</summary>
internal static class SharedFileWriteLock
{
    internal static FileStream Acquire(string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                // Keep the sidecar: deleting it lets another writer lock a different file handle.
                return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (elapsed.Elapsed < TimeSpan.FromSeconds(2))
            {
                Thread.Sleep(25);
            }
        }
    }
}
