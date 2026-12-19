using System;
using System.IO;
using System.Threading;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Read and write for the small JSON stores (custom themes, EQ profiles, Now Playing layouts),
    /// which rewrite the whole file from what they last read. Treating "could not read" like "no
    /// file" turned one transient lock or one bad field into a save that erased every entry.
    ///
    /// - A missing file reads as null.
    /// - A file that stays locked throws <see cref="IOException"/>, so the caller refuses to save.
    /// - A file that is readable but does not parse is moved to <c>&lt;file&gt;.bad-&lt;utc&gt;</c>, where it
    ///   can still be recovered, and the store then starts again empty.
    /// - Writes go to a temporary file first, so a crash mid-write cannot leave half a file.
    /// </summary>
    internal static class JsonStoreFile
    {
        private const int ReadAttempts = 4;

        /// <summary>The file's text, or null when it does not exist. Retries briefly on a sharing violation.</summary>
        internal static string? ReadOrNull(string path)
        {
            for (int attempt = 1; ; attempt++)
            {
                try { return File.ReadAllText(path); }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
                catch (IOException) when (attempt < ReadAttempts) { Thread.Sleep(40 * attempt); }
            }
        }

        /// <summary>
        /// Parses the file with <paramref name="parse"/>. Null when the file is missing; the default
        /// when it does not parse, after moving it aside. IO failures propagate, including a
        /// failure to move the unparseable file aside.
        /// </summary>
        internal static T? Load<T>(string path, Func<string, T> parse) where T : class
        {
            string? text = ReadOrNull(path);
            if (text == null) return null;
            try { return parse(text); }
            catch (Exception error) when (error is not IOException and not UnauthorizedAccessException and not OutOfMemoryException)
            {
                SetAside(path, error);
                return null;
            }
        }

        /// <summary>
        /// Moves an unparseable file aside. Throws <see cref="IOException"/> when the move fails:
        /// the original is still in place, so the caller must refuse to save rather than start an
        /// empty store that its next write would put over the only copy.
        /// </summary>
        internal static void SetAside(string path, Exception? reason = null)
        {
            string aside = path + ".bad-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                File.Move(path, aside);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new IOException("The unreadable file could not be set aside, so it was left unchanged.", error);
            }
            LocalCrashLogger.WriteRecoverable(RecoverableOperation.SettingsLoad,
                reason ?? new InvalidDataException("Unreadable settings file was set aside."));
        }

        internal static void WriteAtomic(string path, string text)
        {
            string fullPath = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            string temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, text);
                File.Move(temporary, fullPath, overwrite: true);
            }
            finally
            {
                try { File.Delete(temporary); } catch { }
            }
        }
    }
}
