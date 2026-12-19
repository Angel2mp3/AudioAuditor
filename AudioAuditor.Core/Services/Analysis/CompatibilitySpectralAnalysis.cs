using AudioQualityChecker.Abstractions;
using AudioQualityChecker.Models;
using NAudio.Wave;
using static AudioQualityChecker.Services.AudioAnalyzer;

namespace AudioQualityChecker.Services.Analysis;

internal static class CompatibilitySpectralAnalysis
{
    internal static void Run(string filePath, AudioFileInfo info, IAnalysisSettings settings, CancellationToken ct, SharedAudioSource? shared = null, AudioLease? initial = null)
    {
        using var lease = initial ?? AudioLease.Open(filePath, shared, ct);
        WaitIfPaused(ct);
        IDisposable disposable = lease.Reader;
        ISampleProvider samples = lease.Samples;
        WaveFormat waveFormat = lease.Format;
        int sampleRate = waveFormat.SampleRate;
        int channels = waveFormat.Channels;
        if (info.SampleRate == 0)
            info.SampleRate = sampleRate;
        if (info.Channels == 0)
            info.Channels = channels;
        long totalFrames;
        if (disposable is AudioFileReader afr)
            totalFrames = afr.Length / afr.WaveFormat.BlockAlign;
#if !CROSS_PLATFORM
        else if (disposable is MediaFoundationReader mfr2)
            totalFrames = mfr2.Length / mfr2.WaveFormat.BlockAlign;
#endif
        else if (disposable is WaveStream ws && ws.Length > 0)
            totalFrames = ws.Length / ws.WaveFormat.BlockAlign;
        else
            totalFrames = (long)(info.DurationSeconds * sampleRate);
        // Unsupported tag readers can still yield a complete decoded stream.
        if (info.DurationSeconds <= 0 && totalFrames > 0)
        {
            var duration = TimeSpan.FromSeconds((double)totalFrames / sampleRate);
            info.DurationSeconds = duration.TotalSeconds;
            info.Duration = FormatDuration(duration);
        }

        int segmentCount = (int)Math.Min(AnalysisSegments, totalFrames / FftSize);
        if (segmentCount < 3)
        {
            info.EffectiveFrequency = 0;
            info.ActualBitrate = 0;
            info.Status = AudioStatus.Unknown;
            info.ErrorMessage = "File too short for analysis";
            return;
        }

        long safeStart = (long)(totalFrames * 0.05);
        long safeEnd = (long)(totalFrames * 0.95);
        long safeRange = safeEnd - safeStart - FftSize;
        if (safeRange < FftSize * 3)
        {
            safeStart = 0;
            safeRange = totalFrames - FftSize;
        }

        long stepFrames = safeRange / segmentCount;
        var accumulator = new SpectralWindowAccumulator(sampleRate, channels, settings);
        float[] readBuf = new float[FftSize * channels];
        WaveStream? seekableStream = disposable as WaveStream;
        float[]? skipBuf = seekableStream == null ? new float[4096 * channels] : null;
        long currentFrame = 0;
        if (seekableStream != null)
        {
            seekableStream.Position = safeStart * seekableStream.WaveFormat.BlockAlign;
            currentFrame = safeStart;
        }
        else
        {
            long toSkip = safeStart * channels;
            while (toSkip > 0)
            {
                WaitIfPaused(ct);
                int chunk = (int)Math.Min(toSkip, skipBuf!.Length);
                int got = samples.Read(skipBuf, 0, chunk);
                if (got <= 0)
                    break;
                toSkip -= got;
            }

            currentFrame = safeStart;
        }

        for (int seg = 0; seg < segmentCount; seg++)
        {
            WaitIfPaused(ct);
            long framePos = safeStart + seg * stepFrames;
            long framesToSkip = framePos - currentFrame;
            if (framesToSkip > 0)
            {
                if (seekableStream != null)
                {
                    seekableStream.Position = framePos * seekableStream.WaveFormat.BlockAlign;
                }
                else
                {
                    long samplesToSkip = framesToSkip * channels;
                    while (samplesToSkip > 0)
                    {
                        WaitIfPaused(ct);
                        int chunk = (int)Math.Min(samplesToSkip, skipBuf!.Length);
                        int got = samples.Read(skipBuf, 0, chunk);
                        if (got <= 0)
                            break;
                        samplesToSkip -= got;
                    }
                }

                currentFrame = framePos;
            }

            int read = samples.Read(readBuf, 0, readBuf.Length);
            currentFrame += FftSize;
            if (read < readBuf.Length)
                continue;
            accumulator.Process(readBuf);
        }

        accumulator.Complete(info);
        bool isLossless = IsLosslessFile(info);
        bool fullBand = isLossless && IsFullBandLossless(info.EffectiveFrequency, info.CutoffDropDb, sampleRate);
        // ── MDCT frame alignment ──
        // Deliberately gated to the files nothing else can judge: a lossless container that
        // PASSED the full-band gate. Those are exactly the ones where the cutoff check has no
        // evidence either way, and they are also the only ones worth paying a second of DSP for.
        if (settings.EnableMdctAlignmentCheck && isLossless && fullBand && info.EffectiveFrequency >= MdctGateCutoffHz && seekableStream != null)
        {
            try
            {
                RunMdctAlignmentCheck(info, samples, seekableStream, sampleRate, channels, totalFrames, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            // A failed measurement must leave the file exactly as the spectral pass judged it.
            // MdctPeakRatio stays 0, which every consumer already reads as "did not run".
            catch
            {
            }
        }
    }
}
