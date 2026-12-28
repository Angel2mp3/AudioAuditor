using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AudioQualityChecker.Services
{
    public class CueTrack
    {
        public string AudioFilePath { get; set; } = "";
        internal int SourceSection { get; set; }
        internal bool HasIndex { get; set; }
        public int TrackNumber { get; set; }
        public string Title { get; set; } = "";
        public string Performer { get; set; } = "";
        public TimeSpan StartTime { get; set; }
        public TimeSpan EndTime { get; set; } // Zero if last track (fills to end)
        public TimeSpan Duration => EndTime > StartTime ? EndTime - StartTime : TimeSpan.Zero;
    }

    public class CueSheet
    {
        public string SourcePath { get; set; } = "";
        public string Title { get; set; } = "";
        public string Performer { get; set; } = "";
        public string AudioFilePath { get; set; } = ""; // resolved absolute path
        public string AudioFileName { get; set; } = ""; // from FILE directive
        public List<CueTrack> Tracks { get; } = new();
        internal List<(string Name, string Path)> Sources { get; } = new();
        public IEnumerable<string> AudioFilePaths => Tracks.Select(t => string.IsNullOrEmpty(t.AudioFilePath) ? AudioFilePath : t.AudioFilePath)
            .Where(p => !string.IsNullOrEmpty(p)).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        public bool ReferencesAudioFile(string path) => AudioFilePaths.Contains(path,
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    public static class CueSheetParser
    {
        /// <summary>
        /// Parse a .cue file and resolve the referenced audio file path.
        /// Returns null if the cue file is invalid or the audio file can't be found.
        /// </summary>
        public static CueSheet? Parse(string cuePath) => Inspect(cuePath).Sheet;

        internal sealed record Inspection(string Path, CueSheet? Sheet, HashSet<string> Candidates, bool Unreadable);

        internal static Inspection Inspect(string cuePath)
        {
            var candidates = new HashSet<string>(CueReferenceIndex.Comparer);
            try
            {
                var bytes = File.ReadAllBytes(cuePath);
                var encoding = new Encoding[] { Encoding.UTF32, new UTF32Encoding(true, true), Encoding.Unicode,
                    Encoding.BigEndianUnicode, Encoding.UTF8 }.FirstOrDefault(e => bytes.AsSpan().StartsWith(e.Preamble));
                string body;
                if (encoding != null)
                {
                    var strict = Encoding.GetEncoding(encoding.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                    body = strict.GetString(bytes, encoding.Preamble.Length, bytes.Length - encoding.Preamble.Length);
                }
                else
                {
                    try { body = new UTF8Encoding(false, true).GetString(bytes); }
                    catch (DecoderFallbackException)
                    {
                        var legacy = CodePagesEncodingProvider.Instance.GetEncoding(1252,
                            EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;
                        body = legacy.GetString(bytes);
                    }
                }

                if (body.Contains('\0')) return new(cuePath, null, candidates, true);
                var lines = new List<string>();
                var sources = new Queue<string>();
                string folder = Path.GetDirectoryName(Path.GetFullPath(cuePath))!;
                bool complete = true;
                using var reader = new StringReader(body);
                while (reader.ReadLine() is { } raw)
                {
                    string line = raw.Trim();
                    int quote = line.IndexOf('"');
                    if (line.Contains('\t'))
                        line = quote < 0 ? line.Replace('\t', ' ') : line[..quote].Replace('\t', ' ') + line[quote..];
                    lines.Add(line);
                    if (!line.StartsWith("FILE ", StringComparison.OrdinalIgnoreCase)) continue;
                    var name = FileName(line);
                    var resolved = ResolveSource(folder, name, candidates);
                    if (resolved == null) complete = false;
                    else sources.Enqueue(resolved);
                }

                // Collect every FILE before parsing tracks. A missing second disc must not
                // remove protection from a readable first disc (or the reverse).
                var sheet = complete ? ParseTracks(cuePath, lines, sources) : null;
                if (sheet != null && !candidates.SetEquals(sheet.AudioFilePaths)) sheet = null;
                return new(cuePath, sheet, candidates, false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return new(cuePath, null, candidates, true);
            }
        }

        private static string FileName(string line)
        {
            string name = ExtractQuoted(line, 5);
            if (line.AsSpan(5).TrimStart().StartsWith("\"")) return name;
            int space = name.LastIndexOf(' ');
            return space > 0 && name[(space + 1)..].ToUpperInvariant() is "WAVE" or "MP3" or "AIFF" or "BINARY" or "MOTOROLA"
                ? name[..space].TrimEnd() : name;
        }

        // A different file already in the destination can take precedence over a
        // fallback extension, even when none of the planned names collide.
        public static bool CanTransferTo(CueSheet sheet, string destination, IReadOnlySet<string> planned)
        {
            string folder = Path.GetDirectoryName(destination)!;
            string original = Path.GetDirectoryName(sheet.SourcePath)!;
            try
            {
                foreach (var (name, path) in sheet.Sources)
                {
                    string expected = Path.Combine(folder, Path.GetRelativePath(original, path));
                    if (!planned.Contains(expected) || !CueReferenceIndex.Comparer.Equals(expected,
                            ResolveSource(folder, name, new(CueReferenceIndex.Comparer), planned))) return false;
                }
                return sheet.Sources.Count != 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        }

        private static readonly string[] FallbackExtensions = [".flac", ".wav", ".ape", ".wv", ".mp3", ".ogg", ".m4a"];

        private static string? ResolveSource(string folder, string name, HashSet<string> candidates,
            IReadOnlySet<string>? planned = null)
        {
            name = name.Replace('\\', '/');
            if (name.StartsWith('/') || name.Contains(':') || name.Split('/').Contains("..")) return null;
            var exact = ResolveInsideCueDir(folder, name);
            if (exact == null) return null;
            var parent = folder;
            var parts = Path.GetRelativePath(folder, exact).Split(Path.DirectorySeparatorChar);
            for (int i = 0; i < parts.Length - 1; i++)
            {
                parent = Path.Combine(parent, parts[i]);
                if (!Directory.Exists(parent) || !File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint)) continue;

                // Keep the lexical names protected without resolving audio through a link.
                candidates.Add(exact);
                foreach (var ext in FallbackExtensions) candidates.Add(Path.ChangeExtension(exact, ext));
                return null;
            }

            if (planned?.Contains(exact) == true) return exact;
            if (File.Exists(exact))
            {
                candidates.Add(exact);
                return File.GetAttributes(exact).HasFlag(FileAttributes.ReparsePoint) ? null : exact;
            }

            var matches = new List<string>();
            foreach (var ext in FallbackExtensions)
            {
                var path = Path.ChangeExtension(exact, ext);
                if (planned?.Contains(path) != true && !File.Exists(path)) continue;
                candidates.Add(path);
                matches.Add(path);
            }
            if (matches.Count != 1) return null;
            return planned?.Contains(matches[0]) == true || !File.GetAttributes(matches[0]).HasFlag(FileAttributes.ReparsePoint)
                ? matches[0] : null;
        }

        private static CueSheet? ParseTracks(string cuePath, List<string> lines, Queue<string> sources)
        {
            var sheet = new CueSheet { SourcePath = Path.GetFullPath(cuePath) };
            CueTrack? currentTrack = null;
            int sourceSection = 0;
            var trackNumbers = new HashSet<int>();

            foreach (var rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;

                if (line.StartsWith("REM ", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (line.StartsWith("TITLE ", StringComparison.OrdinalIgnoreCase))
                {
                    string val = ExtractQuoted(line, 6);
                    if (currentTrack != null)
                        currentTrack.Title = val;
                    else
                        sheet.Title = val;
                }
                else if (line.StartsWith("PERFORMER ", StringComparison.OrdinalIgnoreCase))
                {
                    string val = ExtractQuoted(line, 10);
                    if (currentTrack != null)
                        currentTrack.Performer = val;
                    else
                        sheet.Performer = val;
                }
                else if (line.StartsWith("FILE ", StringComparison.OrdinalIgnoreCase))
                {
                    sourceSection++;
                    currentTrack = null;
                    sheet.AudioFileName = FileName(line);
                    sheet.AudioFilePath = sources.Dequeue();
                    sheet.Sources.Add((sheet.AudioFileName, sheet.AudioFilePath));
                }
                else if (line.StartsWith("TRACK ", StringComparison.OrdinalIgnoreCase))
                {
                    // TRACK 01 AUDIO
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && int.TryParse(parts[1], out int trackNum))
                    {
                        if (string.IsNullOrEmpty(sheet.AudioFilePath) || trackNum <= 0 || !trackNumbers.Add(trackNum)) return null;
                        currentTrack = new CueTrack
                        {
                            AudioFilePath = sheet.AudioFilePath,
                            SourceSection = sourceSection,
                            TrackNumber = trackNum,
                            Performer = sheet.Performer // inherit album performer
                        };
                        sheet.Tracks.Add(currentTrack);
                    }
                    else return null;
                }
                else if (line.StartsWith("INDEX 01 ", StringComparison.OrdinalIgnoreCase) ||
                         line.StartsWith("INDEX 1 ", StringComparison.OrdinalIgnoreCase))
                {
                    // INDEX 01 MM:SS:FF (frames are 1/75 sec)
                    if (currentTrack != null)
                    {
                        string timeStr = line.Substring(line.LastIndexOf(' ') + 1);
                        var timeParts = timeStr.Split(':');
                        if (timeParts.Length != 3 || !int.TryParse(timeParts[0], out int minutes) || minutes < 0
                            || !int.TryParse(timeParts[1], out int seconds) || seconds is < 0 or > 59
                            || !int.TryParse(timeParts[2], out int frames) || frames is < 0 or > 74) return null;
                        currentTrack.StartTime = ParseCueTime(timeStr);
                        currentTrack.HasIndex = true;
                    }
                }
            }

            if (sheet.Tracks.Any(t => !t.HasIndex)) return null;
            // INDEX timestamps restart at each FILE directive.
            for (int i = 0; i < sheet.Tracks.Count - 1; i++)
                if (sheet.Tracks[i].SourceSection == sheet.Tracks[i + 1].SourceSection)
                {
                    if (sheet.Tracks[i + 1].StartTime <= sheet.Tracks[i].StartTime) return null;
                    sheet.Tracks[i].EndTime = sheet.Tracks[i + 1].StartTime;
                }
            // Last track: EndTime stays Zero (means "to end of file")

            if (string.IsNullOrEmpty(sheet.AudioFilePath) || sheet.Tracks.Count == 0)
                return null;

            return sheet;
        }

        /// <summary>
        /// Parse CUE time format MM:SS:FF where FF = frames (1/75 second).
        /// </summary>
        private static TimeSpan ParseCueTime(string time)
        {
            var parts = time.Split(':');
            if (parts.Length != 3) return TimeSpan.Zero;

            if (int.TryParse(parts[0], out int min) &&
                int.TryParse(parts[1], out int sec) &&
                int.TryParse(parts[2], out int frames))
            {
                double totalMs = (min * 60.0 + sec) * 1000.0 + (frames / 75.0 * 1000.0);
                return TimeSpan.FromMilliseconds(totalMs);
            }

            return TimeSpan.Zero;
        }

        /// <summary>
        /// A known or unresolved CUE reference that prevents a standalone file change.
        /// </summary>
        public static string? FindReferencingSheet(string audioPath) => new CueReferenceIndex().Find(audioPath);

        /// <summary>
        /// Resolves a FILE reference against the cue's own folder, rejecting anything that lands
        /// outside it. The name comes from the cue body, and Path.Combine silently discards the
        /// base directory when handed an absolute path — so a cue shipped alongside a download
        /// could otherwise aim the analyzer at any file on disk.
        /// </summary>
        private static string? ResolveInsideCueDir(string cueDir, string relative) =>
            ResolveInsideCueDir(cueDir, relative,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        internal static string? ResolveInsideCueDir(string cueDir, string relative, StringComparison comparison)
        {
            if (string.IsNullOrWhiteSpace(relative)) return null;
            try
            {
                string root = Path.GetFullPath(string.IsNullOrEmpty(cueDir) ? "." : cueDir);
                string full = Path.GetFullPath(Path.Combine(root, relative));

                string rootWithSep = root.EndsWith(Path.DirectorySeparatorChar)
                    ? root
                    : root + Path.DirectorySeparatorChar;

                return full.StartsWith(rootWithSep, comparison) ? full : null;
            }
            catch
            {
                return null; // malformed path characters, too long, etc.
            }
        }

        private static string ExtractQuoted(string line, int offset)
        {
            string rest = line.Substring(offset).Trim();
            if (rest.StartsWith('"'))
            {
                int end = rest.IndexOf('"', 1);
                if (end > 0)
                    return rest.Substring(1, end - 1);
            }
            // No quotes — take everything up to end (or next keyword)
            return rest.TrimEnd();
        }
    }
}
