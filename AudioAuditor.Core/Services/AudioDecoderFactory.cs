using System;
using System.IO;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NAudio.Vorbis;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Unified audio decoder factory. Eliminates copy-pasted fallback chains
    /// across Play(), Crossfade, and Gapless paths.
    /// </summary>
    public readonly struct DecoderResult
    {
        public AudioFileReader? Reader { get; init; }
        public MediaFoundationReader? MfReader { get; init; }
        public WaveStream? WaveStreamReader { get; init; }
        public SampleChannel? SampleChannel { get; init; }
        public IDisposable? ExtraDisposable { get; init; }
        public IDisposable? ExtraDisposable2 { get; init; }

        /// <summary>
        /// The sample provider to feed into the audio pipeline.
        /// </summary>
        public ISampleProvider? Source => (ISampleProvider?)Reader ?? SampleChannel;

        /// <summary>
        /// Releases every decoder this result owns. Several fields deliberately alias the same
        /// object (opus/vorbis/dsd/flac are stored as both ExtraDisposable and WaveStreamReader),
        /// so distinct instances are tracked by reference to avoid double-dispose. Conversely,
        /// some paths own genuinely separate objects — step 7 holds an MfReader *and* a
        /// WaveFormatConversionStream (an ACM handle), step 10 a WaveFileReader *and* its
        /// converter — so disposing only the first non-null field leaks the rest.
        /// Wrappers are released before the streams they wrap.
        /// </summary>
        public void Dispose()
        {
            // Wrappers first, then the streams they wrap.
            var owned = new IDisposable?[] { ExtraDisposable2, ExtraDisposable, WaveStreamReader, MfReader, Reader };
            for (int i = 0; i < owned.Length; i++)
            {
                var item = owned[i];
                if (item is null) continue;

                bool alreadyReleased = false;
                for (int j = 0; j < i; j++)
                    if (ReferenceEquals(owned[j], item)) { alreadyReleased = true; break; }
                if (alreadyReleased) continue;

                try { item.Dispose(); } catch { }
            }
        }
    }

    public static class AudioDecoderFactory
    {
        /// <summary>
        /// <c>new VorbisWaveReader(path)</c> leaves its file handle open when it rejects a non-Ogg
        /// file, and the handle then lives until a GC finalizes it. Every file that falls through
        /// the decoder chain passes the Vorbis step, so that stray handle blocked renames and
        /// deletes of the very file the user just tried to play. Owning the stream closes it.
        /// </summary>
        internal static VorbisWaveReader OpenVorbis(string filePath)
        {
            var file = File.OpenRead(filePath);
            try { return new VorbisWaveReader(file, closeOnDispose: true); }
            catch { file.Dispose(); throw; }
        }

        internal static bool TryOpenMediaFoundation(Func<WaveStream> open, Func<WaveStream, WaveStream>? convert,
            Func<WaveStream, SampleChannel> wrap, out DecoderResult result)
        {
            WaveStream? reader = null, converted = null;
            try
            {
                reader = open();
                converted = convert?.Invoke(reader);
                result = new DecoderResult
                {
                    MfReader = reader as MediaFoundationReader,
                    WaveStreamReader = reader is MediaFoundationReader ? null : reader,
                    SampleChannel = wrap(converted ?? reader),
                    ExtraDisposable2 = converted,
                };
                return true;
            }
            catch
            {
                // The conversion stream owns its input once construction succeeds.
                try { (converted ?? reader)?.Dispose(); } catch { }
                result = default;
                return false;
            }
        }

        public static bool TryOpenForPlayback(string filePath, out DecoderResult result,
            System.Threading.CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            if (CueVirtualTracks.TryGetRange(filePath, out string cueAudio, out var cueStart, out var cueEnd))
                return TryOpenCueTrack(cueAudio, cueStart, cueEnd, out result, cancellation);
            string extension = Path.GetExtension(filePath).ToLowerInvariant();
            // Keep a baseline switch for paired local measurements and compatibility diagnosis.
            if (Environment.GetEnvironmentVariable("AUDIOAUDITOR_LEGACY_PLAYBACK_DECODERS") != "1" && extension is ".flac" or ".fla" or ".opus")
            {
                ProgressivePlaybackStream? stream = null;
                try
                {
                    IPlaybackPcmDecoder decoder = extension is ".flac" or ".fla"
                        ? new PlaybackFlacDecoder(filePath, cancellation) : new PlaybackOpusDecoder(filePath, cancellation);
                    stream = new ProgressivePlaybackStream(decoder, cancellation);
                    result = new DecoderResult { WaveStreamReader = stream, ExtraDisposable = stream, SampleChannel = new SampleChannel(stream, true) };
                    return true;
                }
                catch (OperationCanceledException) { stream?.Dispose(); throw; }
                catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException)
                {
                    stream?.Dispose();
                    LocalCrashLogger.WriteRecoverable(RecoverableOperation.ProgressivePlaybackFallback, ex);
                }
            }
            cancellation.ThrowIfCancellationRequested();
            bool opened = TryOpen(filePath, out result, cancellation);
            if (cancellation.IsCancellationRequested) { result.Dispose(); cancellation.ThrowIfCancellationRequested(); }
            return opened;
        }

        private static bool TryOpenCueTrack(string audioPath, TimeSpan start, TimeSpan end, out DecoderResult result,
            System.Threading.CancellationToken cancellation)
        {
            result = default;
            if (!TryOpenForPlayback(audioPath, out var album, cancellation)) return false;
            try
            {
                var track = new CueTrackStream(album, start, end, cancellation);
                result = new DecoderResult { WaveStreamReader = track, ExtraDisposable = track, SampleChannel = new SampleChannel(track, true) };
                return true;
            }
            catch
            {
                album.Dispose();
                throw;
            }
        }

        public static bool TryOpen(string filePath, out DecoderResult result)
            => TryOpen(filePath, out result, TrueHdAudio.PlaybackCancellation);

        public static bool TryOpen(string filePath, out DecoderResult result, System.Threading.CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            result = default;
            if (TrueHdAudio.TryOpen(filePath, out var trueHd, cancellation, playback: true) && trueHd != null)
            {
                try
                {
                result = new DecoderResult
                {
                    SampleChannel = trueHd.WaveFormat.Channels > 2
                        ? new SampleChannel(new SampleToWaveProvider(new TrueHdStereoSampleProvider(new Pcm24BitToSampleProvider(trueHd), trueHd.Report.ChannelLabels)))
                        : new SampleChannel(trueHd, true),
                    WaveStreamReader = trueHd,
                    ExtraDisposable = trueHd
                };
                return true;
                }
                catch { trueHd.Dispose(); throw; }
            }
            string ext = Path.GetExtension(filePath).ToLowerInvariant();

            // 1. Opus files — dedicated Concentus decoder
            if (ext == ".opus")
            {
                OpusFileReader? opus = null;
                try
                {
                    opus = new OpusFileReader(filePath, cancellation);
                    result = new DecoderResult
                    {
                        SampleChannel = new SampleChannel(opus, true),
                        ExtraDisposable = opus,
                        WaveStreamReader = opus
                    };
                    return true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not AudioDecodeLimitException)
                {
                    opus?.Dispose();
                }
            }

            // 2. Ogg Vorbis
            if (ext == ".ogg")
            {
                VorbisWaveReader? vorbis = null;
                try
                {
                    vorbis = OpenVorbis(filePath);
                    result = new DecoderResult
                    {
                        SampleChannel = new SampleChannel(vorbis, true),
                        ExtraDisposable = vorbis,
                        WaveStreamReader = vorbis
                    };
                    return true;
                }
                catch
                {
                    vorbis?.Dispose();
                }
            }

            // 3. DSD (.dsf, .dff)
            if (ext is ".dsf" or ".dff")
            {
                DsdToPcmReader? dsd = null;
                try
                {
                    dsd = new DsdToPcmReader(filePath);
                    result = new DecoderResult
                    {
                        SampleChannel = new SampleChannel(dsd, true),
                        ExtraDisposable = dsd,
                        WaveStreamReader = dsd
                    };
                    return true;
                }
                catch
                {
                    dsd?.Dispose();
                }
            }

            // 3b. FLAC — use the managed decoder FIRST. AudioFileReader (step 4) decodes FLAC via
            //     MediaFoundation, which over-runs the real end (encoder padding / length mismatch):
            //     playback keeps going past the true end and the track only advances late. The
            //     managed FlacFileReader fully decodes the file, so its length is exact and Read()
            //     returns 0 at the true end → clean stop and immediate next-track advance.
            if (ext is ".flac" or ".fla")
            {
                FlacFileReader? flac = null;
                try
                {
                    flac = new FlacFileReader(filePath, cancellation);
                    result = new DecoderResult
                    {
                        SampleChannel = new SampleChannel(flac, true),
                        ExtraDisposable = flac,
                        WaveStreamReader = flac
                    };
                    return true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not AudioDecodeLimitException)
                {
                    flac?.Dispose(); // fall through to AudioFileReader / MediaFoundation
                }
            }

            // AudioFileReader needs a Windows MPEG decompressor. Use the same managed codec
            // as analysis on other platforms, with a seekable playback buffer.
            // On Windows it also takes over the few files whose length Windows can only guess:
            // variable bitrate without a length header, where tracks stopped early or never advanced.
            if (ext is ".mp3" or ".mp2" && (!OperatingSystem.IsWindows() || MpegStreamInfo.Read(filePath, cancellation) != null))
            {
                ProgressivePlaybackStream? mpeg = null;
                try
                {
                    mpeg = new ProgressivePlaybackStream(new PlaybackMpegDecoder(filePath), cancellation);
                    result = new DecoderResult { WaveStreamReader = mpeg, SampleChannel = new SampleChannel(mpeg, true) };
                    return true;
                }
                catch (OperationCanceledException) { mpeg?.Dispose(); throw; }
                catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or ArgumentException)
                {
                    mpeg?.Dispose();
                    cancellation.ThrowIfCancellationRequested();
                }
            }

            // A WAV written to a pipe has no stored length; the readers below would show hours.
            if (ext is ".wav" or ".wave" or ".bwf" && StreamedWaveReader.TryOpen(filePath, out var streamed) && streamed != null)
            {
                try
                {
                    result = new DecoderResult { WaveStreamReader = streamed, ExtraDisposable = streamed, SampleChannel = new SampleChannel(streamed, true) };
                    return true;
                }
                catch { streamed.Dispose(); }
            }

            // 4. AudioFileReader (MP3, WAV, AIFF, WMA, FLAC, etc.)
            try
            {
                var reader = new AudioFileReader(filePath);
                result = new DecoderResult { Reader = reader };
                return true;
            }
            catch { }

            // 5. MediaFoundationReader with forced PCM output
            static SampleChannel WrapMediaFoundation(WaveStream reader) => new(reader, true);
            if (TryOpenMediaFoundation(() => new MediaFoundationReader(filePath,
                    new MediaFoundationReader.MediaFoundationReaderSettings { RequestFloatOutput = false }),
                null, WrapMediaFoundation, out result)) return true;

            // 6. Standard MediaFoundationReader (float output)
            if (TryOpenMediaFoundation(() => new MediaFoundationReader(filePath),
                null, WrapMediaFoundation, out result)) return true;

            // 7. MediaFoundationReader with explicit 16-bit PCM conversion
            if (TryOpenMediaFoundation(() => new MediaFoundationReader(filePath), static reader =>
                new WaveFormatConversionStream(new WaveFormat(reader.WaveFormat.SampleRate, 16, reader.WaveFormat.Channels), reader),
                WrapMediaFoundation, out result)) return true;

            // 8. Managed FLAC decoder (hi-res / files MF can't decode)
            if (ext is ".flac" or ".fla")
            {
                FlacFileReader? flac = null;
                try
                {
                    flac = new FlacFileReader(filePath, cancellation);
                    result = new DecoderResult
                    {
                        SampleChannel = new SampleChannel(flac, true),
                        ExtraDisposable = flac,
                        WaveStreamReader = flac
                    };
                    return true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not AudioDecodeLimitException)
                {
                    flac?.Dispose();
                }
            }

            // 9. VorbisWaveReader fallback for any Ogg-based format
            {
                VorbisWaveReader? vorbis = null;
                try
                {
                    vorbis = OpenVorbis(filePath);
                    result = new DecoderResult
                    {
                        SampleChannel = new SampleChannel(vorbis, true),
                        ExtraDisposable = vorbis,
                        WaveStreamReader = vorbis
                    };
                    return true;
                }
                catch
                {
                    vorbis?.Dispose();
                }
            }

            // 10. WaveFileReader for raw WAV/RF64/BWF (including 24-bit)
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
                        result = new DecoderResult
                        {
                            SampleChannel = new SampleChannel(floatProvider, true),
                            ExtraDisposable = wav,
                            WaveStreamReader = wav,
                            ExtraDisposable2 = floatProvider
                        };
                    }
                    else
                    {
                        var pcm = WaveFormatConversionStream.CreatePcmStream(wav);
                        converter = pcm;
                        result = new DecoderResult
                        {
                            SampleChannel = new SampleChannel(pcm, true),
                            ExtraDisposable = wav,
                            WaveStreamReader = wav,
                            ExtraDisposable2 = pcm
                        };
                    }
                    return true;
                }
                catch
                {
                    converter?.Dispose();
                    wav?.Dispose();
                }
            }

            // 11. Opus decoder as last resort for any unrecognized file
            {
                OpusFileReader? opus = null;
                try
                {
                    opus = new OpusFileReader(filePath, cancellation);
                    result = new DecoderResult
                    {
                        SampleChannel = new SampleChannel(opus, true),
                        ExtraDisposable = opus,
                        WaveStreamReader = opus
                    };
                    return true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not AudioDecodeLimitException)
                {
                    opus?.Dispose();
                }
            }

            // 12. Managed FLAC as absolute last resort (may be FLAC with wrong extension)
            {
                FlacFileReader? flac = null;
                try
                {
                    flac = new FlacFileReader(filePath, cancellation);
                    result = new DecoderResult
                    {
                        SampleChannel = new SampleChannel(flac, true),
                        ExtraDisposable = flac,
                        WaveStreamReader = flac
                    };
                    return true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not AudioDecodeLimitException)
                {
                    flac?.Dispose();
                }
            }

            // 12b. OptimFROG through the user's own installation (never bundled).
            if (OptimFrog.IsOptimFrogExtension(ext))
            {
                FfmpegWaveStream? optimFrog = null;
                try
                {
                    if (OptimFrog.TryOpen(filePath, out optimFrog, cancellation) && optimFrog != null)
                    {
                        result = new DecoderResult { WaveStreamReader = optimFrog, ExtraDisposable = optimFrog, SampleChannel = new SampleChannel(optimFrog, true) };
                        return true;
                    }
                }
                catch (OperationCanceledException) { optimFrog?.Dispose(); throw; }
            }

            // 13. FFmpeg, streamed from a child process. Last on purpose: every format that opens
            //     above keeps its in-process decoder, and this only adds formats nothing else plays
            //     (IAMF, xHE-AAC without the Windows decoder, APE, WavPack, TAK, DTS, ...).
            {
                ProgressivePlaybackStream? stream = null;
                try
                {
                    if (FfmpegPlaybackDecoder.TryCreate(filePath, cancellation) is { } ffmpeg)
                    {
                        stream = new ProgressivePlaybackStream(ffmpeg, cancellation);
                        result = new DecoderResult { WaveStreamReader = stream, ExtraDisposable = stream, SampleChannel = new SampleChannel(stream, true) };
                        return true;
                    }
                }
                catch (OperationCanceledException) { stream?.Dispose(); throw; }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Text.Json.JsonException
                    or System.ComponentModel.Win32Exception or FormatException)
                {
                    stream?.Dispose();
                }
            }

            result = default;
            return false;
        }
    }
}
