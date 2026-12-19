using AudioQualityChecker.Models;
using AudioQualityChecker.Services.Analysis;

namespace AudioQualityChecker.Services;

public sealed record AudioWaveformOverview(float[] Minimum, float[] Maximum, long FramesPerBin, int SampleRate, double DurationSeconds);

public static class AudioDefectScanner
{
    public const int DetectorRevision = 1;
    public const int MaximumMarkers = 1000;
    public static TimeSpan ScanTimeBudget(bool integrityEnabled, bool defectsEnabled) =>
        AudioIntegrityService.ScanTimeBudget(integrityEnabled) + (defectsEnabled ? TimeSpan.FromMinutes(10) : TimeSpan.Zero);

    internal static string StreamIdentity(AudioFileInfo row) => row.TrueHdSelection is { } selection
        ? $"track={selection.TrackIndex};presentation={selection.Presentation}" : "default-audio";

    internal static AudioDefectResult Stamp(AudioDefectResult result, AudioFileInfo row)
    {
        var source = new FileInfo(CueVirtualTracks.AudioPath(row));
        return result with { SourceLength = source.Exists ? source.Length : 0,
            SourceLastWriteUtc = source.Exists ? source.LastWriteTimeUtc : default, StreamIdentity = StreamIdentity(row) };
    }

