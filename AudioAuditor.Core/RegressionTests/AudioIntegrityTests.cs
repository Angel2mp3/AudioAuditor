using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

public sealed class AudioIntegrityTests
{
    [InstalledFfmpeg]
    public void ExternalVerificationChecksDamageInTheSecondAudioStream()
    {
        string directory = Path.Combine(Path.GetTempPath(), "integrity-streams-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            byte[] flac = FlacFixture();
            string source = Path.Combine(directory, "source.flac"), container = Path.Combine(directory, "two-tracks.mka");
            File.WriteAllBytes(source, flac);
            var start = new ProcessStartInfo(FfmpegDecoder.FfmpegPath!)
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (string argument in new[] { "-nostdin", "-hide_banner", "-v", "error", "-i", source,
                "-map", "0:a:0", "-map", "0:a:0", "-c:a", "copy", "-write_crc32", "0", container })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30000))
            {
                process.Kill(entireProcessTree: true); process.WaitForExit();
                Assert.Fail("FFmpeg did not finish creating the generated fixture.");
            }
            Assert.True(process.ExitCode == 0, errors.GetAwaiter().GetResult());
            Assert.Equal(AudioIntegrityStatus.Passed, AudioIntegrityService.Verify(container).Status);

            byte[] frame = flac[42..], encoded = File.ReadAllBytes(container);
            int first = encoded.AsSpan().IndexOf(frame);
            Assert.True(first >= 0);
            int next = first + frame.Length;
            int second = encoded.AsSpan(next).IndexOf(frame);
            Assert.True(second >= 0);
            encoded[next + second + frame.Length - 3] ^= 1;
            File.WriteAllBytes(container, encoded);
            Assert.Equal(AudioIntegrityStatus.Failed, AudioIntegrityService.Verify(container).Status);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [InstalledFfmpeg]
    public void EmbeddedFlacIsCheckedAgainstItsStoredAudioMd5()
    {
        string directory = Path.Combine(Path.GetTempPath(), "integrity-flac-md5-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            byte[] flac = FlacFixture();
            string source = Path.Combine(directory, "source.flac"), container = Path.Combine(directory, "flac.mka");
            File.WriteAllBytes(source, flac);
            SurroundFixtures.Ffmpeg("-i", source, "-c:a", "copy", "-write_crc32", "0", container);
            var passed = AudioIntegrityService.Verify(container);
            Assert.Equal(AudioIntegrityStatus.Passed, passed.Status);
            Assert.EndsWith("audio MD5", passed.Checks);
            // Frames stay intact, so FFmpeg's decode is clean; only the stored checksum disagrees.
            byte[] encoded = File.ReadAllBytes(container);
            int md5 = encoded.AsSpan().IndexOf(flac.AsSpan(26, 16));
            Assert.True(md5 >= 0);
            encoded[md5] ^= 1;
            File.WriteAllBytes(container, encoded);
            var failed = AudioIntegrityService.Verify(container);
            Assert.Equal(AudioIntegrityStatus.Failed, failed.Status);
            Assert.Contains("MD5", failed.Details);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    internal static byte[] FlacFixture(int bits = 16)
    {
        int bytesPerSample = bits / 8;
        byte[] pcm = new byte[16 * bytesPerSample];
        var frame = new List<byte> { 255, 248, 0x60, (byte)(bits == 24 ? 12 : 8), 0, 15 };
        frame.Add((byte)Crc(frame, 8, 7)); frame.Add(2);
        for (short i = 0; i < 16; i++)
        {
            int sample = bits == 24 ? i * 111111 - 700000 : i * 71 - 300;
            for (int b = 0; b < bytesPerSample; b++) pcm[i * bytesPerSample + b] = (byte)(sample >> (b * 8));
            for (int b = bytesPerSample - 1; b >= 0; b--) frame.Add((byte)(sample >> (b * 8)));
        }
        int crc = Crc(frame, 16, 0x8005); frame.Add((byte)(crc >> 8)); frame.Add((byte)crc);
        byte[] info = new byte[34]; info[1] = info[3] = 16;
        BinaryPrimitives.WriteUInt64BigEndian(info.AsSpan(10, 8), (44100UL << 44) | ((ulong)(bits - 1) << 36) | 16);
        MD5.HashData(pcm).CopyTo(info, 18);
        return "fLaC"u8.ToArray().Concat(new byte[] { 128, 0, 0, 34 }).Concat(info).Concat(frame).ToArray();
    }

    private static int Crc(IEnumerable<byte> bytes, int bits, int polynomial)
    {
        int value = 0, mask = (1 << bits) - 1;
        foreach (byte b in bytes)
        {
            value ^= b << (bits - 8);
            for (int i = 0; i < 8; i++) value = ((value & (1 << (bits - 1))) != 0 ? (value << 1) ^ polynomial : value << 1) & mask;
        }
        return value;
    }

    [Fact]
    public void TwentyFourBitFlacChecksNativeIntegerSamples()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".flac");
        try
        {
            File.WriteAllBytes(path, FlacFixture(24));
            var result = AudioIntegrityService.Verify(path);
            Assert.Equal(AudioIntegrityStatus.Passed, result.Status); Assert.Contains("audio MD5", result.Checks);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("clean", AudioIntegrityStatus.Passed)]
    [InlineData("crc", AudioIntegrityStatus.Failed)]
    [InlineData("md5", AudioIntegrityStatus.Failed)]
    [InlineData("truncated", AudioIntegrityStatus.Failed)]
    [InlineData("count", AudioIntegrityStatus.Failed)]
    [InlineData("no-md5", AudioIntegrityStatus.Passed)]
    public void FlacChecksNativeFramesAndOriginalPcm(string damage, AudioIntegrityStatus expected)
    {
        byte[] bytes = FlacFixture();
        if (damage == "crc") bytes[^4] ^= 1;
        if (damage == "md5") bytes[26] ^= 1;
        if (damage == "truncated") Array.Resize(ref bytes, bytes.Length - 3);
        if (damage == "count") bytes[25] = 17;
        if (damage == "no-md5") Array.Clear(bytes, 26, 16);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".flac");
        try
        {
            File.WriteAllBytes(path, bytes);
            var result = AudioIntegrityService.Verify(path);
            Assert.True(result.Status == expected, result.ToString());
            if (damage == "clean") Assert.Contains("audio MD5", result.Checks);
            if (damage == "no-md5") Assert.Contains("no audio MD5", result.Details);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void WaveTruncationIsDistinguishedFromACompletePayload(bool truncated)
    {
        string path = BpmAccuracyTests.WritePulse(120, seconds: 1);
        try
        {
            if (truncated) { using var file = File.OpenWrite(path); file.SetLength(file.Length - 19); }
            Assert.Equal(truncated ? AudioIntegrityStatus.Failed : AudioIntegrityStatus.Passed, AudioIntegrityService.Verify(path).Status);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AccessFailureAndCancellationAreNotCorruption()
    {
        Assert.Equal(AudioIntegrityStatus.Error, AudioIntegrityService.Verify(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav")).Status);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => AudioIntegrityService.Verify("missing.wav", cancelled.Token));
    }

    [Fact]
    public void NonFiniteWaveSamplesFailIntegrity()
    {
        string path = BpmAccuracyTests.WriteSignal(_ => double.NaN, seconds: 1);
        try { Assert.Equal(AudioIntegrityStatus.Failed, AudioIntegrityService.Verify(path).Status); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Rf64SizeTableAndPayloadAreVerified()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav");
        try
        {
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write("RF64"u8); writer.Write(uint.MaxValue); writer.Write("WAVE"u8);
                writer.Write("ds64"u8); writer.Write(28u); writer.Write(104UL); writer.Write(32UL); writer.Write(16UL); writer.Write(0u);
                writer.Write("fmt "u8); writer.Write(16u); writer.Write((ushort)1); writer.Write((ushort)1);
                writer.Write(8000u); writer.Write(16000u); writer.Write((ushort)2); writer.Write((ushort)16);
                writer.Write("data"u8); writer.Write(uint.MaxValue); writer.Write(new byte[32]);
            }
            Assert.Equal(AudioIntegrityStatus.Passed, AudioIntegrityService.Verify(path).Status);
            using (var file = File.OpenWrite(path)) file.SetLength(file.Length - 2);
            Assert.Equal(AudioIntegrityStatus.Failed, AudioIntegrityService.Verify(path).Status);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("Unable to start the media tool.", AudioIntegrityStatus.Error)]
    [InlineData("The media tool exceeded its time limit.", AudioIntegrityStatus.Error)]
    [InlineData("[aist#0:0/ac4 @ 0000] Decoding requested, but no decoder found for: ac4", AudioIntegrityStatus.Unavailable)]
    [InlineData("Error while opening decoder for input stream #0:0", AudioIntegrityStatus.Unavailable)]
    [InlineData("[dca @ 0000] Invalid sync word", AudioIntegrityStatus.Failed)]
    [InlineData("The media probe reported invalid or incomplete data: [mp3float @ 0000] overread, skip -5", AudioIntegrityStatus.Failed)]
    [InlineData("Error while decoding stream #0:0: Invalid data found when processing input", AudioIntegrityStatus.Failed)]
    public void FfmpegFailuresAreDamageUnlessTheToolOrDecoderWasMissing(string message, AudioIntegrityStatus expected)
        => Assert.Equal(expected, AudioIntegrityService.ClassifyFfmpegFailure(message));

    [Fact]
    public void IntegrityGetsItsOwnScanAllowance()
    {
        Assert.Equal(TimeSpan.FromSeconds(120), AudioIntegrityService.ScanTimeBudget(false));
        Assert.True(AudioIntegrityService.ScanTimeBudget(true) >= TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(120));
    }

    [InstalledFfmpeg]
    public void GeneratedDtsVerifiesAndTruncationFails()
    {
        string directory = Path.Combine(Path.GetTempPath(), "integrity-dts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string dts = Path.Combine(directory, "tone.dts"), ac4 = Path.Combine(directory, "sync.ac4");
            SurroundFixtures.Ffmpeg("-f", "lavfi", "-i", "sine=f=440:d=2:r=48000", "-ac", "6", "-c:a", "dca", "-strict", "-2", dts);
            Assert.Equal(AudioIntegrityStatus.Passed, AudioIntegrityService.Verify(dts).Status);
            byte[] encoded = File.ReadAllBytes(dts);
            File.WriteAllBytes(dts, encoded[..(encoded.Length - 700)]);
            Assert.Equal(AudioIntegrityStatus.Failed, AudioIntegrityService.Verify(dts).Status);
            File.WriteAllBytes(ac4, SurroundFixtures.Ac4SyncFrames());
            Assert.Equal(AudioIntegrityStatus.Unavailable, AudioIntegrityService.Verify(ac4).Status);
            string container = Path.Combine(directory, "ac4.mka");
            File.Move(ac4, container);
            Assert.Equal(AudioIntegrityStatus.Unavailable, AudioIntegrityService.Verify(container).Status);
        }
        finally { Directory.Delete(directory, true); }
    }
}

internal sealed class InstalledFfmpegAttribute : FactAttribute
{
    public InstalledFfmpegAttribute()
    {
        if (FfmpegDecoder.FfmpegPath == null) Skip = "Install FFmpeg to run the generated multistream integration check.";
    }
}

internal static class SurroundFixtures
{
    internal static void Ffmpeg(params string[] arguments)
    {
        var start = new ProcessStartInfo(FfmpegDecoder.FfmpegPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (string argument in new[] { "-nostdin", "-hide_banner", "-v", "error", "-y" }.Concat(arguments)) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000)) { process.Kill(entireProcessTree: true); Assert.Fail("FFmpeg did not finish creating the fixture."); }
        Assert.True(process.ExitCode == 0, errors.GetAwaiter().GetResult());
    }

    /// <summary>AC-4 sync words with empty payloads: enough for FFmpeg to identify the stream, never decodable.</summary>
    internal static byte[] Ac4SyncFrames()
    {
        byte[] frame = new byte[68];
        BinaryPrimitives.WriteUInt16BigEndian(frame, 0xAC40);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), 64);
        return Enumerable.Repeat(frame, 200).SelectMany(f => f).ToArray();
    }
}
