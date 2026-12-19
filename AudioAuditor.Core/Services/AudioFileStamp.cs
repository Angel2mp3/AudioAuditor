namespace AudioQualityChecker.Services;

/// <summary>Identifies the source version associated with a file operation.</summary>
public readonly record struct AudioFileStamp(string Path, long Length, DateTime LastWriteUtc)
{
    public static AudioFileStamp? Capture(string path)
    {
        try
        {
            var stat = new FileInfo(path);
            return new(path, stat.Length, stat.LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public bool IsCurrent() => Capture(Path) == this;
}
