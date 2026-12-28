using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace AudioQualityChecker.Services;

/// <summary>What happened to a rename request.</summary>
public enum RenameOutcome
{
    /// <summary>The file was moved to the requested path.</summary>
    Renamed,

    /// <summary>Source and target are the same path, or the source is missing — nothing to do.</summary>
    Unchanged,

    /// <summary>A different file already owns the target name; nothing was overwritten.</summary>
    TargetExists
}

/// <summary>What happened to a restore-from-backup request.</summary>
public enum RestoreOutcome
{
    /// <summary>The backup was written back over the original path. The backup is still on disk.</summary>
    Restored,

    /// <summary>The named backup does not exist.</summary>
    BackupMissing,

    /// <summary>The backup is zero bytes — a partial copy from a failed backup, not a usable original.</summary>
    BackupEmpty
}

/// <summary>
/// Shared on-disk file operations for audio files: renaming, pre-write backups, and restoring
/// from them. Every rename path in the app (Batch Editor, the two MainWindow rename tools, and the
/// CLI) goes through here so they share the same collision rules — and so that a change that only
/// alters letter case actually happens. The backup helper lives here for the same reason: it was
/// previously copied into five separate services, one of which had drifted and would throw on a
/// repeat backup.
/// </summary>
public static class FileRenamer
{
    /// <summary>
    /// Marks a sibling file as a pre-write backup. The timestamp that follows is
    /// <c>yyyyMMddHHmmss</c> UTC, which sorts chronologically under an ordinal string compare —
    /// that is what lets <see cref="FindBackups"/> order them without parsing.
    /// </summary>
    public const string BackupSuffix = ".audioauditor-backup-";

    /// <summary>
    /// Copies <paramref name="filePath"/> to a timestamped <c>.audioauditor-backup-*</c> sibling
    /// before a destructive tag write. Backing the same file up twice within one second is a no-op
    /// rather than an error, so callers can invoke this freely per file — the copy already on disk
    /// is the older, and therefore more original, state.
    /// </summary>
    public static void CreateBackup(string filePath) => CreateBackup(filePath, copy: null);

