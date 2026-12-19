using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using AudioQualityChecker.Services;
using Xunit.Abstractions;

namespace AudioAuditor.Core.Tests;

internal sealed class TempoBenchmarkAttribute : FactAttribute
{
    public TempoBenchmarkAttribute()
    {
        if (Environment.GetEnvironmentVariable("AUDIOAUDITOR_BPM_BENCHMARK") != "1")
            Skip = "Set AUDIOAUDITOR_BPM_BENCHMARK=1 to measure the generated 60-second workload.";
    }
}

public sealed class BpmBenchmark(ITestOutputHelper output)
{
    [TempoBenchmark]
    public void MeasureGeneratedSixtySecondWorkload()
    {
        string path = BpmAccuracyTests.WritePulse(128, 48000, seconds: 70);
        try
        {
            var legacy = typeof(AudioAnalyzer).GetMethod("DetectBpm", BindingFlags.Static | BindingFlags.NonPublic)!
                .CreateDelegate<Func<string, CancellationToken, int>>();
            var operations = new Func<double>[] { () => legacy(path, CancellationToken.None), () => BpmAnalysisService.Analyze(path, 70).Bpm!.Value };
            foreach (var operation in operations) operation();
            var measurements = new[] { new List<(double Ms, long Bytes)>(), new List<(double Ms, long Bytes)>() };
            for (int pair = 0; pair < 3; pair++)
                foreach (int method in pair % 2 == 0 ? new[] { 0, 1 } : new[] { 1, 0 })
                {
                    var timer = Stopwatch.StartNew(); long before = GC.GetAllocatedBytesForCurrentThread();
                    double bpm = operations[method]();
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - before; timer.Stop();
                    Assert.InRange(bpm, 125, 131);
                    measurements[method].Add((timer.Elapsed.TotalMilliseconds, allocated));
                }
            var result = new
            {
                Workload = "60 analyzed seconds from a generated 70-second 48 kHz stereo float WAVE; one warmup and three alternating pairs",
                LegacyMedianMs = Math.Round(measurements[0].Select(m => m.Ms).Order().ElementAt(1), 2),
                CandidateMedianMs = Math.Round(measurements[1].Select(m => m.Ms).Order().ElementAt(1), 2),
                LegacyMedianAllocatedBytes = measurements[0].Select(m => m.Bytes).Order().ElementAt(1),
                CandidateMedianAllocatedBytes = measurements[1].Select(m => m.Bytes).Order().ElementAt(1)
            };
            string json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
            Directory.CreateDirectory(AppPaths.AppDataDirectory); File.WriteAllText(AppPaths.AppDataPath("bpm-benchmark.json"), json);
            output.WriteLine(json);
        }
        finally { File.Delete(path); }
    }
}
