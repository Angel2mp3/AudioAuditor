using AudioQualityChecker.Models;
using NAudio.Wave;

namespace AudioQualityChecker.Services.Analysis;

internal static class SequentialFileAnalysis
{
    internal static readonly AsyncLocal<bool?> Enabled = new();
    internal static bool IsEnabled => Enabled.Value ?? Environment.GetEnvironmentVariable("AUDIOAUDITOR_SEQUENTIAL_ANALYSIS") switch
    {
        null => true,
        "1" => true,
        _ => false
    };

    internal static readonly AsyncLocal<Action<string>?> Diagnostic = new();
    private static void Report(string reason)
    {
        try
        {
            Diagnostic.Value?.Invoke(reason);
        }
        catch
        { /* Diagnostics cannot affect a scan. */
        }
    }

    internal static bool TryRun(AudioFileInfo info, AnalysisSettingsSnapshot settings, CancellationToken token, out bool optimized)
        => TryRun(info, settings, token, out optimized, out _, out _, null);

    internal static bool TryRun(AudioFileInfo info, AnalysisSettingsSnapshot settings, CancellationToken token, out bool optimized,
        out bool mqaScanned, out MqaDetector.MqaResult? mqa, TagLib.File? tags)
    {
        mqaScanned = false;
        mqa = null;
        optimized = false;
        if (!IsEnabled)
            return false;
        token.ThrowIfCancellationRequested();
        if (!(settings.EnableAudioDefects || settings.AlwaysFullAnalysis || settings.EnableSilenceDetection || settings.EnableDynamicRange || settings.EnableTruePeak || settings.EnableLufs
            || (settings.Enable8DDetection && info.Channels == 2)
            || (settings.EnableBitDepthAnalysis && BitDepthContributor.Applies(info))))
        {
            Report("no-full-file-check");
            return false;
        }

        if (settings.EnableMdctAlignmentCheck)
        {
            Report("specialized-mdct-path");
            return false;
        }

        using var attempt = AudioAnalyzer.PhaseAttempt.Start();
        using var opening = AudioAnalyzer.PhaseTotals.Start("decoder-open");
        SequentialAnalysisSource? opened;
        string reason;
        try
        {
            using (opening?.Measure(0))
                opened = SequentialAnalysisSource.TryOpen(info.FilePath, token, out reason, noTrueHd: info.TrueHd == null);
        }
        catch (OperationCanceledException)
        {
            if (attempt != null) attempt.Outcome = "cancelled";
            throw;
        }
        using var source = opened;
        if (source == null)
        {
            Report(reason);
            return false;
        }

        long[] positions = SampleWindowCollector.SpectralPositions(source.TotalFrames);
        if (positions.Length == 0)
        {
            Report("short-recording");
            return false;
        }

        try
        {
            // Nothing is published until EOF, length checks and every contributor complete.
            var measured = new AudioFileInfo
            {
                FilePath = info.FilePath,
                ClippingNotChecked = true, SilenceNotChecked = true, FakeStereoNotChecked = true,
                TrueHdSelection = info.TrueHdSelection,
                Extension = info.Extension,
                FileSizeBytes = info.FileSizeBytes,
                DateModified = info.DateModified,
                SampleRate = info.SampleRate == 0 ? source.WaveFormat.SampleRate : info.SampleRate,
                Channels = info.Channels == 0 ? source.WaveFormat.Channels : info.Channels,
                BitsPerSample = info.BitsPerSample,
                DurationSeconds = info.DurationSeconds,
                Duration = info.Duration,
                ReportedBitrate = info.ReportedBitrate,
                IsAlac = info.IsAlac,
                ContainerCodec = info.ContainerCodec,
                ActualFormat = info.ActualFormat
            };
            if (measured.DurationSeconds <= 0)
            {
                measured.DurationSeconds = (double)source.TotalFrames / source.WaveFormat.SampleRate;
                measured.Duration = AudioAnalyzer.FormatDuration(TimeSpan.FromSeconds(measured.DurationSeconds));
            }

            int prefixRate = source.WaveFormat.SampleRate, prefixChannels = source.WaveFormat.Channels;
            if (settings.EnableMqaDetection && info.Extension == ".wav" && info.BitsPerSample == 24
                && prefixChannels == 2 && prefixRate is 44100 or 48000 && SameMqaReader(source.Owner)
                && AudioAnalyzer.IsMqaSampleScanEligible(info))
                source.CapturePrefix(prefixRate * 3 * prefixChannels);
            optimized = Measure(measured, source, source.Owner, source.WaveFormat, source.TotalFrames, source.ExactLength, positions,
                settings, attempt != null, token);
            if (source.Prefix is { } prefix)
            {
                try
                {
                    mqa = MqaDetector.DetectFromBuffer(info.FilePath, tags, prefix, source.Captured, token);
                    mqaScanned = true;
                }
                catch (OperationCanceledException) { throw; }
                catch { /* Retry through the independent sample reader. */ }
            }
            token.ThrowIfCancellationRequested();
            Publish(measured, info, settings.EnableBpmDetection);
            if (attempt != null) attempt.Outcome = "completed";
            Report("sequential-complete");
            return true;
        }
        catch (OperationCanceledException)
        {
            if (attempt != null) attempt.Outcome = "cancelled";
            throw;
        }
        catch (Exception ex)
        {
            if (attempt != null) attempt.Outcome = "failed";
            optimized = false;
            Report("compatibility-retry: " + ex.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// Runs every sample-based check over one stretch of decoded audio, a whole file or a CUE track,
    /// into <paramref name="measured"/>. Returns whether the optimizer pattern was found; throws when
    /// the audio ends before the scheduled windows were read.
    /// </summary>
    internal static bool Measure(AudioFileInfo measured, ISampleProvider samples, object reader, WaveFormat format, long totalFrames,
        bool exactLength, long[] positions, AnalysisSettingsSnapshot settings, bool timed, CancellationToken token)
    {
        int rate = format.SampleRate, channels = format.Channels;
        var accumulator = new SpectralWindowAccumulator(rate, channels, settings);
        var spectral = new SampleWindowCollector(positions, AudioAnalyzer.FftSize, channels, accumulator.Process);
        double[]? optimizerSpectrum = null;
        int optimizerFrames = AudioAnalyzer.FftSize * 4;
        bool collectOptimizer = !AudioAnalyzer.IsLosslessFile(measured) && totalFrames >= optimizerFrames;
        var optimizer = new SampleWindowCollector(collectOptimizer ? [(totalFrames - optimizerFrames) / 2] : [], optimizerFrames, channels, buffer => optimizerSpectrum = OptimizerAnalysis.ComputeOptimizerSpectrum(buffer, channels));
        var contributors = FullFileAnalysis.CreateContributors(measured, settings, rate, channels, token, reader, format);
        using var timings = !timed ? null : AudioAnalyzer.PhaseTotals.Start(new[] { "decode", "channel-maxima", "spectral", "optimizer", "checkpoint", "sample-copy", "sample-validation", "spectral-complete" }
            .Concat(contributors.Select(FullFileAnalysis.ContributorPhase)).ToArray());
        using (var session = new SequentialAnalysisSession(samples, NoOwner, totalFrames, contributors, spectral, optimizer, settings.EnableSilenceDetection, AudioAnalyzer.WaitIfPaused, token, exactLength, timings))
        {
            if (settings.EnableBpmDetection)
                measured.TempoAnalysis = BpmEstimator.Analyze(session, measured.DurationSeconds, token);
            session.Finish(measured);
        }

        using (timings?.Measure(7))
            accumulator.Complete(measured);
        return optimizerSpectrum != null && measured.EffectiveFrequency != 0
            && OptimizerAnalysis.CheckOptimizerArtifacts(optimizerSpectrum, rate, measured.EffectiveFrequency);
    }

    // The caller keeps the decoder: a file may hold more audio than the stretch being measured.
    private static readonly IDisposable NoOwner = new MemoryStream();

    private static bool SameMqaReader(IDisposable reader)
    {
#if CROSS_PLATFORM
        // The MQA fallback reopens through AnalysisDecoder after AudioFileReader declines the WAV.
        if (reader is FfmpegWaveStream) return true;
#endif
        return reader is NAudio.Wave.AudioFileReader;
    }

    internal static void Publish(AudioFileInfo measured, AudioFileInfo info, bool bpm)
    {
        info.SampleRate = measured.SampleRate;
        info.Channels = measured.Channels;
        info.DurationSeconds = measured.DurationSeconds;
        info.Duration = measured.Duration;
        info.EffectiveFrequency = measured.EffectiveFrequency;
        info.CutoffDropDb = measured.CutoffDropDb;
        info.QuietEdge = measured.QuietEdge;
        info.AnalysisSampleRate = measured.AnalysisSampleRate;
        info.ActualBitrate = measured.ActualBitrate;
        info.ReportedBitrate = measured.ReportedBitrate;
        info.EstimatedSourceBitrate = measured.EstimatedSourceBitrate;
        info.ClippingSamples = measured.ClippingSamples;
        info.ClippingPercentage = measured.ClippingPercentage;
        info.HasClipping = measured.HasClipping;
        info.MaxSampleLevel = measured.MaxSampleLevel;
        info.MaxSampleLevelDb = measured.MaxSampleLevelDb;
        info.HasScaledClipping = measured.HasScaledClipping;
        info.ScaledClippingPercentage = measured.ScaledClippingPercentage;
        info.StereoCorrelation = measured.StereoCorrelation;
        info.IsFakeStereo = measured.IsFakeStereo;
        info.ClippingNotChecked = measured.ClippingNotChecked;
        info.FakeStereoNotChecked = measured.FakeStereoNotChecked;
        info.SilenceNotChecked = measured.SilenceNotChecked;
        info.FakeStereoType = measured.FakeStereoType;
        info.LeadingSilenceMs = measured.LeadingSilenceMs;
        info.TrailingSilenceMs = measured.TrailingSilenceMs;
        info.MidTrackSilenceGaps = measured.MidTrackSilenceGaps;
        info.TotalMidSilenceMs = measured.TotalMidSilenceMs;
        info.HasExcessiveSilence = measured.HasExcessiveSilence;
        info.DynamicRange = measured.DynamicRange;
        info.HasDynamicRange = measured.HasDynamicRange;
        info.TruePeakDbTP = measured.TruePeakDbTP;
        info.HasTruePeak = measured.HasTruePeak;
        info.IntegratedLufs = measured.IntegratedLufs;
        info.HasLufs = measured.HasLufs;
        info.LoudnessRange = measured.LoudnessRange;
        info.HasLoudnessRange = measured.HasLoudnessRange;
        info.AudioDefects = measured.AudioDefects;
        info.Resolution = measured.Resolution;
        info.SpatialMotion = measured.SpatialMotion;
        if (bpm)
        {
            info.TempoAnalysis = measured.TempoAnalysis;
            if (info.Bpm <= 0 && info.DetectedBpm is { } detected)
                info.Bpm = (int)Math.Round(detected);
        }
    }
}
