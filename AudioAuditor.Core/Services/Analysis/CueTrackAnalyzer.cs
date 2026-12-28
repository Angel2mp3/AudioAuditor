using AudioQualityChecker.Models;
using NAudio.Wave;

namespace AudioQualityChecker.Services.Analysis;

/// <summary>
/// Measures the tracks of a CUE image one after another while decoding the image once from the
/// start, so every boundary is exact to the sample and no decoder has to seek.
/// </summary>
internal static class CueTrackAnalyzer
{
    /// <returns>The tracks that could not be read. One that is only too short to measure is not among them.</returns>
    internal static IReadOnlyCollection<AudioFileInfo> Measure(IReadOnlyList<AudioFileInfo> tracks, AudioFileInfo image, AnalysisSettingsSnapshot settings,
        bool useCache, CancellationToken token, bool refresh = false)
    {
        if (tracks.Count == 0) return [];
        token.ThrowIfCancellationRequested();
        string path = CueVirtualTracks.AudioPath(tracks[0]);
        // An image replaced since it was analyzed would pair one file's verdict with another's tracks.
        if (AudioFileStamp.Capture(path) is not { } stamp || image.FileSizeBytes > 0 && image.FileSizeBytes != stamp.Length) return tracks;

        string fingerprint = settings.CacheFingerprint;
        string Key(AudioFileInfo track) => FormattableString.Invariant(
            $"{fingerprint}|cue={track.CueStartTime.Ticks}-{track.CueEndTime.Ticks}|rules={ScanCacheService.DetectorRulesRevision}");

        var pending = new List<AudioFileInfo>();
        foreach (var track in tracks)
        {
            if (useCache && !refresh && ScanCacheService.TryGet(track.FilePath, stamp.Length, stamp.LastWriteUtc, Key(track), out var saved) && saved != null)
            {
                Apply(track, saved, settings);
                (track.Status, track.QualityEvidence) = (saved.Status, saved.QualityEvidence);
            }
            else pending.Add(track);
        }
        if (pending.Count == 0) return [];

        // Defects were scanned over the whole image and are already divided between the tracks.
        var checks = settings with { EnableAudioDefects = false };
        using var trueHd = TrueHdAudio.BeginFileScope(path, image.TrueHdSelection);
        var failed = pending.ToHashSet();
        Decoder? decoder = null;
        bool tolerant = false;
        try
        {
            var queue = new Queue<AudioFileInfo>(pending.OrderBy(track => track.CueStartTime));
            while (queue.TryPeek(out var track))
            {
                try
                {
                    decoder ??= Decoder.Open(path, image, tolerant, token);
                    int rate = decoder.Format.SampleRate;
                    long start = (long)Math.Round(track.CueStartTime.TotalSeconds * rate);
                    long end = (long)Math.Round(track.CueEndTime.TotalSeconds * rate);
                    long[] positions = SampleWindowCollector.SpectralPositions(end - start);
                    if (positions.Length == 0) // Too short for the spectral windows.
                    {
                        failed.Remove(queue.Dequeue());
                        continue;
                    }
                    if (start < decoder.Position)
                    {
                        // Sheets may list overlapping ranges. Going back means decoding again.
                        decoder.Dispose();
                        decoder = null;
                        decoder = Decoder.Open(path, image, tolerant, token);
                    }
                    decoder.SkipTo(start, token);
                    // The image's length is an estimate for some formats, so its last track runs to the end of the audio.
                    decoder.Limit = track.CueEndTime.TotalSeconds >= image.DurationSeconds - 0.002 ? long.MaxValue : end;
                    var measured = Blank(track, image, path);
                    bool optimized = SequentialFileAnalysis.Measure(measured, decoder, decoder.Reader, decoder.Format, end - start,
                        exactLength: false, positions, checks, timed: false, token);
                    if (decoder.Position + rate < end) throw new InvalidDataException("The image ended before the track did.");
                    Apply(track, measured, settings);
                    // Damage found in the image outranks what the readable parts sound like.
                    if (image.Status != AudioStatus.Corrupt) AudioAnalyzer.JudgeCueTrack(track, settings, optimized);
                    if (useCache && stamp.IsCurrent())
                        ScanCacheService.Set(track, Key(track), stamp.Length, stamp.LastWriteUtc);
                    failed.Remove(queue.Dequeue());
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) when (!tolerant)
                {
                    // Start over with the decoder that single files fall back to, which plays past damage.
                    tolerant = true;
                    decoder?.Dispose();
                    decoder = null;
                }
                catch (Exception) when (decoder != null) { queue.Dequeue(); } // The tracks after it may be fine.
                catch (Exception) { break; } // Nothing here can open the image.
            }
        }
        finally { decoder?.Dispose(); }
        return failed;
    }

