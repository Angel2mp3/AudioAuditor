using System.Buffers.Binary;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NAudio.Vorbis;

namespace AudioQualityChecker.Services.Analysis;

/// <summary>
/// Managed MPEG decoder. Deliberately not a WaveStream: the analysis passes switch to seeking when they
/// see one, and that would change scan results on Linux and macOS.
/// </summary>
public sealed class NLayerMp3SampleProvider : ISampleProvider, IDisposable
{
    private readonly NLayer.MpegFile _mpeg;
    public NLayerMp3SampleProvider(string filePath)
    {
        _mpeg = new NLayer.MpegFile(filePath);
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(_mpeg.SampleRate, _mpeg.Channels);
    }

    public WaveFormat WaveFormat { get; }

    /// <summary>Audio frames in the file, from NLayer's scan of the MPEG frame headers.</summary>
    public long TotalFrames => _mpeg.Length / (sizeof(float) * _mpeg.Channels);

    public int Read(float[] buffer, int offset, int count) => _mpeg.ReadSamples(buffer, offset, count);
    public void Dispose() => _mpeg.Dispose();
}

internal static class AnalysisDecoder
{
    internal static bool CanCheckDeclaredDuration(string filePath) =>
        Path.GetExtension(filePath).ToLowerInvariant() is ".wav" or ".wave" or ".bwf" or ".rf64" or ".flac" or ".fla";

