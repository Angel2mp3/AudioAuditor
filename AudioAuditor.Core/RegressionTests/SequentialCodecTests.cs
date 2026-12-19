using System.Diagnostics;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using AudioQualityChecker.Services.Analysis;
using NAudio.Wave;

namespace AudioAuditor.Core.Tests;

internal sealed class SequentialValidationAttribute : FactAttribute
{
    public SequentialValidationAttribute(string variable)
    {
        if (Environment.GetEnvironmentVariable(variable) != "1") Skip = $"Set {variable}=1 to run this validation.";
    }
}

public sealed class SequentialCodecTests
{
    [SequentialValidation("AUDIOAUDITOR_SEQUENTIAL_CODEC_CHECK")]
    public void FlacPcmMatchesIndependentDecodingAndNativeMp3ReadsAcrossBoundaries()
    {
        string directory = Path.Combine(Path.GetTempPath(), "aa-sequential-codecs-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        string ffmpeg = AudioConversionService.FindFfmpeg() ?? throw new FileNotFoundException("FFmpeg is required for independent PCM verification.");
        try
        {
            foreach (var (rate, channels, bits) in new[] { (44100, 1, 16), (44100, 2, 16), (48000, 2, 24), (96000, 2, 24) })
            {
                string wave = Path.Combine(directory, $"{rate}-{channels}-{bits}.wav");
                using (var writer = new WaveFileWriter(wave, new WaveFormat(rate, bits, channels)))
                {
                    var buffer = new float[4096 * channels];
                    int frames = rate * 8 + 137;
                    for (int start = 0; start < frames; start += 4096)
                    {
                        int count = Math.Min(4096, frames - start);
                        for (int i = 0; i < count; i++)
                            for (int ch = 0; ch < channels; ch++)
                                buffer[i * channels + ch] = (float)(.7 * Math.Sin((start + i) * .731) * (ch == 0 ? 1 : -1));
                        writer.WriteSamples(buffer, 0, count * channels);
                    }
                }
                foreach (string extension in new[] { ".flac", ".mp3" })
                {
                    string encoded = wave + extension, pcm = encoded + ".pcm";
                    Run(ffmpeg, "-i", wave, "-c:a", extension == ".flac" ? "flac" : "libmp3lame", encoded);
                    byte[] expected;
                    if (extension == ".flac")
                    {
                        Run(ffmpeg, "-i", encoded, "-f", "f32le", "-acodec", "pcm_f32le", pcm);
                        expected = File.ReadAllBytes(pcm);
                    }
                    else
                    {
                        var (reader, samples, _) = AudioAnalyzer.OpenAudioFile(encoded);
                        using (reader) expected = Read(samples);
                    }
                    using var source = SequentialAnalysisSource.TryOpen(encoded, default, out string reason);
                    Assert.NotNull(source);
                    Assert.Equal("", reason);
                    Assert.Equal(expected, Read(source!));
                    if (extension == ".flac") Assert.Equal(expected.LongLength / (4 * channels), source!.TotalFrames);
                    else Assert.True(source!.TotalFrames > 0);
                    Console.WriteLine($"PCM verified: {rate} Hz, {channels} channels, {bits} bits, {extension}");
                }
            }
            VerifyFallbacks(directory);
        }
        finally { Directory.Delete(directory, true); }
    }

    private static byte[] Read(ISampleProvider source)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        int channels = source.WaveFormat.Channels;
        var buffer = new float[8192 * channels];
        int block = 0;
        while (true)
        {
            int count = new[] { 1, 17, 8191, 4096, 613 }[block++ % 5] * channels;
            int read = source.Read(buffer, 0, count);
            if (read == 0) break;
            for (int i = 0; i < read; i++) writer.Write(buffer[i]);
        }
        return stream.ToArray();
    }

    private static void VerifyFallbacks(string directory)
    {
        string path = Path.Combine(directory, "44100-1-16.wav.flac");
        byte[] unknown = File.ReadAllBytes(path);
        // STREAMINFO's 36-bit sample count is optional; zero requires the compatibility decoder.
        unknown[21] &= 0xf0;
        Array.Clear(unknown, 22, 4);
        string uncounted = Path.Combine(directory, "unknown.flac");
        File.WriteAllBytes(uncounted, unknown);
        using (var source = SequentialAnalysisSource.TryOpen(uncounted, default, out string reason))
        { Assert.Null(source); Assert.StartsWith("decoder-open:", reason); }
        string multi = Path.Combine(directory, "surround.wav");
        using (var writer = new WaveFileWriter(multi, new WaveFormat(48000, 16, 6))) writer.WriteSamples(new float[48000 * 6], 0, 48000 * 6);
        using (var source = SequentialAnalysisSource.TryOpen(multi, default, out string reason))
        { Assert.Null(source); Assert.Equal("unsupported-layout", reason); }
    }

    internal static void Run(string ffmpeg, params string[] args)
    {
        var start = new ProcessStartInfo(ffmpeg)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-y" }.Concat(args)) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60000)) { process.Kill(true); throw new TimeoutException("PCM fixture process timed out."); }
        Assert.True(process.ExitCode == 0, errors.GetAwaiter().GetResult());
    }
}
