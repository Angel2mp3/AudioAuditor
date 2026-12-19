using System.Text.Json;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using AudioQualityChecker.Services.Analysis;
using NAudio.Wave;

namespace AudioAuditor.Core.Tests;

public sealed class SequentialAnalysisTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "aa-sequential-" + Guid.NewGuid());
    private readonly bool? _previous = SequentialFileAnalysis.Enabled.Value;
    internal static AnalysisSettingsSnapshot AllChecks => new()
    {
        EnableBpmDetection = true, EnableSilenceDetection = true, EnableDynamicRange = true,
        EnableTruePeak = true, EnableLufs = true, EnableClippingDetection = true, EnableFakeStereoDetection = true
    };

    public SequentialAnalysisTests() => Directory.CreateDirectory(_directory);
    public void Dispose()
    {
        SequentialFileAnalysis.Enabled.Value = _previous;
        SequentialFileAnalysis.Diagnostic.Value = null;
        Directory.Delete(_directory, true);
    }

    [Fact]
    public void SpectralPositionsRetainTheEstablishedWindowSchedule()
    {
        Assert.Equal(new long[] { 0, 2730, 5460 }, SampleWindowCollector.SpectralPositions(12288));
        Assert.Equal(new long[] { 0, 3072, 6144, 9216 }, SampleWindowCollector.SpectralPositions(16385));
        Assert.Empty(SampleWindowCollector.SpectralPositions(12287));
        var longTrack = SampleWindowCollector.SpectralPositions(8_000_000);
        Assert.Equal(100, longTrack.Length);
        Assert.Equal(400_000, longTrack[0]);
        Assert.Equal(400_000 + 99 * 71959L, longTrack[^1]);
    }

    [Fact]
    public void OpposingChannelsKeepTheSameSpectrumAndClippingEvidence()
    {
        var same = new SpectralWindowAccumulator(48000, 2, AllChecks);
        var opposite = new SpectralWindowAccumulator(48000, 2, AllChecks);
        var random = new Random(731);
        for (int window = 0; window < 5; window++)
        {
            float[] first = new float[8192], second = new float[8192];
            for (int i = 0; i < 4096; i++)
            {
                float value = i % 137 == 0 ? 1 : (float)(random.NextDouble() - .5);
                first[i * 2] = first[i * 2 + 1] = second[i * 2] = value;
                second[i * 2 + 1] = -value;
            }
            same.Process(first);
            opposite.Process(second);
        }
        var expected = new AudioFileInfo { Extension = ".wav" };
        var actual = new AudioFileInfo { Extension = ".wav" };
        same.Complete(expected);
        opposite.Complete(actual);
        Assert.True(actual.EffectiveFrequency > 18000);
        Assert.Equal(expected.EffectiveFrequency, actual.EffectiveFrequency);
        Assert.Equal(expected.CutoffDropDb, actual.CutoffDropDb);
        Assert.Equal(expected.ClippingSamples, actual.ClippingSamples);
        Assert.Equal(1, expected.StereoCorrelation);
        Assert.Equal(-1, actual.StereoCorrelation);
    }

    [Theory]
    [InlineData(12288, 1)] [InlineData(16385, 2)] [InlineData(409600, 2)] [InlineData(1480136, 2)]
    public void WindowsContainTheExactAbsoluteSamplesIncludingOverlaps(long frames, int channels)
    {
        long[] starts = SampleWindowCollector.SpectralPositions(frames);
        int index = 0;
        var collector = new SampleWindowCollector(starts, 4096, channels, buffer =>
        {
            for (int i = 0; i < buffer.Length; i++) Assert.Equal((float)(starts[index] * channels + i), buffer[i]);
            index++;
        });
        long position = 0;
        int block = 0;
        while (position < frames)
        {
            int take = (int)Math.Min(new[] { 1, 17, 4096, 613 }[block++ % 4], frames - position);
            var buffer = Enumerable.Range(0, take * channels).Select(i => (float)(position * channels + i)).ToArray();
            collector.Process(buffer, take);
            position += take;
        }
        Assert.True(collector.Complete);
        Assert.Equal(starts.Length, index);
    }

    [Theory]
    [InlineData(1, false)] [InlineData(2, false)] [InlineData(2, true)]
    public void PartialReadsPreserveFramesAndDisposeTheOwnerOnce(int channels, bool drain)
    {
        var source = new PartialSource(channels, 20003 * channels);
        var samples = new List<float>();
        var contributor = new CaptureContributor(samples);
        var empty = new SampleWindowCollector([], 4096, channels, _ => throw new Exception());
        using (var session = new SequentialAnalysisSession(source, source, 20003, [contributor], empty, empty,
            true, token => token.ThrowIfCancellationRequested(), default))
        {
            var buffer = new float[17 * channels];
            Assert.Equal(buffer.Length, session.Read(buffer, 0, buffer.Length));
            Assert.Equal(Enumerable.Range(0, buffer.Length).Select(i => i / 100000f), buffer);
            if (!drain)
                while (session.Read(buffer, 0, buffer.Length) > 0) { }
            session.Finish(new AudioFileInfo());
            Assert.Equal(20003, session.FramesRead);
        }
        Assert.Equal(Enumerable.Range(0, 20003 * channels).Select(i => i / 100000f), samples);
        Assert.Equal(1, source.Disposals);
    }

    [Fact]
    public void EmptyWindowCollectorUsesNoSampleStorage()
    {
        var collector = new SampleWindowCollector([], 32768, 2, _ => throw new InvalidOperationException());
        Assert.True(collector.Complete);
        collector.Process([], int.MaxValue);
        Assert.True(collector.Complete);
        const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        Assert.Empty((float[])typeof(SampleWindowCollector).GetField("_ring", fields)!.GetValue(collector)!);
        Assert.Empty((float[])typeof(SampleWindowCollector).GetField("_window", fields)!.GetValue(collector)!);
    }

    [Theory]
    [InlineData(19999)] [InlineData(20001)]
    public void IncorrectLengthsDoNotCompleteContributors(int samples)
    {
        var source = new PartialSource(2, samples);
        var contributor = new CaptureContributor([]);
        var empty = new SampleWindowCollector([], 4096, 2, _ => { });
        using var session = new SequentialAnalysisSession(source, source, 10000, [contributor], empty, empty,
            false, token => token.ThrowIfCancellationRequested(), default);
        Assert.Throws<InvalidDataException>(() => session.Finish(new AudioFileInfo()));
        Assert.False(contributor.Completed);
    }

    [Theory]
    [InlineData(18000)] [InlineData(22000)]
    public void EstimatedMp3LengthsNeverLimitFullFileCoverage(int actualSamples)
    {
        var source = new PartialSource(2, actualSamples);
        var captured = new List<float>();
        var contributor = new CaptureContributor(captured);
        var empty = new SampleWindowCollector([], 4096, 2, _ => { });
        using var session = new SequentialAnalysisSession(source, source, 10000, [contributor], empty, empty,
            false, token => token.ThrowIfCancellationRequested(), default, exactLength: false);
        session.Finish(new AudioFileInfo());
        Assert.Equal(actualSamples / 2, session.FramesRead);
        Assert.Equal(actualSamples, captured.Count);
        Assert.True(contributor.Completed);
    }

    [Fact]
    public void EstimatedLengthsStillRequireEverySelectedWindow()
    {
        var source = new PartialSource(2, 18000);
        var contributor = new CaptureContributor([]);
        var spectral = new SampleWindowCollector([8000], 4096, 2, _ => { });
        var empty = new SampleWindowCollector([], 4096, 2, _ => { });
        using var session = new SequentialAnalysisSession(source, source, 14000, [contributor], spectral, empty,
            false, token => token.ThrowIfCancellationRequested(), default, exactLength: false);
        Assert.Throws<InvalidDataException>(() => session.Finish(new AudioFileInfo()));
        Assert.False(contributor.Completed);
    }

    [Fact]
    public async Task PauseAndCancellationStopBeforeDecodingAndStillReleaseTheOwner()
    {
        var source = new PartialSource(2, 20000);
        using var cancelled = new CancellationTokenSource();
        using var paused = new ManualResetEventSlim();
        var empty = new SampleWindowCollector([], 4096, 2, _ => { });
        using (var session = new SequentialAnalysisSession(source, source, 10000, [], empty, empty,
            false, token => paused.Wait(token), cancelled.Token))
        {
            var task = Task.Run(() => session.Read(new float[8192], 0, 8192));
            await Task.Delay(50);
            Assert.False(task.IsCompleted);
            Assert.Equal(0, source.Reads);
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await task);
        }
        Assert.Equal(1, source.Disposals);
    }

    [Fact]
    public async Task ResumingAPausedSessionContinuesFromTheSameSample()
    {
        var source = new PartialSource(2, 20000);
        using var paused = new ManualResetEventSlim();
        var captured = new List<float>();
        var empty = new SampleWindowCollector([], 4096, 2, _ => { });
        using (var session = new SequentialAnalysisSession(source, source, 10000, [new CaptureContributor(captured)],
            empty, empty, false, token => paused.Wait(token), default))
        {
            var task = Task.Run(() => session.Read(new float[8192], 0, 8192));
            await Task.Delay(50);
            Assert.False(task.IsCompleted);
            Assert.Equal(0, source.Reads);
            paused.Set();
            Assert.Equal(8192, await task);
            session.Finish(new AudioFileInfo());
        }
        Assert.Equal(Enumerable.Range(0, 20000).Select(i => i / 100000f), captured);
        Assert.Equal(1, source.Disposals);
    }

    [Theory]
    [InlineData(8000, 22)] [InlineData(44100, 30)] [InlineData(48000, 70.13)] [InlineData(96000, 22)]
    public void BpmSectionsResamplingAndTaggedDisagreementMatchTheIndependentPass(int rate, double seconds)
    {
        string path = BpmAccuracyTests.WritePulse(120, rate, opposite: true, seconds);
        try
        {
            using (var tag = TagLib.File.Create(path)) { tag.Tag.BeatsPerMinute = 90; tag.Save(); }
            var expected = BpmAnalysisService.Analyze(path, seconds);
            SequentialFileAnalysis.Enabled.Value = true;
            string? diagnostic = null;
            SequentialFileAnalysis.Diagnostic.Value = reason => diagnostic = reason;
            var actual = AudioAnalyzer.AnalyzeFile(path, AllChecks);
            Assert.Equal("sequential-complete", diagnostic);
            Assert.Equal(expected, actual.TempoAnalysis);
            Assert.Equal(90, actual.ReportedBpm);
            Assert.Equal(90, actual.Bpm);
            Assert.InRange(actual.DetectedBpm!.Value, 117.6, 122.4);
            Assert.False(actual.IsFakeStereo);
            Assert.Equal(-1, actual.StereoCorrelation);
            Assert.Equal(rate, actual.AnalysisSampleRate);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void EveryFullFileCheckIncludesTheTailBeyondThreeMinutes()
    {
        string path = BpmAccuracyTests.WriteChannelSignal((time, channel) =>
        {
            if (time < 1 || time >= 192 || time is >= 184 and < 186) return 0;
            double gain = time < 181 ? .005 : .9;
            return gain * Math.Sin(2 * Math.PI * 731 * time) * (channel == 0 ? 1 : -1);
        }, 8000, 2, 195);
        try
        {
            SequentialFileAnalysis.Enabled.Value = false;
            var expected = AudioAnalyzer.AnalyzeFile(path, AllChecks);
            SequentialFileAnalysis.Enabled.Value = true;
            var actual = AudioAnalyzer.AnalyzeFile(path, AllChecks);
            Assert.Equal(FullMeasurements(expected), FullMeasurements(actual));
            Assert.True(actual.HasDynamicRange && actual.HasTruePeak && actual.HasLufs);
            Assert.Equal(3000, actual.TrailingSilenceMs);
            Assert.Equal(1, actual.MidTrackSilenceGaps);
            Assert.InRange(actual.TruePeakDbTP, -2, 2);
            Assert.InRange(actual.IntegratedLufs, -8, 0);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void OptionalAiAnalysisRetainsItsOwnMeasurementsAfterSequentialDecoding()
    {
        string path = BpmAccuracyTests.WritePulse(120);
        try
        {
            var settings = AllChecks with { EnableExperimentalAi = true };
            SequentialFileAnalysis.Enabled.Value = false;
            var expected = AudioAnalyzer.AnalyzeFile(path, settings);
            SequentialFileAnalysis.Enabled.Value = true;
            var actual = AudioAnalyzer.AnalyzeFile(path, settings);
            Assert.Equal(expected.ExperimentalAiSuspicious, actual.ExperimentalAiSuspicious);
            Assert.Equal(expected.ExperimentalAiConfidence, actual.ExperimentalAiConfidence);
            Assert.Equal(expected.ExperimentalAiFlags, actual.ExperimentalAiFlags);
            Assert.Contains(actual.AiEvidenceReport.Evidence, e => e.DetectorId == "spectral-heuristics");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FailedSequentialMeasurementsAreDiscardedBeforeCompatibilityRetry()
    {
        string path = BpmAccuracyTests.WriteSignal(t => t > 5 ? double.NaN : .2 * Math.Sin(t * 731), seconds: 8);
        try
        {
            SequentialFileAnalysis.Enabled.Value = false;
            var expected = AudioAnalyzer.AnalyzeFile(path, AllChecks);
            SequentialFileAnalysis.Enabled.Value = true;
            string? reason = null;
            SequentialFileAnalysis.Diagnostic.Value = value => reason = value;
            var actual = AudioAnalyzer.AnalyzeFile(path, AllChecks);
            Assert.StartsWith("compatibility-retry:", reason);
            Assert.Equal(FullMeasurements(expected), FullMeasurements(actual));
            Assert.Equal(expected.TempoAnalysis, actual.TempoAnalysis);
            Assert.Equal(expected.Status, actual.Status);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(1, false, false, false, false)]
    [InlineData(1, true, false, false, false)]
    [InlineData(2, false, true, false, false)]
    [InlineData(2, false, false, true, false)]
    [InlineData(2, false, false, false, true)]
    public void EnabledCheckSemanticsArePreserved(int channels, bool silence, bool dr, bool peak, bool lufs)
    {
        string path = BpmAccuracyTests.WriteChannelSignal((t, _) => .4 * Math.Sin(t * 731), 8000, channels, 8);
        try
        {
            var settings = new AnalysisSettingsSnapshot
            {
                AlwaysFullAnalysis = true, EnableSilenceDetection = silence, EnableDynamicRange = dr,
                EnableTruePeak = peak, EnableLufs = lufs
            };
            SequentialFileAnalysis.Enabled.Value = false;
            var expected = AudioAnalyzer.AnalyzeFile(path, settings);
            SequentialFileAnalysis.Enabled.Value = true;
            var actual = AudioAnalyzer.AnalyzeFile(path, settings);
            Assert.Equal(FullMeasurements(expected), FullMeasurements(actual));
            Assert.Equal(peak, actual.HasTruePeak);
            Assert.Equal(lufs, actual.HasLufs);
            Assert.Equal(dr, actual.HasDynamicRange);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void CancellationDoesNotRetryAndCacheKeysSeparateExperimentalMeasurements()
    {
        SequentialFileAnalysis.Enabled.Value = false;
        string before = AllChecks.CacheFingerprint;
        SequentialFileAnalysis.Enabled.Value = true;
        Assert.NotEqual(before, AllChecks.CacheFingerprint);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        string? reason = null;
        SequentialFileAnalysis.Diagnostic.Value = value => reason = value;
        Assert.ThrowsAny<OperationCanceledException>(() => SequentialFileAnalysis.TryRun(
            new AudioFileInfo { FilePath = "unused.wav" }, AllChecks, cancelled.Token, out _));
        Assert.Null(reason);
    }

    [Theory]
    [InlineData("unsupported.ogg", "unsupported-format")]
    [InlineData("missing.flac", "decoder-open: FileNotFoundException")]
    public void UnsupportedSourcesExplainTheCompatibilityPath(string name, string expected)
    {
        using var source = SequentialAnalysisSource.TryOpen(Path.Combine(_directory, name), default, out string reason);
        Assert.Null(source);
        Assert.Equal(expected, reason);
    }

    internal static string FullMeasurements(AudioFileInfo info) => JsonSerializer.Serialize(new
    {
        info.LeadingSilenceMs, info.TrailingSilenceMs, info.MidTrackSilenceGaps, info.TotalMidSilenceMs,
        info.HasExcessiveSilence, info.DynamicRange, info.HasDynamicRange, info.TruePeakDbTP,
        info.HasTruePeak, info.IntegratedLufs, info.HasLufs
    }, new JsonSerializerOptions { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals });

    private sealed class PartialSource(int channels, int length) : ISampleProvider, IDisposable
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(8000, channels);
        private int _position;
        public int Reads, Disposals;
        public int Read(float[] buffer, int offset, int count)
        {
            int take = Math.Min(Math.Min(count, new[] { 1, 7, 8191, 613 }[Reads++ % 4]), length - _position);
            for (int i = 0; i < take; i++) buffer[offset + i] = (_position + i) / 100000f;
            _position += take;
            return take;
        }
        public void Dispose() => Disposals++;
    }

    private sealed class CaptureContributor(List<float> samples) : IFullFileAnalysisContributor
    {
        public bool Completed;
        public void ProcessBlock(float[] buffer, float[] maxAbs, int frames, int channels)
        {
            Assert.True(frames > 0);
            samples.AddRange(buffer.Take(frames * channels));
        }
        public void Complete(AudioFileInfo info) => Completed = true;
    }
}
