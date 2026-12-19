using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using System.Reflection;
using NAudio.Wave;
using Xunit.Abstractions;

namespace AudioAuditor.Core.Tests;

public sealed class BpmAccuracyTests(ITestOutputHelper output)
{
    internal static string WritePulse(double bpm, int rate = 44100, bool opposite = false, double seconds = 22)
        => WriteSignal(t =>
        {
            double phase = t % (60 / bpm);
            return phase < .08 ? .75 * Math.Exp(-phase * 65) * Math.Sin(2 * Math.PI * 100 * phase) : 0;
        }, rate, opposite, seconds);

    internal static string WriteSignal(Func<double, double> signal, int rate = 44100, bool opposite = false, double seconds = 22)
        => WriteChannelSignal((time, channel) => channel == 1 && opposite ? -signal(time) : signal(time), rate, 2, seconds);

    internal static string WriteChannelSignal(Func<double, int, double> signal, int rate, int channels, double seconds = 22)
    {
        string path = Path.Combine(Path.GetTempPath(), "aa-tempo-" + Guid.NewGuid().ToString("N") + ".wav");
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(rate, channels));
        var block = new float[2048];
        int frame = 0;
        while (frame < rate * seconds)
        {
            int count = Math.Min(block.Length / channels, (int)(rate * seconds) - frame);
            for (int i = 0; i < count; i++)
            {
                double time = (frame + i) / (double)rate;
                for (int channel = 0; channel < channels; channel++) block[i * channels + channel] = (float)signal(time, channel);
            }
            writer.WriteSamples(block, 0, count * channels); frame += count;
        }
        return path;
    }

    [Theory]
    [InlineData(40, 44100, false)] [InlineData(240, 44100, false)]
    [InlineData(45, 44100, false)] [InlineData(60, 44100, false)] [InlineData(72, 44100, false)]
    [InlineData(90, 8000, false)] [InlineData(120, 44100, false)] [InlineData(150, 48000, false)]
    [InlineData(180, 96000, false)] [InlineData(210, 44100, false)] [InlineData(235, 44100, false)]
    [InlineData(120, 44100, true)]
    public void KnownPulseRetainsItsTempo(double bpm, int rate, bool opposite)
    {
        string path = WritePulse(bpm, rate, opposite);
        try
        {
            var result = BpmAnalysisService.Analyze(path, 22);
            int legacy = (int)typeof(AudioAnalyzer).GetMethod("DetectBpm", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, new object[] { path, CancellationToken.None })!;
            output.WriteLine($"Reference={bpm}; legacy={legacy}; detected={result.Bpm}; status={result.Status}");
            Assert.NotNull(result.Bpm);
            Assert.InRange(result.Bpm!.Value, bpm * .98, bpm * 1.02);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ShortAudioAndCancellationDoNotBecomeEstimates()
    {
        string path = WritePulse(120, seconds: 2);
        try
        {
            Assert.Null(BpmAnalysisService.Analyze(path, 2).Bpm);
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => BpmAnalysisService.Analyze(path, 2, cancelled.Token));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(0)] [InlineData(60)] [InlineData(110)] [InlineData(440)] [InlineData(1000)]
    public void SilenceAndSustainedToneDoNotInventAPulse(double frequency)
    {
        string path = WriteSignal(t => frequency > 0 ? .5 * Math.Sin(2 * Math.PI * frequency * t) : 0);
        try
        {
            var result = BpmAnalysisService.Analyze(path, 22);
            Assert.True(result.Bpm == null, result.ToString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TaggedValueIsRetainedWhenTheAudioDisagrees()
    {
        string path = WritePulse(120);
        try
        {
            using (var tag = TagLib.File.Create(path)) { tag.Tag.BeatsPerMinute = 90; tag.Save(); }
            var settings = new AnalysisSettingsSnapshot { EnableBpmDetection = true };
            var result = AudioAnalyzer.AnalyzeFile(path, settings);
            Assert.Equal(90, result.ReportedBpm);
            Assert.Equal(90, result.Bpm);
            Assert.InRange(result.DetectedBpm!.Value, 117.6, 122.4);
            Assert.Contains("differs", result.BpmDetails);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DifferentSectionsExposeChangingTempo()
    {
        string path = WriteSignal(t =>
        {
            double bpm = t < 30 ? 90 : 150;
            double phase = (t < 30 ? t : t - 30) % (60 / bpm);
            return phase < .08 ? .75 * Math.Exp(-phase * 65) * Math.Sin(2 * Math.PI * 100 * phase) : 0;
        }, seconds: 52);
        try { Assert.Equal(BpmDetectionStatus.Uncertain, BpmAnalysisService.Analyze(path, 52).Status); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(1)] [InlineData(6)] [InlineData(8)]
    public void ChannelCountAndOpposingChannelsDoNotChangeTempo(int channels)
    {
        string path = WriteChannelSignal((time, channel) =>
        {
            if (channel > 1) return 0;
            double phase = time % .5;
            double pulse = phase < .08 ? .75 * Math.Exp(-phase * 65) * Math.Sin(2 * Math.PI * 100 * phase) : 0;
            return channel == 1 ? -pulse : pulse;
        }, 48000, channels);
        try { Assert.InRange(BpmAnalysisService.Analyze(path, 22).Bpm!.Value, 117.6, 122.4); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(75)] [InlineData(110)] [InlineData(165)]
    public void MusicalPatternWithSubdivisionsRetainsAnHonestTempo(double bpm)
    {
        string path = WriteSignal(time =>
        {
            double phase = time % (60 / bpm);
            double hatPhase = time % (30 / bpm);
            double kick = phase < .08 ? .75 * Math.Exp(-phase * 65) * Math.Sin(2 * Math.PI * 100 * phase) : 0;
            double hat = hatPhase < .035 ? .035 * Math.Exp(-hatPhase * 100) * Math.Sin(2 * Math.PI * 5000 * hatPhase) : 0;
            return kick + hat + .03 * Math.Sin(2 * Math.PI * 330 * time);
        });
        try
        {
            var result = BpmAnalysisService.Analyze(path, 22);
            bool matches = result.Bpm is { } detected && Math.Abs(detected - bpm) <= bpm * .02;
            bool ambiguousMatch = result.Status == BpmDetectionStatus.Uncertain && result.AlternateBpm is { } alternate && Math.Abs(alternate - bpm) <= bpm * .03;
            Assert.True(matches || ambiguousMatch, result.ToString());
        }
        finally { File.Delete(path); }
    }
}
