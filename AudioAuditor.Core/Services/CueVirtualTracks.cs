using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Turns a parsed cue sheet plus its analyzed source file into one
    /// <see cref="AudioFileInfo"/> per track.
    ///
    /// The tracks are "virtual": they all point at the same audio file and carry a start/end
    /// offset into it, with a synthetic <c>FilePath</c> of <c>{audioPath}#CUE{n}</c> so the grid
    /// and the player can tell them apart.
    /// </summary>
    public static class CueVirtualTracks
    {
        /// <summary>Synthetic path identifying track <paramref name="trackNumber"/> of a cue source.</summary>
        public static string TrackId(string audioPath, int trackNumber) => $"{audioPath}#CUE{trackNumber}";

        // The player only ever sees a track's id, so this is how it finds the audio behind one.
        private static readonly StringComparer TrackPathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        private static readonly ConcurrentDictionary<string, (string AudioPath, TimeSpan Start, TimeSpan End)> Tracks =
            new(TrackPathComparer);

        /// <summary>Releases ranges belonging to a cleared library or replaced CLI result session.</summary>
        public static void Clear() => Tracks.Clear();

        /// <summary>Makes a virtual track playable by its id. Other rows are ignored.</summary>
        public static void Register(AudioFileInfo file)
        {
            if (file.IsCueVirtualTrack) Tracks[file.FilePath] = (AudioPath(file), file.CueStartTime, file.CueEndTime);
        }

        /// <summary>The range of a registered track id. An end at or before the start means the end of the file.</summary>
        public static bool TryGetRange(string path, out string audioPath, out TimeSpan start, out TimeSpan end)
        {
            bool found = Tracks.TryGetValue(path, out var track);
            (audioPath, start, end) = track;
            return found;
        }

        /// <summary>The file on disk behind a path the player holds; anything but a registered track id comes back unchanged.</summary>
        public static string RealPath(string path) => Tracks.TryGetValue(path, out var track) ? track.AudioPath : path;

        /// <summary>The file on disk that holds <paramref name="file"/>'s audio; virtual tracks have no file of their own.</summary>
        public static string AudioPath(AudioFileInfo file)
        {
            string path = file.FilePath;
            int suffix = file.IsCueVirtualTrack ? path.LastIndexOf("#CUE", StringComparison.OrdinalIgnoreCase) : -1;
            return suffix >= 0 ? path[..suffix] : path;
        }

        /// <summary>
        /// Builds the virtual tracks for <paramref name="sheet"/> against its analyzed
        /// <paramref name="parent"/>. Tracks whose id is already in <paramref name="existingIds"/>,
        /// and any that work out to a non-positive duration, are skipped.
        /// </summary>
        public static List<AudioFileInfo> Build(CueSheet sheet, AudioFileInfo parent,
            ICollection<string>? existingIds = null)
        {
            var tracks = new List<AudioFileInfo>();
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            string parentPath = parent.FilePath;
            if (string.IsNullOrEmpty(parentPath))
            {
                var sources = sheet.AudioFilePaths.Take(2).ToArray();
                if (sources.Length != 1) return tracks;
                parentPath = sources[0];
            }

            foreach (var track in sheet.Tracks)
            {
                string audioPath = string.IsNullOrEmpty(track.AudioFilePath) ? sheet.AudioFilePath : track.AudioFilePath;
                if (!comparer.Equals(audioPath, parentPath)) continue;
                // The last track has no following INDEX to bound it, so it runs to the end
                // of the source file.
                var endTime = track.EndTime > TimeSpan.Zero
                    ? parent.DurationSeconds > 0 ? TimeSpan.FromSeconds(Math.Min(track.EndTime.TotalSeconds, parent.DurationSeconds)) : track.EndTime
                    : TimeSpan.FromSeconds(parent.DurationSeconds);

                var duration = endTime - track.StartTime;
                if (duration.TotalSeconds <= 0) continue;

                string trackId = TrackId(audioPath, track.TrackNumber);
                if (existingIds != null && existingIds.Contains(trackId)) continue;

                var built = new AudioFileInfo
                {
                    FilePath = trackId,
                    FileName = $"[{track.TrackNumber:D2}] {(string.IsNullOrEmpty(track.Title) ? Path.GetFileNameWithoutExtension(audioPath) : track.Title)}",
                    FolderPath = parent.FolderPath,
                    Title = track.Title,
                    Artist = !string.IsNullOrEmpty(track.Performer) ? track.Performer : parent.Artist,
                    Extension = parent.Extension,
                    SampleRate = parent.SampleRate,
                    BitsPerSample = parent.BitsPerSample,
                    Channels = parent.Channels,
                    ReportedBitrate = parent.ReportedBitrate,
                    ActualBitrate = parent.ActualBitrate,
                    EffectiveFrequency = parent.EffectiveFrequency,
                    CutoffDropDb = parent.CutoffDropDb,
                    AnalysisSampleRate = parent.AnalysisSampleRate,
                    Duration = FormatDuration(duration),
                    DurationSeconds = duration.TotalSeconds,
                    FileSize = parent.FileSize,
                    FileSizeBytes = parent.FileSizeBytes,
                    DateModified = parent.DateModified,
                    DateCreated = parent.DateCreated,
                    Status = parent.Status,
                    QualityEvidence = parent.QualityEvidence?.Copy(),
                    IsCueVirtualTrack = true,
                    AudioDefects = parent.AudioDefects == null ? null : AudioDefectScanner.ForCue(parent.AudioDefects, track.StartTime.TotalSeconds, endTime.TotalSeconds),
                    TrueHdSelection = parent.TrueHdSelection,
                    // Measured over the whole image; HDCD is encoded per disc, not per track.
                    Resolution = parent.Resolution,
                    Hdcd = parent.Hdcd,
                    CueSheetPath = audioPath,
                    CueSheetFilePath = sheet.SourcePath,
                    CueTrackNumber = track.TrackNumber,
                    TrackNumber = track.TrackNumber,
                    CueStartTime = track.StartTime,
                    CueEndTime = endTime,
                };
                Register(built);
                tracks.Add(built);
            }

            return tracks;
        }

        private static string FormatDuration(TimeSpan duration) => duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}:{duration.Minutes:D2}:{duration.Seconds:D2}"
            : $"{duration.Minutes}:{duration.Seconds:D2}";
    }
}