    private static AudioFileInfo Blank(AudioFileInfo track, AudioFileInfo image, string path) => new()
    {
        FilePath = path,
        ClippingNotChecked = true, SilenceNotChecked = true, FakeStereoNotChecked = true,
        TrueHd = image.TrueHd?.Copy(),
        TrueHdSelection = image.TrueHdSelection,
        Extension = track.Extension,
        // The bitrate check divides size by length, so a track gets its share of the image.
        FileSizeBytes = image.DurationSeconds > 0
            ? (long)(track.FileSizeBytes * Math.Min(1, track.DurationSeconds / image.DurationSeconds)) : track.FileSizeBytes,
        DateModified = track.DateModified,
        SampleRate = track.SampleRate,
        Channels = track.Channels,
        BitsPerSample = track.BitsPerSample,
        DurationSeconds = track.DurationSeconds,
        Duration = track.Duration,
        ReportedBitrate = track.ReportedBitrate,
        IsAlac = track.IsAlac,
        ContainerCodec = track.ContainerCodec,
        ActualFormat = track.ActualFormat
    };

    private static void Apply(AudioFileInfo track, AudioFileInfo measured, AnalysisSettingsSnapshot settings)
    {
        measured.AudioDefects = track.AudioDefects;
        measured.Duration = track.Duration;
        measured.DurationSeconds = track.DurationSeconds;
        SequentialFileAnalysis.Publish(measured, track, settings.EnableBpmDetection);
    }

    /// <summary>The image's decoded audio, readable up to a movable limit.</summary>
    private sealed class Decoder : ISampleProvider, IDisposable
    {
        private readonly ISampleProvider _samples;
        private readonly IDisposable _owner;
        private long _read; // in samples

        private Decoder(ISampleProvider samples, IDisposable reader, IDisposable owner, WaveFormat format) =>
            (_samples, Reader, _owner, Format) = (samples, reader, owner, format);

        internal IDisposable Reader { get; }
        /// <summary>The source's own format, which can carry the speaker layout.</summary>
        internal WaveFormat Format { get; }
        public WaveFormat WaveFormat => _samples.WaveFormat;
        internal long Position => _read / WaveFormat.Channels;
        internal long Limit { get; set; } = long.MaxValue;

        internal static Decoder Open(string path, AudioFileInfo image, bool tolerant, CancellationToken token)
        {
            if (!tolerant && SequentialAnalysisSource.TryOpen(path, token, out _, noTrueHd: image.TrueHd == null) is { } source)
                return new(source, source.Owner, source, source.WaveFormat);
            var lease = AudioLease.Open(path, null, token);
            return new(lease.Samples, lease.Reader, lease.Reader, lease.Format);
        }

        internal void SkipTo(long frame, CancellationToken token)
        {
            Limit = frame;
            var discard = new float[4096 * WaveFormat.Channels];
            while (Read(discard, 0, discard.Length) > 0)
            {
                token.ThrowIfCancellationRequested();
                AudioAnalyzer.WaitIfPaused(token);
            }
            if (Position != frame) throw new InvalidDataException("The image ended before the track began.");
        }

        public int Read(float[] buffer, int offset, int count)
        {
            if (Limit != long.MaxValue) count = (int)Math.Min(count, Limit * WaveFormat.Channels - _read);
            if (count <= 0) return 0;
            int read = _samples.Read(buffer, offset, count);
            _read += read;
            return read;
        }

        public void Dispose() => _owner.Dispose();
    }
}
