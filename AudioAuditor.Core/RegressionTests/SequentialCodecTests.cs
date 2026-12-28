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
    [Theory]
    [InlineData(88200, 1)]
    [InlineData(96000, 2)]
    [InlineData(192000, 2)]
    public void ExtensiblePcm16ReturnsExactSamplesAndReleasesTheFile(int rate, int channels)
    {
        string path = Path.Combine(Path.GetTempPath(), $"sample-{Guid.NewGuid():N}.wav");
        short[] samples = [short.MinValue, -2300, -1, 0, 1, short.MaxValue];
        int size = samples.Length * sizeof(short);
        try
        {
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write("RIFF"u8);
                writer.Write(60 + size);
                writer.Write("WAVEfmt "u8);
                writer.Write(40);
                writer.Write((ushort)WaveFormatEncoding.Extensible);
                writer.Write((short)channels);
                writer.Write(rate);
                writer.Write(rate * channels * sizeof(short));
                writer.Write((short)(channels * sizeof(short)));
                writer.Write((short)16);
                writer.Write((short)22);
                writer.Write((short)16);
                writer.Write(channels == 1 ? 4 : 3);
                writer.Write(NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_PCM.ToByteArray());
                writer.Write("data"u8);
                writer.Write(size);
                foreach (short sample in samples) writer.Write(sample);
            }
            var (reader, provider, format) = AudioAnalyzer.OpenAudioFile(path);
            using (reader)
            {
                Assert.Equal(rate, format.SampleRate);
                Assert.Equal(channels, format.Channels);
                var decoded = new float[samples.Length];
                Assert.Equal(samples.Length, provider.Read(decoded, 0, decoded.Length));
                Assert.Equal(samples.Select(value => value / 32768f), decoded);
                Assert.Equal(0, provider.Read(decoded, 0, decoded.Length));
            }
            using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(16, 96000, 20648, 21, true)]
    [InlineData(16, 88200, 20648, 21, true)]
    [InlineData(16, 48000, 20648, 21, false)]
    [InlineData(24, 96000, 20648, 21, false)]
    [InlineData(16, 96000, 20648, 25, false)]
    [InlineData(16, 96000, 20648, 5, false)]
    [InlineData(16, 96000, 21350, 21, false)]
    [InlineData(16, 96000, 19999, 21, false)]
    public void QuietReviewIsLimitedToWeakHighRateCutoffs(int bits, int rate, int cutoff, double drop, bool eligible)
        => Assert.Equal(eligible, AudioAnalyzer.CanReviewQuietEdge(bits, rate, cutoff, drop));

    [SequentialValidation("AUDIOAUDITOR_SEQUENTIAL_CODEC_CHECK")]
    public void QuietSixteenBitConversionRequiresReviewOnlyWithPersistentEdge()
    {
        string directory = Directory.CreateTempSubdirectory("aa-quiet-").FullName;
        try
        {
            string ffmpeg = AudioConversionService.FindFfmpeg() ?? throw new FileNotFoundException("FFmpeg is required.");
            string source = Path.Combine(directory, "Sample.wav");
            string encoded = Path.Combine(directory, "Sample.mp3");
            Run(ffmpeg, "-f", "lavfi", "-i", "anoisesrc=color=pink:amplitude=0.45:r=44100:d=18:seed=71", "-ac", "2", "-c:a", "pcm_f32le", source);
            Run(ffmpeg, "-i", source, "-c:a", "libmp3lame", "-b:a", "320k", encoded);
            foreach (bool dither in new[] { false, true })
            {
                string high = Path.Combine(directory, $"High-{dither}.flac");
                string low = Path.Combine(directory, $"Low-{dither}.flac");
                string gain = dither ? "volume=-34dB" : "volume=-42dB";
                Run(ffmpeg, "-i", encoded, "-af", gain, "-ar", "96000", "-sample_fmt", "s32", "-bits_per_raw_sample", "24", high);
                Run(ffmpeg, "-i", high, "-af", "aresample=osf=s16:dither_method=" + (dither ? "triangular" : "none"), "-sample_fmt", "s16", low);
                var basic = new AnalysisSettingsSnapshot();
                Assert.Equal(AudioStatus.Fake, AudioAnalyzer.AnalyzeFile(high, basic).Status);
                foreach (bool details in new[] { false, true })
                {
                    var result = AudioAnalyzer.AnalyzeFile(low, basic with { EnableClippingDetection = details, EnableBitDepthAnalysis = details });
                    Assert.Equal(AudioStatus.Unknown, result.Status);
                    Assert.Equal("lossless.quiet-edge", result.QualityEvidence?.RuleId);
                    Assert.InRange(result.CutoffDropDb, 15, 24.999);
                    Assert.True(result.QualityEvidence!.Measurements["edgeWindows"] >= 90);
                }
                var allowed = AudioAnalyzer.AnalyzeFile(low, basic with { FrequencyCutoffAllowEnabled = true, FrequencyCutoffAllowHz = 19000 });
                Assert.Equal("cutoff.allowance", allowed.QualityEvidence?.RuleId);
                string clean = Path.Combine(directory, $"Control-{dither}.flac");
                Run(ffmpeg, "-i", source, "-af", gain, "-ar", "96000", "-sample_fmt", "s16", clean);
                Assert.Equal(AudioStatus.Valid, AudioAnalyzer.AnalyzeFile(clean, basic).Status);
            }
            // An intentional low-pass can also leave a deep wall in the averaged spectrum.
            // Its slower transition does not sustain the narrow-band contrast across windows.
            string filtered = Path.Combine(directory, "Filtered.wav");
            Run(ffmpeg, "-f", "lavfi", "-i",
                "anoisesrc=color=pink:amplitude=0.45:r=96000:d=10:seed=3571 [a]; sinc=r=96000:lp=19800:att=110 [b];[a][b]afir=dry=1:wet=1",
                "-af", "volume=-33dB,aresample=osf=s16:dither_method=none", "-sample_fmt", "s16", filtered);
            var control = AudioAnalyzer.AnalyzeFile(filtered, new AnalysisSettingsSnapshot());
            Assert.True(control.Resolution?.SpectralWallDropDb >= 25);
            Assert.Equal(AudioStatus.Valid, control.Status);
        }
        finally { Directory.Delete(directory, true); }
    }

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
                        if (bits == 16)
                        {
                            using var direct = new FlacWindowStream(encoded, default);
                            byte[] window = new byte[4096 * direct.WaveFormat.BlockAlign];
                            long frame = -1;
                            foreach (long at in SampleWindowCollector.SpectralPositions(direct.Length / direct.WaveFormat.BlockAlign))
                            {
                                if (at > frame) direct.Position = at * direct.WaveFormat.BlockAlign;
                                int offset = checked((int)direct.Position);
                                int read = direct.Read(window, 0, window.Length);
                                Assert.Equal(Math.Min(window.Length, expected.Length - offset), read);
                                Assert.True(window.AsSpan(0, read).SequenceEqual(expected.AsSpan(offset, read)));
                                frame = direct.Position / direct.WaveFormat.BlockAlign;
                            }
                            direct.Position = direct.Length - direct.WaveFormat.BlockAlign;
                            Assert.Equal(direct.WaveFormat.BlockAlign, direct.Read(window, 0, window.Length));
                            Assert.Equal(0, direct.Read(window, 0, window.Length));
                        }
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
            VerifyUnknownLengthAndFallbacks(directory);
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

    private static void VerifyUnknownLengthAndFallbacks(string directory)
    {
        string path = Path.Combine(directory, "44100-1-16.wav.flac");
        byte[] unknown = File.ReadAllBytes(path);
        // An encoder writing to a pipe can leave the STREAMINFO sample count at zero.
        unknown[21] &= 0xf0;
        Array.Clear(unknown, 22, 4);
        string uncounted = Path.Combine(directory, "unknown.flac");
        File.WriteAllBytes(uncounted, unknown);
        using (var source = SequentialAnalysisSource.TryOpen(uncounted, default, out string reason))
        {
            Assert.NotNull(source);
            Assert.Equal("", reason);
            byte[] expected = File.ReadAllBytes(path + ".pcm");
            Assert.Equal(expected.LongLength / sizeof(float), source.TotalFrames);
            Assert.Equal(expected, Read(source));
        }
        // With no intact audio frame, the decoder cannot infer the length.
        string damaged = Path.Combine(directory, "no-frames.flac");
        int end = 4;
        while (true)
        {
            bool last = (unknown[end] & 0x80) != 0;
            end += 4 + (unknown[end + 1] << 16) + (unknown[end + 2] << 8) + unknown[end + 3];
            if (last) break;
        }
        File.WriteAllBytes(damaged, unknown[..end]);
        using (var source = SequentialAnalysisSource.TryOpen(damaged, default, out string reason))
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
