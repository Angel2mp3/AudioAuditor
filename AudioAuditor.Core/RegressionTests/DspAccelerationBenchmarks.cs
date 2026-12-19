using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

internal sealed class DspAccelerationBenchmarkAttribute : FactAttribute
{
    public DspAccelerationBenchmarkAttribute()
    {
        if (Environment.GetEnvironmentVariable("AUDIOAUDITOR_DSP_ACCELERATION_BENCHMARK") != "1")
            Skip = "Set AUDIOAUDITOR_DSP_ACCELERATION_BENCHMARK=1 to compare scalar and SIMD kernels.";
    }
}

public sealed class DspAccelerationBenchmarks
{
    [DspAccelerationBenchmark]
    public void CompareCpuKernels()
    {
        string output = Environment.GetEnvironmentVariable("AUDIOAUDITOR_DSP_ACCELERATION_OUTPUT")
            ?? Path.Combine(Path.GetTempPath(), "audioauditor-dsp-acceleration.json");
        var measurements = new List<object>();
        var source = Enumerable.Range(0, 1024).Select(i => Math.Sin(i * .13)).ToArray();
        var real = new double[1024]; var imaginary = new double[1024]; var magnitudes = new double[512];
        var onset = Enumerable.Range(0, 3440).Select(i => Math.Sin(i * .317) + Math.Cos(i * .13)).ToArray();
        var buffer = Enumerable.Range(0, 8192).Select(i => (float)Math.Sin(i * .713)).ToArray();
        var workloads = new (string Name, Action Run)[]
        {
            ("bpm-fft-2000", () => { for (int i = 0; i < 2000; i++) { source.CopyTo(real, 0); Array.Clear(imaginary); AudioAnalyzer.BpmFft(real, imaginary); } }),
            ("bpm-magnitude-20000", () => { for (int i = 0; i < 20000; i++) AudioAnalyzer.BpmMagnitudes(real, imaginary, magnitudes); }),
            ("bpm-correlation-20-sections", () => { double sum = 0; for (int i = 0; i < 20; i++) for (int lag = 42; lag < 260; lag++) sum += AudioAnalyzer.BpmCorrelation(onset, lag); GC.KeepAlive(sum); }),
            ("true-peak-524288-stereo-frames", () => { var contributor = AudioAnalyzer.CreateCpuTruePeak(2); for (int i = 0; i < 128; i++) contributor.ProcessBlock(buffer, [], 4096, 2); var info = new AudioFileInfo(); contributor.Complete(info); Assert.True(info.HasTruePeak); })
        };
        bool previous = AudioAnalyzer.ReferenceDsp.Value;
        try
        {
            foreach (var (name, action) in workloads)
            {
                AudioAnalyzer.ReferenceDsp.Value = true; action();
                AudioAnalyzer.ReferenceDsp.Value = false; action();
                for (int repeat = 0; repeat < 7; repeat++)
                    foreach (bool reference in repeat % 2 == 0 ? new[] { true, false } : new[] { false, true })
                    {
                        AudioAnalyzer.ReferenceDsp.Value = reference;
                        long allocated = GC.GetAllocatedBytesForCurrentThread(), started = Stopwatch.GetTimestamp();
                        action();
                        measurements.Add(new { name, reference, repeat, milliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                            allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocated });
                    }
            }
        }
        finally { AudioAnalyzer.ReferenceDsp.Value = previous; }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output, JsonSerializer.Serialize(new { vectorDoubleWidth = Vector<double>.Count, measurements }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(output);
    }
}
