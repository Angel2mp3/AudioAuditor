namespace AudioQualityChecker.Services;

/// <summary>Edits a sibling copy and commits it only after the copy can be read.</summary>
public static class MetadataWriteTransaction
{
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static void Edit(string path, bool backup, Action<TagLib.File> apply, CancellationToken token = default)
        => RunAsync(path, backup, stage =>
        {
            using var file = TagLib.File.Create(stage);
            apply(file);
            token.ThrowIfCancellationRequested();
            file.Save();
            return Task.FromResult(true);
        }, token).GetAwaiter().GetResult();

    internal static async Task<T> RunAsync<T>(string path, bool backup, Func<string, Task<T>> edit,
        CancellationToken token = default, AudioFileStamp? expected = null, Action? validateSources = null,
        Action<string, string>? replace = null)
    {
        token.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        string target = ResolveTarget(path);
        using var mutation = AudioFileMutationGuard.AcquireWrite(path, target);
        var source = AudioFileStamp.Capture(target) ?? throw new IOException("The recording is unavailable.");
        void CheckSource()
        {
            token.ThrowIfCancellationRequested();
            if (!Paths.Equals(target, ResolveTarget(path)) || !source.IsCurrent()
                || (expected is { } original && !original.IsCurrent()))
                throw new IOException("The recording changed. Reload its metadata and try again.");
        }
        CheckSource();
        string stage = Path.Combine(Path.GetDirectoryName(target)!, $".audioauditor-edit-{Guid.NewGuid():N}{Path.GetExtension(target)}");
        try
        {
            File.Copy(target, stage);
            token.ThrowIfCancellationRequested();
            T result = await edit(stage).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            using (var verified = TagLib.File.Create(stage))
                _ = verified.Properties;
            using (var output = new FileStream(stage, FileMode.Open, FileAccess.Write, FileShare.Read))
                output.Flush(flushToDisk: true);
            CheckSource();
            validateSources?.Invoke();
            if (backup) FileRenamer.CreateBackup(target);
            CheckSource();
            validateSources?.Invoke();
            if (replace == null) File.Replace(stage, target, null);
            else replace(stage, target);
            return result;
        }
        finally
        {
            try
            {
                if (File.Exists(stage)) File.SetAttributes(stage, FileAttributes.Normal);
                File.Delete(stage);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string ResolveTarget(string path) =>
        File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
}
