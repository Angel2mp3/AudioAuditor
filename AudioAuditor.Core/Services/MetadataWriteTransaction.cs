namespace AudioQualityChecker.Services;

/// <summary>Edits a sibling copy and commits it only after the copy can be read.</summary>
public static class MetadataWriteTransaction
{
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static void Edit(string path, bool backup, Action<TagLib.File> apply, CancellationToken token = default)
        => Edit(path, backup, apply, token, null);

    internal static void Edit(string path, bool backup, Action<TagLib.File> apply, CancellationToken token, AudioFileStamp? expected)
        => RunAsync(path, backup, stage =>
        {
            using var file = TagLib.File.Create(stage);
            apply(file);
            token.ThrowIfCancellationRequested();
            file.Save();
            return Task.FromResult(true);
        }, token, expected).GetAwaiter().GetResult();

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
        if (File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly))
            throw new UnauthorizedAccessException("The file is read-only. Turn that off in its properties and try again.");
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
        catch (Exception ex) when (ex is TagLib.UnsupportedFormatException || ex.Message.Contains(Path.GetFileName(stage), StringComparison.OrdinalIgnoreCase))
        {
            // The working copy is gone by the time this is read, so its name would only mislead.
            string message = ex is TagLib.UnsupportedFormatException
                ? $"Tags in {Path.GetExtension(target).ToLowerInvariant()} files can't be edited."
                : ex.Message.Replace(stage, path, StringComparison.OrdinalIgnoreCase)
                    .Replace(Path.GetFileName(stage), Path.GetFileName(path), StringComparison.OrdinalIgnoreCase);
            throw ex switch
            {
                TagLib.UnsupportedFormatException => new TagLib.UnsupportedFormatException(message, ex),
                TagLib.CorruptFileException => new TagLib.CorruptFileException(message, ex),
                UnauthorizedAccessException => new UnauthorizedAccessException(message, ex),
                _ => new IOException(message, ex)
            };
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