    internal static double DeclaredDurationSeconds(string filePath, WaveStream stream)
    {
        if (Path.GetExtension(filePath).ToLowerInvariant() is ".wav" or ".wave" or ".bwf" or ".rf64")
            try
            {
                if (StreamedWaveReader.TryOpen(filePath, out var streamed))
                    using (streamed) return streamed!.TotalTime.TotalSeconds;
                // A generic decoder can report the truncated length it managed to read rather than
                // the length in the WAV header. The header is the coverage claim being checked.
                using var header = new WaveFileReader(filePath);
                return header.TotalTime.TotalSeconds;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException or ArgumentException) { }
        if (Path.GetExtension(filePath).ToLowerInvariant() is ".flac" or ".fla")
            try
            {
                using var input = File.OpenRead(filePath);
                byte[] header = new byte[4]; input.ReadExactly(header);
                if (!header.AsSpan().SequenceEqual("fLaC"u8)) return stream.TotalTime.TotalSeconds;
                bool last = false;
                while (!last && input.Position + 4 <= input.Length)
                {
                    input.ReadExactly(header);
                    last = (header[0] & 128) != 0;
                    int type = header[0] & 127, length = (header[1] << 16) | (header[2] << 8) | header[3];
                    if (length > input.Length - input.Position) break;
                    if (type == 0 && length >= 34)
                    {
                        byte[] info = new byte[34]; input.ReadExactly(info);
                        ulong format = BinaryPrimitives.ReadUInt64BigEndian(info.AsSpan(10));
                        int rate = (int)(format >> 44);
                        long samples = (long)(format & 0xFFFFFFFFF);
                        if (rate > 0 && samples > 0) return samples / (double)rate;
                        break;
                    }
                    input.Seek(length, SeekOrigin.Current);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException or ArgumentException) { }
        return stream.TotalTime.TotalSeconds;
    }

    internal static (IDisposable reader, ISampleProvider samples, WaveFormat format) Open(string filePath, CancellationToken ct = default)
    {
        if (DecodedCopyScope.Reopen(filePath) is { } copy)
            return (copy, new WaveToSampleProvider(copy), copy.WaveFormat);
        if (TrueHdAudio.TryOpen(filePath, out var trueHd, ct) && trueHd != null)
            return (trueHd, new Pcm24BitToSampleProvider(trueHd), trueHd.WaveFormat);
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        // AudioFileReader can reject extensible PCM after opening the file, even for mono
        // and stereo, leaving a handle until finalization. Keep the original speaker mask.
        if (ext is ".wav" or ".wave" or ".bwf" or ".rf64")
        {
            if (StreamedWaveReader.TryOpen(filePath, out var streamed) && streamed != null)
            {
                try { return (streamed, streamed.ToSampleProvider(), streamed.SourceFormat); }
                catch { streamed.Dispose(); throw; }
            }
            WaveFileReader? wave = null;
            try
            {
                wave = new WaveFileReader(filePath);
                var sourceFormat = wave.WaveFormat;
                if (sourceFormat.BitsPerSample == 16 && (sourceFormat.Channels > 2
                    || (sourceFormat.Encoding == WaveFormatEncoding.Extensible && sourceFormat.Channels is 1 or 2
                        && sourceFormat.BlockAlign == sourceFormat.Channels * sizeof(short))))
                {
                    bool pcmSubtype = sourceFormat.Encoding == WaveFormatEncoding.Pcm
                        || sourceFormat.Encoding == WaveFormatEncoding.Extensible
                        && (sourceFormat is WaveFormatExtensible extensible && extensible.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_PCM
                            || sourceFormat is WaveFormatExtraData { ExtraSize: >= 22 } extra
                            && new Guid(extra.ExtraData.AsSpan(6, 16)) == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_PCM);
                    if (pcmSubtype)
                    {
                        var pcm = new WaveFormat(sourceFormat.SampleRate, 16, sourceFormat.Channels);
                        var samples = new RawSourceWaveStream(wave, pcm).ToSampleProvider();
                        var owner = wave;
                        wave = null;
                        return (owner, samples, sourceFormat);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { /* Other readers below can handle unsupported WAV encodings. */ }
            finally { wave?.Dispose(); }
        }
        // Every block below declares its reader OUTSIDE the try and disposes it on failure.
        // The wrapper constructors (Pcm16BitToSampleProvider / SampleChannel) throw on
        // unsupported bit depths, and when they did the reader that had already been
        // constructed was left undisposed — holding the file handle for the process lifetime.
        // AudioDecoderFactory.TryOpen has always done this correctly; this copy had drifted.
        // ── Opus files: use OpusFileReader (Concentus) ──
        if (ext is ".opus")
        {
            ProgressivePlaybackStream? streaming = null;
            try
            {
                streaming = new ProgressivePlaybackStream(new PlaybackOpusDecoder(filePath, ct), ct);
                return (streaming, new WaveToSampleProvider(streaming), streaming.WaveFormat);
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException && ex is not AudioDecodeLimitException)
            {
                streaming?.Dispose();
            }
            OpusFileReader? opus = null;
            try
            {
                opus = new OpusFileReader(filePath, ct);
                ISampleProvider opusSample = opus.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat ? (ISampleProvider)new WaveToSampleProvider(opus) : new Pcm16BitToSampleProvider(opus);
                return (opus, opusSample, opus.WaveFormat);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not AudioDecodeLimitException)
            {
                opus?.Dispose();
            }
        }

        // ── OGG Vorbis files ──
        if (ext is ".ogg")
        {
            VorbisWaveReader? vorbis = null;
            try
            {
                vorbis = AudioDecoderFactory.OpenVorbis(filePath);
                return (vorbis, vorbis, vorbis.WaveFormat);
            }
            catch
            {
                vorbis?.Dispose();
            }
        }

        // ── DSD files ──
        if (ext is ".dsf" or ".dff" or ".dsd")
        {
            DsdToPcmReader? dsd = null;
            try
            {
                dsd = new DsdToPcmReader(filePath);
                ISampleProvider dsdSample = dsd.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat ? (ISampleProvider)new WaveToSampleProvider(dsd) : new Pcm16BitToSampleProvider(dsd);
                return (dsd, dsdSample, dsd.WaveFormat);
            }
            catch
            {
                dsd?.Dispose();
            }
        }

        // ── FLAC: the managed streaming decoder, on every OS ──
        // Its seeks are sample-exact. Media Foundation's land seconds off target, which made the
        // seeking spectral pass measure different audio on Windows than on Linux/macOS. Streams it
        // declines (above 24-bit, no fixed block size) still fall through to MF and FlacFileReader.
        if (ext is ".flac" or ".fla")
        {
            ProgressivePlaybackStream? streaming = null;
            try
            {
                streaming = new ProgressivePlaybackStream(new PlaybackFlacDecoder(filePath, ct, conceal: true), ct);
                return (streaming, new WaveToSampleProvider(streaming), streaming.WaveFormat);
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or InvalidDataException)
            {
                streaming?.Dispose();
            }
        }

#if !CROSS_PLATFORM
        // TTA (True Audio) — MediaFoundation has a TTA codec on Win10+
        if (ext is ".tta")
        {
            MediaFoundationReader? tta = null;
            try
            {
                tta = new MediaFoundationReader(filePath);
                var ttaSample = new SampleChannel(tta, false);
                return (tta, ttaSample, ttaSample.WaveFormat);
            }
            catch
            {
                tta?.Dispose();
            }
        }

        // MPC (Musepack) — MediaFoundationReader may work if codec is installed
        if (ext is ".mpc" or ".mp+")
        {
            MediaFoundationReader? mpc = null;
            try
            {
                mpc = new MediaFoundationReader(filePath);
                var mpcSample = new SampleChannel(mpc, false);
                return (mpc, mpcSample, mpcSample.WaveFormat);
            }
            catch
            {
                mpc?.Dispose(); /* MPC codec likely not installed — TagLib# metadata still available */
            }
        }

#endif
        // AudioFileReader handles: MP3, WAV, AIFF, WMA, FLAC (via MediaFoundation on Win10+)
        {
            AudioFileReader? afr = null;
            try
            {
                afr = new AudioFileReader(filePath);
                return (afr, afr, afr.WaveFormat);
            }
            catch
            {
                afr?.Dispose(); /* fall through to MediaFoundation */
            }
        }

        // Managed MPEG decoder (NLayer) — pure managed, works on every OS. This is what makes
        // MP3/MP2 analysis work on Linux/macOS, where AudioFileReader has no frame decompressor.
        // On Windows AudioFileReader already succeeds above, so this never runs there (no change).
        if (ext is ".mp3" or ".mp2")
        {
            NLayerMp3SampleProvider? mp3 = null;
            try
            {
                mp3 = new NLayerMp3SampleProvider(filePath);
                return (mp3, mp3, mp3.WaveFormat);
            }
            catch
            {
                mp3?.Dispose();
            }
        }

#if !CROSS_PLATFORM
        // MediaFoundationReader with float output
        MediaFoundationReader? mfr = null;
        try
        {
            mfr = new MediaFoundationReader(filePath);
            if (mfr.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat)
            {
                var sp = (ISampleProvider)new WaveToSampleProvider(mfr);
                return (mfr, sp, mfr.WaveFormat);
            }

            // Try SampleChannel which handles many PCM bit-depths internally
            try
            {
                var sc = new SampleChannel(mfr, false);
                return (mfr, sc, sc.WaveFormat);
            }
            catch
            { /* try explicit conversion */
            }

            // Explicit conversion to 16-bit PCM. The conversion stream owns an ACM handle, so it
            // is returned as the disposable (it closes mfr underneath) rather than mfr itself —
            // returning mfr left the ACM handle open for the process lifetime.
            WaveFormatConversionStream? conv = null;
            try
            {
                conv = new WaveFormatConversionStream(new WaveFormat(mfr.WaveFormat.SampleRate, 16, mfr.WaveFormat.Channels), mfr);
                var sp16 = new Pcm16BitToSampleProvider(conv);
                return (conv, sp16, mfr.WaveFormat);
            }
            catch
            {
                conv?.Dispose();
                throw;
            }
        }
        catch
        {
            mfr?.Dispose(); /* fall through */
        }

        // MediaFoundationReader with forced PCM output (helps some FLAC/AAC files)
        try
        {
            var settings = new MediaFoundationReader.MediaFoundationReaderSettings
            {
                RequestFloatOutput = false
            };
            var mfr2 = new MediaFoundationReader(filePath, settings);
            try
            {
                var sc2 = new SampleChannel(mfr2, false);
                return (mfr2, sc2, sc2.WaveFormat);
            }
            catch
            {
                mfr2.Dispose();
                throw;
            }
        }
        catch
        { /* fall through to managed FLAC */
        }

#endif
        // Managed FLAC decoder (handles hi-res and files MediaFoundation can't decode)
        if (ext is ".flac" or ".fla")
        {
            FlacFileReader? flac = null;
            try
            {
                flac = new FlacFileReader(filePath, ct);
                var flacSample = new SampleChannel(flac, false);
                return (flac, flacSample, flacSample.WaveFormat);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not AudioDecodeLimitException)
            {
                flac?.Dispose();
            }
        }

        // WaveFileReader for raw WAV/RF64/BWF (including 24-bit → 16-bit conversion)
        if (ext is ".wav" or ".wave" or ".bwf" or ".rf64")
        {
            WaveFileReader? wav = null;
            IDisposable? converter = null;
            try
            {
                wav = new WaveFileReader(filePath);
                if (wav.WaveFormat.BitsPerSample == 24 || wav.WaveFormat.BitsPerSample == 32)
                {
                    var floatProvider = new Wave32To16Stream(wav);
                    converter = floatProvider;
                    var sample = new SampleChannel(floatProvider, false);
                    return (floatProvider, sample, sample.WaveFormat);
                }
                else
                {
                    var pcm = WaveFormatConversionStream.CreatePcmStream(wav);
                    converter = pcm;
                    var sample = new SampleChannel(pcm, false);
                    return (pcm, sample, sample.WaveFormat);
                }
            }
            catch
            {
                converter?.Dispose();
                wav?.Dispose();
            }
        }

        // ── OptimFROG, through the user's own installation ──
        if (OptimFrog.IsOptimFrogExtension(Path.GetExtension(filePath)) && OptimFrog.TryOpen(filePath, out var optimFrog, ct) && optimFrog != null)
            return (DecodedCopyScope.Keep(filePath, optimFrog), new WaveToSampleProvider(optimFrog), optimFrog.WaveFormat);

        // ── ffmpeg, last resort for everything else ──
        // Deliberately after every managed and Media Foundation decoder: formats that already
        // decode in-process keep doing so, and no process is spawned for them. This is the only
        // decoder for AAC/M4A, ALAC and WMA on Linux/macOS, and the only one anywhere for APE,
        // WavPack, TAK, Musepack and Speex. Silently absent when ffmpeg isn't installed.
        if (FfmpegDecoder.TryOpen(filePath, out var ffmpeg, ct) && ffmpeg != null)
        {
            // WaveToSampleProvider, not WaveFormatConversionStream: that one is ACM-backed and
            // therefore Windows-only. ffmpeg already gave us IEEE float, so no conversion is needed.
            return (DecodedCopyScope.Keep(filePath, ffmpeg), new WaveToSampleProvider(ffmpeg), ffmpeg.WaveFormat);
        }

        throw new InvalidOperationException($"Cannot open audio file: {Path.GetFileName(filePath)}");
    }
}
