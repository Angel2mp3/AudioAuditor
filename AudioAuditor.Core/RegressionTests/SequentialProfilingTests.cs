using System.Text.Json;
using System.Diagnostics;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using AudioQualityChecker.Services.Analysis;
using NAudio.Wave;

namespace AudioAuditor.Core.Tests;

public sealed class SequentialProfilingTests : IDisposable
{
    private readonly bool _detailed = AudioAnalyzer.DetailedPhaseProfiling.Value;
    private readonly bool? _sequential = SequentialFileAnalysis.Enabled.Value;
    private readonly Action<AudioAnalyzer.AnalysisPhaseSample>? _observer = AudioAnalyzer.PhaseObserver.Value;
    private readonly string _path = BpmAccuracyTests.WritePulse(120, seconds: 8);

    public void Dispose()
    {
        AudioAnalyzer.DetailedPhaseProfiling.Value = _detailed;
        AudioAnalyzer.PhaseObserver.Value = _observer;
        SequentialFileAnalysis.Enabled.Value = _sequential;
        File.Delete(_path);
    }

    [Fact]
    public void DetailedPhasesDoNotChangeMeasurementsOrCacheKeys()
    {
        SequentialFileAnalysis.Enabled.Value = true;
        AudioAnalyzer.DetailedPhaseProfiling.Value = false;
        var samples = new List<AudioAnalyzer.AnalysisPhaseSample>();
        AudioAnalyzer.PhaseObserver.Value = samples.Add;
        var settings = SequentialAnalysisTests.AllChecks;
        string key = settings.CacheFingerprint;
        var expected = AudioAnalyzer.AnalyzeFile(_path, settings);
        Assert.DoesNotContain(samples, s => s.Phase.StartsWith("sequential."));
        samples.Clear();
        AudioAnalyzer.DetailedPhaseProfiling.Value = true;
        var actual = AudioAnalyzer.AnalyzeFile(_path, settings);
        Assert.Equal(key, settings.CacheFingerprint);
        Assert.Equal(Measurements(expected), Measurements(actual));
        foreach (string phase in new[] { "decoder-open", "decode", "channel-maxima", "spectral", "spectral-complete",
            "dynamic-range", "silence", "true-peak", "lufs", "bpm.sample-supply", "bpm.resample", "bpm.fft-flux", "bpm.autocorrelation" })
            Assert.Single(samples, s => s.Phase == "sequential.completed." + phase);
        Assert.DoesNotContain(samples, s => s.Phase.Contains("bpm.decode"));
        Assert.All(samples, s => Assert.True(double.IsFinite(s.Milliseconds) && s.Milliseconds >= 0));
        Assert.Equal((Action<AudioAnalyzer.AnalysisPhaseSample>)samples.Add, AudioAnalyzer.PhaseObserver.Value);
    }

    [Fact]
    public void FailedAttemptPhasesAreSeparateFromCompatibilityRetry()
    {
        string path = BpmAccuracyTests.WriteSignal(t => t > 5 ? double.NaN : .2 * Math.Sin(t * 731), seconds: 8);
        try
        {
            AudioAnalyzer.DetailedPhaseProfiling.Value = true;
            var samples = new List<AudioAnalyzer.AnalysisPhaseSample>();
            AudioAnalyzer.PhaseObserver.Value = samples.Add;
            SequentialFileAnalysis.Enabled.Value = false;
            var expected = AudioAnalyzer.AnalyzeFile(path, SequentialAnalysisTests.AllChecks);
            samples.Clear();
            SequentialFileAnalysis.Enabled.Value = true;
            var actual = AudioAnalyzer.AnalyzeFile(path, SequentialAnalysisTests.AllChecks);
            Assert.Equal(Measurements(expected), Measurements(actual));
            Assert.Contains(samples, s => s.Phase == "sequential.failed.decode");
            Assert.Contains(samples, s => s.Phase == "full.decode");
            Assert.DoesNotContain(samples, s => s.Phase.StartsWith("sequential.completed."));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ThrowingObserverCannotFailAnalysis()
    {
        SequentialFileAnalysis.Enabled.Value = true;
        AudioAnalyzer.DetailedPhaseProfiling.Value = false;
        AudioAnalyzer.PhaseObserver.Value = null;
        var expected = AudioAnalyzer.AnalyzeFile(_path, SequentialAnalysisTests.AllChecks);
        AudioAnalyzer.DetailedPhaseProfiling.Value = true;
        AudioAnalyzer.PhaseObserver.Value = _ => throw new IOException("diagnostic observer");
        var actual = AudioAnalyzer.AnalyzeFile(_path, SequentialAnalysisTests.AllChecks);
        Assert.Equal(Measurements(expected), Measurements(actual));
    }

    [Fact]
    public async Task ConcurrentAttemptsKeepObserversAndOutcomesSeparate()
    {
        AudioAnalyzer.DetailedPhaseProfiling.Value = true;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int arrivals = 0;
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => Task.Run(async () =>
        {
            var samples = new List<AudioAnalyzer.AnalysisPhaseSample>();
            AudioAnalyzer.PhaseObserver.Value = samples.Add;
            using (var attempt = AudioAnalyzer.PhaseAttempt.Start())
            {
                if (Interlocked.Increment(ref arrivals) == 2) ready.TrySetResult();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
                attempt!.Outcome = i == 0 ? "completed" : "cancelled";
                using var timing = AudioAnalyzer.PhaseTotals.Start("decode");
                using var block = timing!.Measure(0);
            }
            Assert.Equal((Action<AudioAnalyzer.AnalysisPhaseSample>)samples.Add, AudioAnalyzer.PhaseObserver.Value);
            return Assert.Single(samples).Phase;
        })));
        Assert.Equal(new[] { "sequential.completed.decode", "sequential.cancelled.decode" }, results);
    }

