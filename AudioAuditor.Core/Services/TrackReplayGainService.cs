using System.Globalization;

namespace AudioQualityChecker.Services;

public static class TrackReplayGainService
{
    /// <summary>Writes measured track gain to a verified copy, then replaces the original.</summary>
    public static void Write(string path, TrackReplayGainMeasurement measurement, bool createBackup = true, CancellationToken ct = default)
    {
        if (!double.IsFinite(measurement.Gain) || !double.IsFinite(measurement.Peak) || measurement.Peak <= 0)
            throw new ArgumentException("ReplayGain measurements must be finite and the peak positive.", nameof(measurement));
        path = Path.GetFullPath(path);
        using var mutation = AudioFileMutationGuard.AcquireWrite(path);
        void CheckSource()
        {
            var stat = new FileInfo(path);
            if (!stat.Exists || stat.Length != measurement.SourceLength || stat.LastWriteTimeUtc != measurement.LastWriteUtc)
                throw new IOException("The file changed after measurement; measure it again before writing.");
        }
        ct.ThrowIfCancellationRequested();
        CheckSource();
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileNameWithoutExtension(path)
            + ".aa-gain-" + Guid.NewGuid().ToString("N") + Path.GetExtension(path));
        try
        {
            File.Copy(path, temporary);
            using (var tags = TagLib.File.Create(temporary))
            {
                if (MatroskaTagFields.Anchor(tags) is { } mka)
                {
                    string gain = measurement.Gain.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) + " dB";
                    string peak = measurement.Peak.ToString("F6", CultureInfo.InvariantCulture);
                    if (!MatroskaTagFields.TrySet(mka, TagLib.Matroska.TargetType.TRACK, "REPLAYGAIN_TRACK_GAIN", gain)
                        || !MatroskaTagFields.TrySet(mka, TagLib.Matroska.TargetType.TRACK, "REPLAYGAIN_TRACK_PEAK", peak))
                        throw new NotSupportedException("This container cannot store track ReplayGain tags.");
                }
                else
                {
                    var type = Path.GetExtension(path).ToLowerInvariant() switch
                    {
                        ".flac" or ".ogg" or ".oga" or ".opus" => TagLib.TagTypes.Xiph,
                        ".mp3" or ".mp2" or ".wav" or ".bwf" or ".aif" or ".aiff" or ".dsf" => TagLib.TagTypes.Id3v2,
                        ".m4a" or ".m4b" or ".mp4" or ".alac" => TagLib.TagTypes.Apple,
                        ".ape" or ".wv" or ".mpc" => TagLib.TagTypes.Ape,
                        ".wma" => TagLib.TagTypes.Asf,
                        _ => TagLib.TagTypes.None
                    };
                    var native = type == TagLib.TagTypes.None ? null : tags.GetTag(type, true);
                    if (native == null) throw new NotSupportedException("This format cannot store supported track ReplayGain tags.");
                    native.ReplayGainTrackGain = measurement.Gain;
                    native.ReplayGainTrackPeak = measurement.Peak;
                    // Existing secondary tags must not keep a contradictory track gain.
                    tags.Tag.ReplayGainTrackGain = measurement.Gain;
                    tags.Tag.ReplayGainTrackPeak = measurement.Peak;
                }
                tags.Save();
            }
            using (var verify = TagLib.File.Create(temporary))
            {
                double gain = verify.Tag.ReplayGainTrackGain, peak = verify.Tag.ReplayGainTrackPeak;
                if (MatroskaTagFields.Anchor(verify) != null)
                {
                    string value = MatroskaTagFields.Get(verify, "REPLAYGAIN_TRACK_GAIN") ?? "";
                    double.TryParse(value.Replace("dB", "", StringComparison.OrdinalIgnoreCase).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out gain);
                    double.TryParse(MatroskaTagFields.Get(verify, "REPLAYGAIN_TRACK_PEAK"), NumberStyles.Float, CultureInfo.InvariantCulture, out peak);
                }
                if (!double.IsFinite(gain) || !double.IsFinite(peak) || Math.Abs(gain - measurement.Gain) > 0.011 || Math.Abs(peak - measurement.Peak) > 0.00001)
                    throw new IOException("The container did not retain the ReplayGain tags; the original file was preserved.");
            }
            ct.ThrowIfCancellationRequested();
            CheckSource();
            if (createBackup) FileRenamer.CreateBackup(path);
            ct.ThrowIfCancellationRequested();
            CheckSource();
            File.Replace(temporary, path, null);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
