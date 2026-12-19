using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using AudioQualityChecker.Services.Analysis;
using NAudio.Wave;

namespace AudioAuditor.Core.Tests;

public sealed class SequentialAnalysisSoakTests
{
    [SequentialValidation("AUDIOAUDITOR_SEQUENTIAL_SOAK")]
    public async Task DecodeOneThousandAndTenThousandUniqueFixturePaths()
    {
        string directory = Path.Combine(Path.GetTempPath(), "aa-sequential-soak-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        bool? previous = SequentialFileAnalysis.Enabled.Value;
        var observations = new List<object>();
        try
        {
            string seed = Path.Combine(directory, "seed.wav");
            using (var writer = new WaveFileWriter(seed, new WaveFormat(44100, 16, 1)))
            {
                var samples = Enumerable.Range(0, 44100).Select(i => (float)(.5 * Math.Sin(i * .731))).ToArray();
                writer.WriteSamples(samples, 0, samples.Length);
            }
            string ffmpeg = AudioConversionService.FindFfmpeg() ?? throw new FileNotFoundException("FFmpeg is required to encode soak fixtures.");
            foreach (string extension in new[] { "flac", "mp3" })
                SequentialCodecTests.Run(ffmpeg, "-i", seed, "-c:a", extension == "flac" ? "flac" : "libmp3lame", Path.ChangeExtension(seed, extension));
            SequentialFileAnalysis.Enabled.Value = true;
            foreach (int count in new[] { 1000, 10000 })
            {
                string folder = Path.Combine(directory, count.ToString());
                Directory.CreateDirectory(folder);
                string[] paths = Enumerable.Range(0, count).Select(i => Path.Combine(folder, i + new[] { ".wav", ".flac", ".mp3" }[i % 3])).ToArray();
                foreach (string path in paths) File.Copy(Path.ChangeExtension(seed, Path.GetExtension(path)), path);
                var diagnostics = new ConcurrentDictionary<string, int>();
                SequentialFileAnalysis.Diagnostic.Value = reason => diagnostics.AddOrUpdate(reason, 1, (_, n) => n + 1);
                using var process = Process.GetCurrentProcess();
                long peak = 0;
                var memory = new ConcurrentQueue<object>();
                var clock = new Stopwatch();
                int completed = 0;
                using var timer = new Timer(_ =>
                {
                    process.Refresh();
                    long bytes = process.WorkingSet64;
                    Interlocked.Exchange(ref peak, Math.Max(Interlocked.Read(ref peak), bytes));
                    memory.Enqueue(new { completed = Volatile.Read(ref completed), ms = clock.Elapsed.TotalMilliseconds, bytes });
                }, null, 0, 200);
                var cpu = process.TotalProcessorTime;
                clock.Start();
                await Parallel.ForEachAsync(paths, new ParallelOptions { MaxDegreeOfParallelism = 11 }, (path, token) =>
                {
                    var row = AudioAnalyzer.AnalyzeFile(path, SequentialAnalysisTests.AllChecks, token);
                    Assert.True(row.AnalysisSampleRate == 44100 && row.HasTruePeak && row.HasLufs, row.ErrorMessage);
                    Interlocked.Increment(ref completed);
                    return ValueTask.CompletedTask;
                });
                timer.Change(Timeout.Infinite, Timeout.Infinite);
                await timer.DisposeAsync();
                clock.Stop();
                Assert.Equal(count, completed);
                Assert.Equal(count, diagnostics["sequential-complete"]);
                long beforeGc = process.WorkingSet64;
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); process.Refresh();
                observations.Add(new
                {
                    scope = "Short fixture scaling only: unique mono, 44.1 kHz paths encoded from one second of PCM, alternating WAV/FLAC/MP3; actual decoding; no scan cache",
                    count, workers = 11, milliseconds = clock.Elapsed.TotalMilliseconds,
                    cpuMilliseconds = (process.TotalProcessorTime - cpu).TotalMilliseconds,
                    peakWorkingSetBytes = peak, beforeGc, afterGc = process.WorkingSet64,
                    managedBytesAfterGc = GC.GetTotalMemory(false), diagnostics, memory
                });
                string output = Environment.GetEnvironmentVariable("AUDIOAUDITOR_SEQUENTIAL_SOAK_OUTPUT")
                    ?? Path.Combine(directory, "soak.json");
                File.WriteAllText(output, JsonSerializer.Serialize(observations, new JsonSerializerOptions { WriteIndented = true }));
                Console.WriteLine($"Decoded {count} unique fixtures in {clock.Elapsed.TotalSeconds:F2}s; peak {peak / 1048576} MiB");
            }
        }
        finally
        {
            SequentialFileAnalysis.Enabled.Value = previous;
            SequentialFileAnalysis.Diagnostic.Value = null;
            Directory.Delete(directory, true);
        }
    }
}
