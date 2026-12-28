namespace AudioQualityChecker.Services;

/// <summary>One snapshot per preview or preflight. Discard before executing a later operation.</summary>
public sealed class CueReferenceIndex
{
    internal static readonly StringComparer Comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly Dictionary<string, List<CueSheetParser.Inspection>> _folders = new(Comparer);

    public IEnumerable<(string Path, CueSheet? Sheet)> References(string audioPath)
    {
        if (string.IsNullOrWhiteSpace(audioPath) || Path.GetExtension(audioPath).Equals(".cue", StringComparison.OrdinalIgnoreCase))
            yield break;
        string full;
        try { full = Path.GetFullPath(audioPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { yield break; }

        for (var folder = Path.GetDirectoryName(full); folder != null; folder = Path.GetDirectoryName(folder))
        {
            if (!_folders.TryGetValue(folder, out var entries))
            {
                _folders[folder] = entries = [];
                try
                {
                    foreach (var path in Directory.EnumerateFiles(folder, "*.cue", new EnumerationOptions
                        { MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = 0, IgnoreInaccessible = false }))
                        entries.Add(CueSheetParser.Inspect(path));
                }
                catch (DirectoryNotFoundException) { }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    entries.Add(new(folder, null, [], true));
                }
            }
            foreach (var item in entries)
                if (item.Unreadable || item.Candidates.Contains(full))
                    yield return (item.Path, item.Sheet);
        }
    }

    public string? Find(string audioPath) => References(audioPath).FirstOrDefault().Path;
}
