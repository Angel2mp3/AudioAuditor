using AudioQualityChecker.Models;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System.Buffers;

namespace AudioQualityChecker.Services.Analysis;

internal static class BpmEstimator
{
    internal static BpmAnalysisResult Analyze(ISampleProvider source, double durationSeconds, CancellationToken cancellationToken)
    {
        try
        {
            // A session read also runs the full-file contributors and window collectors.
            using var timings = AudioAnalyzer.PhaseTotals.Start(source is SequentialAnalysisSession ? "bpm.sample-supply" : "bpm.decode",
                "bpm.resample", "bpm.fft-flux", "bpm.autocorrelation");
            ISampleProvider samples = timings == null ? source : new TimedSamples(source, timings);
            var format = source.WaveFormat;
            if (format.Channels is < 1 or > 8)
                return new(BpmDetectionStatus.Unavailable, Details: "Tempo analysis supports up to eight channels.");
            // Read through the provider: seeking its underlying stream can leave converter buffers stale.
            var discard = new float[4096 * format.Channels];
            long remaining = durationSeconds >= 30 ? (long)format.SampleRate * format.Channels * 10 : 0;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = samples.Read(discard, 0, (int)Math.Min(discard.Length, remaining));
                if (read == 0)
                    break;
                remaining -= read;
            }

            ISampleProvider input = format.SampleRate > 22050 ? new WdlResamplingSampleProvider(samples, 22050) : samples;
            int rate = input.WaveFormat.SampleRate, channels = input.WaveFormat.Channels;
            var estimates = new List<(double Bpm, double Strength, double? Alternate)>();
            int sectionFrames = rate * 20, sectionSamples = sectionFrames * channels;
            float[] buffer = ArrayPool<float>.Shared.Rent(sectionSamples);
            float[]? mono = null;
            try
            {
                mono = ArrayPool<float>.Shared.Rent(sectionFrames);
                for (int section = 0; section < 3; section++)
                {
                    int count = 0;
                    while (count < sectionSamples)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        long decodedBefore = timings?.Ticks(0) ?? 0;
                        long started = timings?.Timestamp() ?? 0;
                        int read = input.Read(buffer, count, Math.Min(4096 * channels, sectionSamples - count));
                        timings?.Add(1, started, timings.Ticks(0) - decodedBefore);
                        if (read == 0)
                            break;
                        count += read;
                    }

                    int frames = count / channels;
                    if (frames < rate * 4)
                        break;
                    double energy = 0;
                    for (int i = 0; i < frames * channels; i++)
                        energy += (double)buffer[i] * buffer[i];
                    double[]? combined = null;
                    for (int channel = 0; channel < channels; channel++)
                    {
                        for (int i = 0; i < frames; i++)
                            mono[i] = buffer[i * channels + channel];
                        double[] onset;
                        using (timings?.Measure(2))
                            onset = AudioAnalyzer.ComputeBpmSpectralFluxAtHop(mono.AsSpan(0, frames), rate, 128, cancellationToken);
                        if (combined == null)
                            combined = onset;
                        else
                            for (int i = 0; i < onset.Length; i++)
                                combined[i] = Math.Max(combined[i], onset[i]);
                    }

                    using (timings?.Measure(3))
                        if (Estimate(combined!, 128d / rate, Math.Sqrt(energy / (frames * channels)), cancellationToken) is { } estimate)
                            estimates.Add(estimate);
                    if (count < sectionSamples)
                        break;
                }
            }
            finally
            {
                if (mono != null)
                    ArrayPool<float>.Shared.Return(mono);
                ArrayPool<float>.Shared.Return(buffer);
            }

