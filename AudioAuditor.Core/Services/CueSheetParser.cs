using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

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
        public static CueSheet? Parse(string cuePath)
        {
            if (!File.Exists(cuePath)) return null;

            string[] lines;
            try { lines = File.ReadAllLines(cuePath); }
            catch { return null; }

            var sheet = new CueSheet { SourcePath = Path.GetFullPath(cuePath) };
            string cueDir = Path.GetDirectoryName(cuePath) ?? "";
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
                    sheet.AudioFilePath = "";
                    // FILE "filename.flac" WAVE
                    string val = ExtractQuoted(line, 5);
                    sheet.AudioFileName = val;

                    // Resolve relative to cue file location
                    string? resolved = ResolveInsideCueDir(cueDir, val);
                    if (resolved != null && File.Exists(resolved))
                        sheet.AudioFilePath = resolved;
                    else
                    {
                        // Try same name with common extensions
                        string baseName = Path.GetFileNameWithoutExtension(val);
                        foreach (var ext in new[] { ".flac", ".wav", ".ape", ".wv", ".mp3", ".ogg", ".m4a" })
                        {
                            string? candidate = ResolveInsideCueDir(cueDir, baseName + ext);
                            if (candidate != null && File.Exists(candidate))
                            {
                                sheet.AudioFilePath = candidate;
                                break;
                            }
                        }
                    }
                    if (string.IsNullOrEmpty(sheet.AudioFilePath)) return null;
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
        /// The cue sheet beside <paramref name="audioPath"/> that plays its tracks from it, or null.
        /// Renaming or moving such a file alone breaks the sheet's FILE reference and every track
        /// built from it. Sheets in other folders are not searched; an unreadable folder reads as none.
        /// </summary>
        public static string? FindReferencingSheet(string audioPath)
        {
            if (string.IsNullOrWhiteSpace(audioPath)) return null;
            string full, folder;
            try
            {
                full = Path.GetFullPath(audioPath);
                folder = Path.GetDirectoryName(full) ?? "";
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
            if (folder.Length == 0 || string.Equals(Path.GetExtension(full), ".cue", StringComparison.OrdinalIgnoreCase)) return null;

            List<string> sheets;
            try { sheets = Directory.EnumerateFiles(folder, "*.cue").ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            foreach (string cue in sheets)
                if (Parse(cue) is { } sheet && sheet.AudioFilePaths.Any(p => comparer.Equals(Path.GetFullPath(p), full)))
                    return cue;
            return null;
        }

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
