using AudioQualityChecker.Services.Analysis;
using AudioQualityChecker.Models;
using NAudio.Dmo;
using NAudio.Wave;

namespace AudioQualityChecker.Services;

public sealed record TrackReplayGainMeasurement(double Gain, double Peak, double IntegratedLufs,
    long SourceLength, DateTime LastWriteUtc)
{
    internal IReadOnlyList<double> Blocks { get; init; } = Array.Empty<double>();

    // Two measurements of the same audio are equal; the block list would compare by reference.
    public bool Equals(TrackReplayGainMeasurement? other) => other != null
        && (Gain, Peak, IntegratedLufs, SourceLength, LastWriteUtc) == (other.Gain, other.Peak, other.IntegratedLufs, other.SourceLength, other.LastWriteUtc);

    public override int GetHashCode() => HashCode.Combine(Gain, Peak, IntegratedLufs, SourceLength, LastWriteUtc);
}

public sealed record AlbumReplayGainMeasurement(double Gain, double Peak, double IntegratedLufs);

public static partial class AudioAnalyzer
{
    internal const string NoMeasurableLoudness = "No measurable gated loudness: the audio is silent, too quiet, or shorter than 400 ms.";

    /// <summary>
    /// Loudness of several tracks as if they were one recording. The gate runs over all their blocks
    /// together: averaging the track values would let a quiet interlude count as much as a long song.
    /// </summary>
    public static AlbumReplayGainMeasurement MeasureAlbumReplayGain(IReadOnlyList<TrackReplayGainMeasurement> tracks)
    {
        double lufs = LufsContributor.Integrate(tracks.SelectMany(t => t.Blocks).ToArray()) ?? throw new InvalidDataException(NoMeasurableLoudness);
        return new(Math.Round(-18.0 - lufs, 2), tracks.Max(t => t.Peak), lufs);
    }

    /// <summary>Measures gated BS.1770 loudness at a -18 LUFS reference without writing tags.</summary>
    public static TrackReplayGainMeasurement MeasureTrackReplayGain(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var source = new FileInfo(path);
        long length = source.Length;
        DateTime written = source.LastWriteTimeUtc;
        var (reader, samples, format) = OpenReplayGainAudio(path, ct);
        using (reader)
        {
            if (samples == null || format == null) throw new NotSupportedException("No audio decoder is available for this file.");
            int channels = format.Channels;
            if (channels is not (1 or 2 or 6))
                throw new NotSupportedException("Track ReplayGain supports mono, stereo and standard WAVE-order 5.1 audio.");
            var loudness = new LufsContributor(format.SampleRate, channels);
            if (channels == 6)
            {
                uint mask = ReplayGainSurroundMask(path, reader, format);
                if (mask is not (0x3F or 0x60F) || !loudness.SetWaveChannelMask(mask))
                    throw new NotSupportedException("Track ReplayGain requires a supported 5.1 speaker layout for six-channel audio.");
            }
            var buffer = new float[4096 * channels];
            var maximums = new float[4096];
            double peak = 0;
            int carry = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int read = samples.Read(buffer, carry, buffer.Length - carry);
                if (read <= 0) break;
                int available = carry + read, frames = available / channels;
                for (int i = 0; i < frames * channels; i++)
                {
                    if (!float.IsFinite(buffer[i])) throw new InvalidDataException("Audio contains non-finite samples.");
                    peak = Math.Max(peak, Math.Abs(buffer[i]));
                }
                loudness.ProcessBlock(buffer, maximums, frames, channels);
                carry = available % channels;
                if (carry > 0) Array.Copy(buffer, frames * channels, buffer, 0, carry);
            }
            if (carry != 0) throw new InvalidDataException("Audio ends with an incomplete sample frame.");
            loudness.Complete(new AudioFileInfo());
            if (loudness.IntegratedLoudness is not double lufs || !double.IsFinite(lufs) || peak < 1e-10)
                throw new InvalidDataException(NoMeasurableLoudness);
            ct.ThrowIfCancellationRequested();
            return new TrackReplayGainMeasurement(Math.Round(-18.0 - lufs, 2), Math.Round(peak, 6), lufs, length, written) { Blocks = loudness.BlockLoudness };
        }
    }

    private static (IDisposable Reader, ISampleProvider Samples, WaveFormat Format) OpenReplayGainAudio(string path, CancellationToken ct)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".wav" or ".wave" or ".bwf" or ".rf64"))
            return OpenAudioFile(path, ct);

        WaveFileReader? wave;
        try { wave = new WaveFileReader(path); }
        catch (Exception ex) when (ex is InvalidDataException or FormatException)
        {
            return OpenAudioFile(path, ct);
        }

        try
        {
            if (wave.WaveFormat is { Channels: 6 } layout)
            {
                var pcm = ReplayGainPcmFormat(layout);
                if (pcm != null)
                {
                    if (pcm.BlockAlign != layout.BlockAlign) throw new InvalidDataException("Invalid WAVE block alignment.");
                    // Preserve the speaker mask while exposing the PCM bytes to the managed sample converter.
                    var samples = new RawSourceWaveStream(wave, pcm).ToSampleProvider();
                    var owner = wave;
                    wave = null;
                    return (owner, samples, layout);
                }
            }
        }
        finally { wave?.Dispose(); }
        return OpenAudioFile(path, ct);
    }

    private static WaveFormat? ReplayGainPcmFormat(WaveFormat format)
    {
        if (format.Encoding is WaveFormatEncoding.Pcm or WaveFormatEncoding.IeeeFloat) return format;
        if (format.Encoding != WaveFormatEncoding.Extensible) return null;

        // WaveFileReader exposes an extensible fmt chunk as WaveFormatExtraData.
        Guid subtype = format switch
        {
            WaveFormatExtensible extensible => extensible.SubFormat,
            WaveFormatExtraData { ExtraSize: >= 22 } extra => new Guid(extra.ExtraData.AsSpan(6, 16)),
            _ => Guid.Empty
        };
        if (subtype == AudioMediaSubtypes.MEDIASUBTYPE_PCM)
            return new WaveFormat(format.SampleRate, format.BitsPerSample, format.Channels);
        if (subtype == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT && format.BitsPerSample == 32)
            return WaveFormat.CreateIeeeFloatWaveFormat(format.SampleRate, format.Channels);
        throw new NotSupportedException("Track ReplayGain requires PCM or IEEE float for WAVE extensible audio.");
    }

    private static uint ReplayGainSurroundMask(string path, IDisposable reader, WaveFormat format)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (reader is WaveFileReader)
        {
            if (format.Encoding == WaveFormatEncoding.Extensible)
                return LufsContributor.ReadWaveChannelMask(format);
            if (format.Encoding is WaveFormatEncoding.Pcm or WaveFormatEncoding.IeeeFloat)
                return 0x3F;
        }

        if (extension is ".flac" or ".fla" && reader is ProgressivePlaybackStream or FlacFileReader)
            return FullFileAnalysis.FlacChannelMask(path, 6);

        var layout = FullFileAnalysis.FindWaveChannelLayout(path, reader, format, 6);
        return layout == null ? 0 : LufsContributor.ReadWaveChannelMask(layout);
    }
}