            if (estimates.Count == 0)
                return new(BpmDetectionStatus.Unavailable, Details: "No stable pulse was measurable in the analyzed audio.");
            var ordered = estimates.OrderBy(e => e.Bpm).ToArray();
            var selected = ordered[ordered.Length / 2];
            bool variable = ordered.Any(e => Math.Abs(e.Bpm - selected.Bpm) / selected.Bpm > .03);
            bool uncertain = variable || selected.Strength < .45 || selected.Alternate != null;
            return new(uncertain ? BpmDetectionStatus.Uncertain : BpmDetectionStatus.Estimated, Math.Round(selected.Bpm, 1), selected.Alternate is { } alternate ? Math.Round(alternate, 1) : null, variable ? "Tempo estimates differ between sections; the recording may change tempo." : uncertain ? "The rhythmic evidence is ambiguous; more than one tempo may be plausible." : "Estimated from spectral onsets in up to three sections (60 seconds total). Musical meter can remain ambiguous.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new(BpmDetectionStatus.Error, Details: "Tempo analysis could not complete: " + ex.Message);
        }
    }

    private static (double Bpm, double Strength, double? Alternate)? Estimate(double[] onset, double hop, double rms, CancellationToken token)
    {
        if (onset.Length < 100 || onset.Max() < Math.Max(1e-6, rms * 1024 * .001))
            return null;
        // Prefix sums keep the local threshold independent of iteration order.
        var prefix = new double[onset.Length + 1];
        for (int i = 0; i < onset.Length; i++)
            prefix[i + 1] = prefix[i] + onset[i];
        int radius = Math.Max(1, (int)(1 / hop));
        for (int i = 0; i < onset.Length; i++)
        {
            int lo = Math.Max(0, i - radius), hi = Math.Min(onset.Length, i + radius + 1);
            onset[i] = Math.Max(0, onset[i] - .5 * (prefix[hi] - prefix[lo]) / (hi - lo));
        }

        double mean = onset.Average();
        for (int i = 0; i < onset.Length; i++)
            onset[i] -= mean;
        int first = Math.Max(2, (int)Math.Floor(60d / 240 / hop)), last = Math.Min(onset.Length / 2, (int)Math.Ceiling(60d / 40 / hop));
        var correlation = new double[last + 2];
        for (int lag = first - 1; lag <= last + 1; lag++)
        {
            token.ThrowIfCancellationRequested();
            correlation[lag] = AudioAnalyzer.BpmCorrelation(onset, lag);
        }

        var peaks = Enumerable.Range(first, last - first + 1).Where(lag => correlation[lag] >= correlation[lag - 1] && correlation[lag] > correlation[lag + 1] && correlation[lag] > .2).ToArray();
        if (peaks.Length == 0)
            return null;
        int best = peaks.MaxBy(lag => correlation[lag]);
        // A repeated beat also correlates at longer periods. Prefer its supported fundamental.
        foreach (int lag in peaks.Order())
        {
            double ratio = (double)best / lag;
            if (ratio >= 1.8 && ratio <= 6.1 && Math.Abs(ratio - Math.Round(ratio)) < .06 && correlation[lag] >= correlation[best] * .9)
            {
                best = lag;
                break;
            }
        }

        double denominator = correlation[best - 1] - 2 * correlation[best] + correlation[best + 1];
        double offset = denominator < -1e-12 ? Math.Clamp(.5 * (correlation[best - 1] - correlation[best + 1]) / denominator, -.5, .5) : 0;
        double bpm = 60 / ((best + offset) * hop);
        if (bpm is < 39.5 or > 240.5)
            return null;
        bpm = Math.Clamp(bpm, 40, 240);
        int competitor = peaks.Where(lag => Math.Abs(lag - best) > 2 && lag < best * .8 && 60 / (lag * hop) <= 240.5 && correlation[lag] > correlation[best] * .8).OrderByDescending(lag => correlation[lag]).FirstOrDefault();
        if (competitor != 0)
        {
            double ratio = (double)best / competitor;
            // Conflicting non-metrical peaks can come from sustained-tone phase leakage, not beats.
            if (Math.Abs(ratio - Math.Round(ratio)) > .06 && Math.Abs(ratio - 1.5) > .05)
                return null;
        }

        return (bpm, correlation[best], competitor == 0 ? null : Math.Clamp(60 / (competitor * hop), 40, 240));
    }

    private sealed class TimedSamples(ISampleProvider source, AudioAnalyzer.PhaseTotals timings) : ISampleProvider
    {
        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            using var measurement = timings.Measure(0);
            return source.Read(buffer, offset, count);
        }
    }
}