    [Fact]
    public void ContributorCompletionIsIncludedAndCancellationReleasesTheReader()
    {
        AudioAnalyzer.DetailedPhaseProfiling.Value = true;
        var samples = new List<AudioAnalyzer.AnalysisPhaseSample>();
        AudioAnalyzer.PhaseObserver.Value = samples.Add;
        using var cancellation = new CancellationTokenSource();
        var source = new CountingSource(cancellation);
        var contributor = new CompletingContributor();
        var empty = new SampleWindowCollector([], 4096, 1, _ => { });
        using (var timings = AudioAnalyzer.PhaseTotals.Start("decode", "maxima", "spectral", "optimizer", "checkpoint", "copy", "validate", "complete", "true-peak"))
        using (var session = new SequentialAnalysisSession(source, source, 4096, [contributor], empty, empty,
            false, token => token.ThrowIfCancellationRequested(), cancellation.Token, timings: timings))
            session.Finish(new AudioFileInfo());
        Assert.True(contributor.Completed);
        Assert.True(Assert.Single(samples, s => s.Phase == "true-peak").Milliseconds
            >= contributor.CompletionTicks * 1000d / Stopwatch.Frequency);
        Assert.Equal(1, source.Disposals);
        samples.Clear();
        source = new CountingSource(cancellation) { CancelOnRead = true };
        using (var attempt = AudioAnalyzer.PhaseAttempt.Start())
        {
            attempt!.Outcome = "cancelled";
            using var timings = AudioAnalyzer.PhaseTotals.Start("decode", "maxima", "spectral", "optimizer", "checkpoint", "copy", "validate", "complete");
            using var session = new SequentialAnalysisSession(source, source, 4096, [], empty, empty,
                false, token => token.ThrowIfCancellationRequested(), cancellation.Token, timings: timings);
            Assert.ThrowsAny<OperationCanceledException>(() => session.Read(new float[4096], 0, 4096));
        }
        Assert.Equal(1, source.Disposals);
        Assert.Single(samples, s => s.Phase == "sequential.cancelled.decode");
        Assert.All(samples, s => Assert.StartsWith("sequential.cancelled.", s.Phase));
    }

    private static string Measurements(AudioFileInfo info) => JsonSerializer.Serialize(new
    {
        Full = SequentialAnalysisTests.FullMeasurements(info), info.TempoAnalysis, info.EffectiveFrequency,
        info.CutoffDropDb, info.ActualBitrate, info.ClippingSamples, info.ClippingPercentage,
        info.IsFakeStereo, info.StereoCorrelation, info.Status
    });

    private sealed class CompletingContributor : IFullFileAnalysisContributor
    {
        internal bool Completed;
        internal long CompletionTicks;
        public void ProcessBlock(float[] buffer, float[] maxAbs, int frames, int channels) { }
        public void Complete(AudioFileInfo info)
        {
            long started = Stopwatch.GetTimestamp();
            Thread.SpinWait(10000);
            Completed = true;
            CompletionTicks = Stopwatch.GetTimestamp() - started;
        }
    }

    private sealed class CountingSource(CancellationTokenSource cancellation) : ISampleProvider, IDisposable
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(8000, 1);
        internal bool CancelOnRead;
        internal int Disposals;
        private bool _read;
        public int Read(float[] buffer, int offset, int count)
        {
            if (CancelOnRead) cancellation.Cancel();
            if (_read) return 0;
            _read = true;
            Array.Clear(buffer, offset, count);
            return count;
        }
        public void Dispose() => Disposals++;
    }
}
