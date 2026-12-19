using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

/// <summary>One snapshot in the saved report library, shared by the Windows and cross-platform builds.</summary>
public sealed record SavedReportEntry(string Path, string Label, DateTime SavedUtc, long Bytes)
{
    public override string ToString() => $"{SavedUtc.ToLocalTime():g} — {Label} ({Bytes / 1048576.0:N1} MB)";
}

/// <summary>
/// Up to 20 JSON snapshots of imported reports in the app data folder, so a report stays
/// reopenable after the original file moves. Both GUI builds read and write the same folder.
/// </summary>
public sealed class SavedReportLibrary(string? directory = null)
{
    private readonly string root = Path.GetFullPath(directory ?? AppPaths.AppDataPath("saved-reports"));
    public IReadOnlyList<SavedReportEntry> List()
    {
        if (!Directory.Exists(root)) return Array.Empty<SavedReportEntry>();
        return Directory.EnumerateFiles(root, "snapshot-*.json").Select(p => new FileInfo(p))
            .Where(f => f.LinkTarget == null && (f.Attributes & FileAttributes.ReparsePoint) == 0)
            .OrderByDescending(f => f.LastWriteTimeUtc).Take(20)
            .Select(f => new SavedReportEntry(f.FullName, f.Name.Split("--", 2).Last().Replace(".json", ""), f.LastWriteTimeUtc, f.Length)).ToArray();
    }

    public string Save(IEnumerable<AudioFileInfo> rows, string label, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string json = ReportSnapshotStore.Serialize(rows);
        if (Encoding.UTF8.GetByteCount(json) > ReportSnapshotStore.MaxBytes) throw new InvalidDataException("This report exceeds the snapshot size limit.");
        Directory.CreateDirectory(root);
        string name = new(label.Take(60).Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or ' ' ? c : '_').ToArray());
        string target = Path.Combine(root, $"snapshot-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}--{name}.json");
        string temporary = target + ".tmp";
        try
        {
            File.WriteAllText(temporary, json, new UTF8Encoding(false));
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target);
            foreach (var old in Directory.EnumerateFiles(root, "snapshot-*.json").Select(p => new FileInfo(p))
                .Where(f => f.LinkTarget == null).OrderByDescending(f => f.LastWriteTimeUtc).Skip(20))
                try { old.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return target;
    }

    public bool Owns(string path) => Path.GetDirectoryName(Path.GetFullPath(path)) == root
        && Path.GetFileName(path).StartsWith("snapshot-", StringComparison.Ordinal);

    public void Delete(SavedReportEntry report)
    {
        string path = Path.GetFullPath(report.Path);
        if (Path.GetDirectoryName(path) != root || !Path.GetFileName(path).StartsWith("snapshot-", StringComparison.Ordinal))
            throw new IOException("The report is outside the saved report library.");
        File.Delete(path);
    }
}