    /// <summary>
    /// A writer changing the file mid-copy would leave a backup mixing two versions, which a later
    /// restore would then write back as "the original". The copy is checked against the file's
    /// stamp before it is published and discarded (with an <see cref="IOException"/>) if it moved.
    /// </summary>
    internal static void CreateBackup(string filePath, Action<string, string>? copy)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        string backup = filePath + BackupSuffix + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        if (File.Exists(backup)) return;
        var stamp = AudioFileStamp.Capture(filePath)
            ?? throw new IOException("The file could not be identified before the backup.");
        CopyAtomic(filePath, backup, copy: copy, validateBeforePublish: stamp.IsCurrent);
    }

    /// <summary>
    /// The backups that exist for <paramref name="filePath"/>, oldest first — so the first entry is
    /// the closest thing to the untouched original. Returns empty when the folder is unreadable.
    /// </summary>
    public static IReadOnlyList<string> FindBackups(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return Array.Empty<string>();

        string? dir = Path.GetDirectoryName(filePath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return Array.Empty<string>();

        try
        {
            // Match on the full name so "song.flac" never picks up "song.flac.mp3"'s backups.
            string prefix = Path.GetFileName(filePath) + BackupSuffix;
            var found = Directory.EnumerateFiles(dir, prefix + "*")
                .Where(p => Path.GetFileName(p).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            found.Sort(StringComparer.OrdinalIgnoreCase);
            return found;
        }
        catch (IOException) { return Array.Empty<string>(); }
        catch (UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    /// <summary>
    /// Writes <paramref name="backupPath"/> back over <paramref name="targetPath"/>, replacing
    /// whatever is there. The backup is a whole-file copy, so this recovers the audio, every tag,
    /// and the embedded art in one step.
    ///
    /// The backup is deliberately left on disk: restoring the wrong one is a mistake the user must
    /// be able to walk back. Throws on I/O errors so callers can count them.
    /// </summary>
    public static RestoreOutcome Restore(string backupPath, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(backupPath) || !File.Exists(backupPath)) return RestoreOutcome.BackupMissing;
        if (string.IsNullOrWhiteSpace(targetPath)) return RestoreOutcome.BackupMissing;
        using var mutation = AudioFileMutationGuard.AcquireWrite(targetPath);

        // A zero-byte backup is what a disk-full CreateBackup used to leave behind. Restoring it
        // would destroy the file it was supposed to protect.
        if (new FileInfo(backupPath).Length == 0) return RestoreOutcome.BackupEmpty;

        // The original may have been renamed or moved away since the backup was taken, in which case
        // its folder can be gone too.
        string? targetDir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);

        CopyAtomic(backupPath, targetPath, overwrite: true);
        return RestoreOutcome.Restored;
    }

    /// <summary>Copies a complete file into place, returning false when the destination exists.</summary>
    public static bool TryCopyWithoutOverwrite(string source, string destination)
        => TryCopyWithoutOverwrite(source, destination, copy: null);

    internal static bool TryCopyWithoutOverwrite(string source, string destination, Action<string, string>? copy,
        Func<bool>? validateBeforePublish = null)
    {
        if (File.Exists(destination)) return false;
        // A writer that already holds the source open can change it mid-copy. Without this the
        // destination could contain a mix of two versions while being reported as a good copy.
        if (validateBeforePublish == null)
        {
            var stamp = AudioFileStamp.Capture(source)
                ?? throw new IOException("The source file could not be identified before the copy.");
            validateBeforePublish = stamp.IsCurrent;
        }
        return CopyAtomic(source, destination, skipExisting: true, copy: copy, validateBeforePublish: validateBeforePublish);
    }

    /// <summary>
    /// Copy that never leaves a half-written file at <paramref name="destination"/>.
    ///
    /// A plain <see cref="File.Copy(string, string, bool)"/> that runs out of disk throws partway
    /// and leaves the truncated remains behind — which then looks like a valid backup to
    /// <see cref="CreateBackup"/>'s existence check, and like a valid original to a restore.
    /// Building the copy under a temp name and moving it into place makes the destination appear
    /// only once it is complete. Same shape as <c>CredentialStore</c>'s write.
    /// </summary>
    private static bool CopyAtomic(string source, string destination, bool overwrite = false,
        bool skipExisting = false, Action<string, string>? copy = null, Func<bool>? validateBeforePublish = null)
    {
        string? temp = Path.Combine(Path.GetDirectoryName(destination) ?? "", ".aa-tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (copy == null) File.Copy(source, temp);
            else copy(source, temp);
            if (validateBeforePublish?.Invoke() == false)
                throw new IOException("The source changed during the copy. The original file was preserved.");
            try { File.Move(temp, destination, overwrite); }
            catch (IOException) when (skipExisting && File.Exists(destination)) { return false; }
            temp = null;
            return true;
        }
        finally
        {
            if (temp != null)
                try { File.Delete(temp); } catch { /* preserve the copy or publication error */ }
        }
    }

    /// <summary>
    /// Refuses to separate a recording from a sheet in its folder or an ancestor. The
    /// sheet's FILE line, its virtual tracks and their favorites would all point at a missing file.
    /// <paramref name="action"/> completes the message, e.g. "renamed" or "moved".
    /// </summary>
    public static void ThrowIfCueSheetSource(string audioPath, string action)
    {
        if (CueSheetParser.FindReferencingSheet(audioPath) is { } sheet)
            throw new IOException($"The cue sheet \"{Path.GetFileName(sheet)}\" may use this file, so it was not {action}.");
    }

    /// <summary>Moves a file without leaving a partial destination after a failed cross-volume copy.</summary>
    public static RenameOutcome MoveToFolder(string source, string target) => MoveToFolder(source, target, null, false);

    internal static RenameOutcome MoveToFolder(string source, string target, Action<string, string>? copy, bool forceCopy)
    {
        ThrowIfCueSheetSource(source, "moved");
        using var mutation = AudioFileMutationGuard.AcquireWrite(source, target);
        if (File.Exists(target)) return RenameOutcome.TargetExists;
        string sourceRoot = Path.GetPathRoot(Path.GetFullPath(source)) ?? "";
        string targetRoot = Path.GetPathRoot(Path.GetFullPath(target)) ?? "";
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (forceCopy || !string.Equals(sourceRoot, targetRoot, comparison))
        {
            return CopyThenDelete(source, target, copy);
        }

        try { File.Move(source, target, overwrite: false); }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 80 or 183 && File.Exists(target))
        {
            return RenameOutcome.TargetExists;
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 17 or 18)
        {
            // Unix mount points share the "/" path root, so a cross-device rename arrives here as EXDEV.
            return CopyThenDelete(source, target, copy);
        }
        return RenameOutcome.Renamed;
    }

    private static RenameOutcome CopyThenDelete(string source, string target, Action<string, string>? copy)
    {
        var stamp = AudioFileStamp.Capture(source)
            ?? throw new IOException("The source file could not be identified before the move.");
        if (!TryCopyWithoutOverwrite(source, target, copy, stamp.IsCurrent)) return RenameOutcome.TargetExists;
        if (!stamp.IsCurrent())
            throw new IOException("The source changed during the move. Both files were preserved; verify the destination before deleting either file.");
        File.Delete(source);
        return RenameOutcome.Renamed;
    }

    /// <summary>
    /// Moves <paramref name="from"/> to <paramref name="to"/>, creating the target directory when
    /// needed. Never overwrites an unrelated file. Throws on I/O errors so callers can count them.
    /// </summary>
    public static RenameOutcome Rename(string from, string to)
    {
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)) return RenameOutcome.Unchanged;
        if (!File.Exists(from)) return RenameOutcome.Unchanged;
        // Preview resolves the target to an absolute path. Use the same separators and
        // base directory before distinguishing spelling changes from collisions.
        from = Path.GetFullPath(from);
        to = Path.GetFullPath(to);
        if (string.Equals(from, to, StringComparison.Ordinal)) return RenameOutcome.Unchanged;
        ThrowIfCueSheetSource(from, "renamed");
        using var mutation = AudioFileMutationGuard.AcquireWrite(from, to);

        // Case-sensitive volumes can hold both spellings. Use the ordinary no-overwrite
        // move (including backup rollback) unless the target resolves to the source.
        bool targetExists = File.Exists(to);
        bool caseOnly = string.Equals(from, to, StringComparison.OrdinalIgnoreCase);
        bool bounce = caseOnly && (OperatingSystem.IsWindows() ||
            (targetExists && !Directory.EnumerateFiles(Path.GetDirectoryName(to)!).Contains(to, StringComparer.Ordinal)));
        if (!bounce && targetExists) return RenameOutcome.TargetExists;
        if (!bounce && FindBackups(to).Count > 0)
            throw new IOException("The destination filename already has backups. Choose a different name to keep backup histories separate.");

        string? targetDir = Path.GetDirectoryName(to);
        if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);

        if (!bounce)
        {
            var copiedBackups = CopyBackupsForRename(from, to);
            try { File.Move(from, to); }
            catch
            {
                foreach (string copy in copiedBackups)
                    try { File.Delete(copy); } catch { }
                throw;
            }
            return RenameOutcome.Renamed;
        }

        // A direct case-only Move is a no-op (or throws) on a case-insensitive filesystem, so bounce
        // through a temp name in the same directory to force the rename through.
        string temp = from + ".aa-rename-" + Guid.NewGuid().ToString("N")[..8];
        File.Move(from, temp);
        try
        {
            File.Move(temp, to);
        }
        catch
        {
            // Put it back rather than leave the file orphaned under the temp name.
            try { File.Move(temp, from); } catch { /* nothing better to do; rethrow the real error */ }
            throw;
        }
        return RenameOutcome.Renamed;
    }

    private static List<string> CopyBackupsForRename(string from, string to)
    {
        var copied = new List<string>();
        try
        {
            foreach (string backup in FindBackups(from))
            {
                string suffix = backup[(from.Length + BackupSuffix.Length)..];
                DateTime stamp = DateTime.TryParseExact(suffix, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                    ? parsed : File.GetLastWriteTimeUtc(backup);
                string destination;
                do
                {
                    destination = to + BackupSuffix + stamp.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                    stamp = stamp.AddSeconds(1);
                } while (File.Exists(destination));
                CopyAtomic(backup, destination);
                copied.Add(destination);
            }
            return copied;
        }
        catch
        {
            foreach (string copy in copied)
                try { File.Delete(copy); } catch { }
            throw;
        }
    }

    /// <summary>Assert-based check for the case-only branch (no test framework in this repo).</summary>
    public static void SelfCheck()
    {
        string dir = Path.Combine(Path.GetTempPath(), "aa-selfcheck-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string lower = Path.Combine(dir, "song.mp3");
            string upper = Path.Combine(dir, "SONG.mp3");
            File.WriteAllText(lower, "x");

            Assert(Rename(lower, upper) == RenameOutcome.Renamed, "case-only rename should report Renamed");
            Assert(Path.GetFileName(Directory.GetFiles(dir)[0]) == "SONG.mp3", "case-only rename should land on disk");

            Assert(Rename(upper, upper) == RenameOutcome.Unchanged, "same path should be Unchanged");

            string other = Path.Combine(dir, "other.mp3");
            File.WriteAllText(other, "y");
            Assert(Rename(other, upper) == RenameOutcome.TargetExists, "collision should be TargetExists");
            Assert(File.ReadAllText(upper) == "x", "collision must not overwrite");

            string moved = Path.Combine(dir, "sub", "moved.mp3");
            Assert(Rename(other, moved) == RenameOutcome.Renamed, "rename into a new folder should work");
            Assert(File.Exists(moved), "target directory should have been created");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        static void Assert(bool ok, string what)
        {
            if (!ok) throw new Exception("FileRenamer.SelfCheck failed: " + what);
        }
    }
}