    public static bool IsCurrent(AudioFileInfo row)
    {
        if (row.AudioDefects is not { } result) return false;
        try
        {
            var source = new FileInfo(CueVirtualTracks.AudioPath(row));
            return source.Exists && source.Length == result.SourceLength && source.LastWriteTimeUtc == result.SourceLastWriteUtc
                && result.DetectorRevision == DetectorRevision && result.StreamIdentity == StreamIdentity(row);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    public static AudioDefectResult Scan(AudioFileInfo row, AudioDefectSensitivity sensitivity = AudioDefectSensitivity.Conservative,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!Enum.IsDefined(sensitivity)) throw new ArgumentOutOfRangeException(nameof(sensitivity));
        cancellationToken.ThrowIfCancellationRequested();
        AudioDefectContributor? detector = null;
        AudioDefectResult before;
        try
        {
            before = Stamp(new() { Sensitivity = sensitivity }, row);
            string path = CueVirtualTracks.AudioPath(row);
            using var selection = TrueHdAudio.BeginFileScope(path, row.TrueHdSelection);
            var (owner, samples, format) = AudioAnalyzer.OpenAudioFile(path, cancellationToken);
            if (owner == null || samples == null || format == null)
                return before with { Status = AudioDefectStatus.Unavailable, Details = "No working audio decoder is available for this file." };
            using (owner)
            {
                detector = new(format.SampleRate, format.Channels, sensitivity, cancellationToken);
                var buffer = new float[4096 * format.Channels];
                int read;
                while ((read = samples.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    AudioAnalyzer.WaitIfPaused(cancellationToken);
                    if (read % format.Channels != 0) throw new InvalidDataException("Decoder returned a partial sample frame.");
                    detector.ProcessBlock(buffer, [], read / format.Channels, format.Channels);
                }
                bool shortRead = owner is NAudio.Wave.WaveStream stream && AnalysisDecoder.CanCheckDeclaredDuration(path)
                    && detector.Frames + 1 < AnalysisDecoder.DeclaredDurationSeconds(path, stream) * format.SampleRate;
                var result = Stamp(detector.Finish(!shortRead, shortRead ? "Decoded audio ended before its declared duration." : ""), row);
                if (before.SourceLength != result.SourceLength || before.SourceLastWriteUtc != result.SourceLastWriteUtc)
                    result = result with { Status = AudioDefectStatus.Incomplete, Details = "The source changed while it was being scanned. Scan it again." };
                return row.IsCueVirtualTrack ? ForCue(result, row.CueStartTime.TotalSeconds, row.CueEndTime.TotalSeconds) : result;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var result = detector?.Finish(false, "Decoding stopped: " + ex.Message)
                ?? new AudioDefectResult { Status = ex is NotSupportedException ? AudioDefectStatus.Unavailable : AudioDefectStatus.Error,
                    Sensitivity = sensitivity, Details = ex.Message };
            try { result = Stamp(result, row); } catch (Exception stampError) when (stampError is IOException or UnauthorizedAccessException or ArgumentException) { }
            return row.IsCueVirtualTrack ? ForCue(result, row.CueStartTime.TotalSeconds, row.CueEndTime.TotalSeconds) : result;
        }
    }

    internal static AudioDefectResult ForCue(AudioDefectResult result, double start, double end)
    {
        bool uncovered = end > start && end > result.CoverageSeconds;
        end = end > start ? Math.Min(end, result.CoverageSeconds) : result.CoverageSeconds;
        var events = result.Findings.Where(f => f.EndSeconds > start && f.StartSeconds < end)
            .Select(f => f with { StartSeconds = Math.Max(start, f.StartSeconds) - start, EndSeconds = Math.Min(end, f.EndSeconds) - start,
                Channels = (int[])f.Channels.Clone() }).ToArray();
        bool complete = result.Status is AudioDefectStatus.NoSuspectedDefects or AudioDefectStatus.SuspectedDefects;
        return result with { Findings = events, CoverageSeconds = Math.Max(0, end - start),
            Counts = events.GroupBy(f => f.Kind).ToDictionary(g => g.Key, g => g.Count()),
            Status = complete && result.OmittedEvents == 0 && !uncovered && end > start ? events.Length > 0 ? AudioDefectStatus.SuspectedDefects : AudioDefectStatus.NoSuspectedDefects
                : complete ? AudioDefectStatus.Incomplete : result.Status,
            Details = result.Details + (complete && uncovered ? " The requested CUE range exceeds the decoded coverage." : "")
                + (result.OmittedEvents > 0 ? " Source marker retention was limited; CUE track event counts may be incomplete." : "") };
    }

    /// <summary>Decodes a bounded envelope. Min/max spans all channels so opposite-polarity audio cannot cancel.</summary>
    public static AudioWaveformOverview ReadWaveform(AudioFileInfo row, CancellationToken cancellationToken = default)
    {
        string path = CueVirtualTracks.AudioPath(row);
        var before = Stamp(new(), row);
        using var selection = TrueHdAudio.BeginFileScope(path, row.TrueHdSelection);
        var (owner, samples, format) = AudioAnalyzer.OpenAudioFile(path, cancellationToken);
        if (owner == null || samples == null || format == null) throw new NotSupportedException("No working waveform decoder is available.");
        using (owner)
        {
            const int limit = 16384;
            var minima = new List<float>(limit);
            var maxima = new List<float>(limit);
            long framesPerBin = 64, inBin = 0, position = 0, included = 0;
            long first = row.IsCueVirtualTrack ? (long)Math.Round(row.CueStartTime.TotalSeconds * format.SampleRate) : 0;
            long last = row.IsCueVirtualTrack && row.CueEndTime > row.CueStartTime
                ? (long)Math.Round(row.CueEndTime.TotalSeconds * format.SampleRate) : long.MaxValue;
            float low = 0, high = 0;
            var buffer = new float[4096 * format.Channels];
            int read;
            while (position < last && (read = samples.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int i = 0; i < read / format.Channels && position < last; i++, position++)
                {
                    if (position < first) continue;
                    for (int ch = 0; ch < format.Channels; ch++)
                    {
                        float value = buffer[i * format.Channels + ch];
                        if (!float.IsFinite(value)) continue;
                        low = Math.Min(low, value); high = Math.Max(high, value);
                    }
                    included++;
                    if (++inBin != framesPerBin) continue;
                    minima.Add(low); maxima.Add(high); low = high = 0; inBin = 0;
                    if (minima.Count == limit)
                    {
                        for (int bin = 0; bin < limit / 2; bin++)
                        {
                            minima[bin] = Math.Min(minima[bin * 2], minima[bin * 2 + 1]);
                            maxima[bin] = Math.Max(maxima[bin * 2], maxima[bin * 2 + 1]);
                        }
                        minima.RemoveRange(limit / 2, limit / 2); maxima.RemoveRange(limit / 2, limit / 2);
                        framesPerBin *= 2;
                    }
                }
            }
            if (inBin > 0) { minima.Add(low); maxima.Add(high); }
            var after = Stamp(new(), row);
            if (before.SourceLength != after.SourceLength || before.SourceLastWriteUtc != after.SourceLastWriteUtc)
                throw new IOException("The source changed while its waveform was being read.");
            return new(minima.ToArray(), maxima.ToArray(), framesPerBin, format.SampleRate, included / (double)format.SampleRate);
        }
    }

    internal static void Validate(AudioDefectResult result)
    {
        if (!Enum.IsDefined(result.Status) || !Enum.IsDefined(result.Sensitivity) || result.DetectorRevision < 1
            || !double.IsFinite(result.CoverageSeconds) || result.CoverageSeconds is < 0 or > 3155760000 || result.SampleRate < 0 || result.ChannelCount is < 0 or > 64
            || result.Findings == null || result.Findings.Length > MaximumMarkers || result.Counts == null || result.Counts.Count > 5
            || result.Details == null || result.StreamIdentity == null || result.SourceLength < 0 || result.OmittedEvents < 0
            || result.Counts.Any(kv => !Enum.IsDefined(kv.Key) || kv.Value < 0) || result.Counts.Values.Sum(v => (long)v) > int.MaxValue
            || result.Status is AudioDefectStatus.NoSuspectedDefects or AudioDefectStatus.SuspectedDefects
                && (result.SampleRate == 0 || result.ChannelCount == 0 || result.CoverageSeconds == 0)
            || result.Status == AudioDefectStatus.SuspectedDefects && !result.Counts.Values.Any(v => v > 0)
            || result.Status is AudioDefectStatus.NoSuspectedDefects && (result.Findings.Length != 0 || result.Counts.Values.Any(v => v != 0) || result.OmittedEvents != 0)
            || result.Findings.Any(f => f == null || !Enum.IsDefined(f.Kind) || !double.IsFinite(f.StartSeconds)
                || !double.IsFinite(f.EndSeconds) || f.StartSeconds < 0 || f.EndSeconds < f.StartSeconds
                || f.EndSeconds > result.CoverageSeconds + .001 || f.Channels == null || f.Channels.Length is 0 or > 64
                || f.Channels.Any(c => c < 1 || c > result.ChannelCount) || f.Evidence == null)
            || result.Findings.GroupBy(f => f.Kind).Any(g => result.Counts.GetValueOrDefault(g.Key) < g.Count()))
            throw new InvalidDataException("The report contains invalid audio defect evidence.");
    }
}
