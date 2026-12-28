using AudioQualityChecker.Abstractions;
using AudioQualityChecker.Models;
using NAudio.Wave;
using static AudioQualityChecker.Services.AudioAnalyzer;

namespace AudioQualityChecker.Services.Analysis;

internal static class FullFileAnalysis
{
    internal static string ContributorPhase(IFullFileAnalysisContributor contributor) => contributor switch
    {
        AudioDefectContributor => "audio-defects",
        SilenceContributor => "silence",
        DynamicRangeContributor => "dynamic-range",
        LufsContributor => "lufs",
        BitDepthContributor => "bit-depth",
        SpatialMotionContributor => "8d",
        _ => "true-peak"
    };
    internal static void Run(string filePath, AudioFileInfo info, IAnalysisSettings settings, CancellationToken ct, SharedAudioSource? shared = null)
    {
        var lease = AudioLease.Open(filePath, shared, ct);
        var samples = lease.Samples;
        var format = lease.Format;
        if (samples == null || format == null)
        {
            lease.Dispose();
            return;
        }

        using (lease)
        {
            int sampleRate = format.SampleRate;
            int channels = format.Channels;
            int blockSize = 4096;
            float[] buffer = new float[blockSize * channels];
            // Per-frame channel maximum, computed once per block and handed to every
            // contributor. Only the silence check reads it.
            bool needsChannelMaxima = settings.EnableSilenceDetection;
            float[] maxAbs = needsChannelMaxima ? new float[blockSize] : Array.Empty<float>();
            var contributors = CreateContributors(info, settings, sampleRate, channels, ct, lease.Reader, format);
            using var timings = PhaseTotals.Start(new[] { "full.decode", "full.channel-maxima" }.Concat(contributors.Select(c => "full." + ContributorPhase(c))).ToArray());
            int read;
            int frameCounter = 0;
            long decodedFrames = 0;
            while (true)
            {
                using (timings?.Measure(0))
                    read = samples.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                    break;
                ct.ThrowIfCancellationRequested();
                frameCounter += read / channels;
                if (frameCounter >= sampleRate)
                {
                    frameCounter = 0;
                    WaitIfPaused(ct);
                }

                int frames = read / channels;
                if (read % channels != 0) throw new InvalidDataException("Decoder returned a partial sample frame.");
                decodedFrames += frames;
                if (needsChannelMaxima)
                {
                    using var measurement = timings?.Measure(1);
                    for (int i = 0; i < frames; i++)
                    {
                        int offset = i * channels;
                        float frameMax = 0;
                        for (int ch = 0; ch < channels; ch++)
                        {
                            float abs = Math.Abs(buffer[offset + ch]);
                            if (abs > frameMax)
                                frameMax = abs;
                        }

                        maxAbs[i] = frameMax;
                    }
                }

                // One interface dispatch per block rather than one per frame per contributor —
                // at 4096 frames a block that is four orders of magnitude fewer virtual calls
                // over a full-length track. Each contributor walks the block in frame order, so
                // the arithmetic and its ordering are unchanged.
                for (int contributorIndex = 0; contributorIndex < contributors.Count; contributorIndex++)
                {
                    using var measurement = timings?.Measure(contributorIndex + 2);
                    contributors[contributorIndex].ProcessBlock(buffer, maxAbs, frames, channels);
                }
            }

            bool shortRead = settings.EnableAudioDefects && lease.Reader is NAudio.Wave.WaveStream stream
                && AnalysisDecoder.CanCheckDeclaredDuration(filePath)
                && decodedFrames + 1 < AnalysisDecoder.DeclaredDurationSeconds(filePath, stream) * sampleRate;
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < contributors.Count; i++)
            {
                using var measurement = timings?.Measure(i + 2);
                if (contributors[i] is AudioDefectContributor defects)
                    defects.Complete(info, !shortRead, shortRead ? "Decoded audio ended before its declared duration." : "");
                else contributors[i].Complete(info);
            }

            Thread.Yield();
        }
    }

    internal static List<IFullFileAnalysisContributor> CreateContributors(AudioFileInfo info, IAnalysisSettings settings,
        int sampleRate, int channels, CancellationToken ct, object? reader = null, WaveFormat? format = null)
    {
        var contributors = new List<IFullFileAnalysisContributor>(6);
        if (settings.EnableBitDepthAnalysis && BitDepthContributor.Applies(info)
            && !BitDepthContributor.IsNarrowingReader(reader, info.BitsPerSample))
            contributors.Add(new BitDepthContributor(info.BitsPerSample,
                info.BitsPerSample != 32 || BitDepthContributor.CanClassify32Bit(info.FilePath)));
        if (settings.EnableAudioDefects)
            contributors.Add(new AudioDefectContributor(sampleRate, channels, settings.AudioDefectSensitivity, ct));
        if (settings.EnableSilenceDetection)
            contributors.Add(new SilenceContributor(settings, sampleRate));
        if (settings.EnableDynamicRange)
            contributors.Add(new DynamicRangeContributor(sampleRate, channels));
        if (settings.EnableTruePeak)
            contributors.Add(CreateTruePeakContributor(channels, ct));
        if (settings.Enable8DDetection && channels == 2)
            contributors.Add(new SpatialMotionContributor(sampleRate, ct));
        if (settings.EnableLufs && info.TrueHd != null)
        {
            var loudness = new LufsContributor(sampleRate, channels);
            if (loudness.SetTrueHdChannelLabels(info.TrueHd.ChannelLabels))
                contributors.Add(loudness);
            else
                info.TrueHd.ChecksNotPerformed = info.TrueHd.ChecksNotPerformed.Append("analysis.lufs.unsupported_channel_layout").ToArray();
        }
        else if (settings.EnableLufs)
        {
            if (channels <= 2)
                contributors.Add(new LufsContributor(sampleRate, channels));
            else
            {
                var loudness = new LufsContributor(sampleRate, channels);
                if (loudness.SetWaveChannelMask(FindChannelMask(info.FilePath, reader, format, channels))) contributors.Add(loudness);
            }
        }
        return contributors;
    }

    /// <summary>The speaker mask of a multichannel recording, or 0 when its layout is not known.</summary>
    internal static uint FindChannelMask(string path, object? reader, WaveFormat? format, int channels)
    {
        if (FindWaveChannelLayout(path, reader, format, channels) is { } layout) return LufsContributor.ReadWaveChannelMask(layout);
        return Path.GetExtension(path).ToLowerInvariant() is ".flac" or ".fla" ? FlacChannelMask(path, channels) : 0;
    }

    /// <summary>
    /// FLAC fixes the speaker order for each channel count. A WAVEFORMATEXTENSIBLE_CHANNEL_MASK
    /// comment replaces it; one that cannot be read leaves the layout unknown.
    /// </summary>
    internal static uint FlacChannelMask(string path, int channels)
    {
        try
        {
            using var tags = TagLib.File.Create(path);
            string[]? masks = (tags.GetTag(TagLib.TagTypes.Xiph) as TagLib.Ogg.XiphComment)
                ?.GetField("WAVEFORMATEXTENSIBLE_CHANNEL_MASK");
            if (masks is { Length: > 0 })
                return masks.Length == 1 && masks[0].StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    && uint.TryParse(masks[0].AsSpan(2), System.Globalization.NumberStyles.AllowHexSpecifier,
                        System.Globalization.CultureInfo.InvariantCulture, out uint mask)
                    ? mask : 0;
        }
        // Unreadable tags say nothing about the layout, which the format itself defines.
        catch (Exception ex) when (ex is TagLib.CorruptFileException or TagLib.UnsupportedFormatException) { }
        return channels switch { 3 => 0x7, 4 => 0x33, 5 => 0x37, 6 => 0x3F, 7 => 0x70F, 8 => 0x63F, _ => 0u };
    }

    internal static WaveFormat? FindWaveChannelLayout(string path, object? reader, WaveFormat? format, int channels)
    {
        if (format is { Encoding: WaveFormatEncoding.Extensible, Channels: var decodedChannels } decoded && decodedChannels == channels) return decoded;
        if (reader is WaveStream { WaveFormat: { Encoding: WaveFormatEncoding.Extensible } source } && source.Channels == channels) return source;
        // AudioFileReader advertises a float sample format without the WAV header's channel mask.
        // WaveFileReader can expose that header as either WaveFormatExtensible or WaveFormatExtraData.
        if (Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var header = new WaveFileReader(path);
                if (header.WaveFormat is { Encoding: WaveFormatEncoding.Extensible } waveform && waveform.Channels == channels) return waveform;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException) { }
        }
        return null;
    }
}
