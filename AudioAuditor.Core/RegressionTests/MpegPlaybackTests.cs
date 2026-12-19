using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

public sealed class MpegPlaybackTests
{
    [Theory]
    [InlineData(".mp3", 0xfb, 0x90)]
    [InlineData(".mp2", 0xfd, 0x80)]
    public void ManagedPlaybackSeeksWithinFramesAndRewindsAfterEof(string extension, byte layer, byte bitrate)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + extension);
        try
        {
            // MPEG-1, 128 kbps, 44.1 kHz stereo, no padding. Zero allocation produces silence.
            byte[] frame = new byte[417];
            frame[0] = 0xff;
            frame[1] = layer;
            frame[2] = bitrate;
            using (var file = File.Create(path))
                for (int i = 0; i < 100; i++) file.Write(frame);

            using (var stream = new ProgressivePlaybackStream(new PlaybackMpegDecoder(path), default))
            {
                Assert.Equal(44100, stream.WaveFormat.SampleRate);
                Assert.Equal(2, stream.WaveFormat.Channels);
                Assert.Equal(115200L * 8, stream.Length);
                byte[] buffer = new byte[256];
                Assert.Equal(buffer.Length, stream.Read(buffer, 0, buffer.Length));
                foreach (long target in new long[] { 115199, 0, 115200, 115193, 17003 })
                {
                    stream.PrepareSeek();
                    stream.Position = target * 8;
                    int expected = (int)Math.Min(buffer.Length, stream.Length - stream.Position);
                    Assert.Equal(expected, stream.Read(buffer, 0, buffer.Length));
                    Assert.Equal(target * 8 + expected, stream.Position);
                }
            }

            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                Assert.Throws<OperationCanceledException>(() =>
                    new ProgressivePlaybackStream(new PlaybackMpegDecoder(path), canceled.Token));
            }
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }

            if (!OperatingSystem.IsWindows())
            {
                Assert.True(AudioDecoderFactory.TryOpenForPlayback(path, out var result));
                try { Assert.IsType<ProgressivePlaybackStream>(result.WaveStreamReader); }
                finally { result.Dispose(); }
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LowRateMonoLayerThreeDecodesEveryFrame()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp3");
        try
        {
            // MPEG-2 Layer III has 576 samples per frame. Alternate 16 and 24 kbps.
            using (var file = File.Create(path))
            {
                for (int i = 0; i < 100; i++)
                {
                    byte[] frame = new byte[i % 2 == 0 ? 52 : 78];
                    frame[0] = 0xff;
                    frame[1] = 0xf3;
                    frame[2] = (byte)(i % 2 == 0 ? 0x20 : 0x30);
                    frame[3] = 0xc0;
                    file.Write(frame);
                }
            }

            using var decoder = new PlaybackMpegDecoder(path);
            Assert.Equal(22050, decoder.WaveFormat.SampleRate);
            Assert.Equal(1, decoder.WaveFormat.Channels);
            Assert.Equal(57600, decoder.SampleFrames);
            var samples = new float[441];
            int total = 0;
            int count;
            while ((count = decoder.Read(samples, default)) > 0) total += count;
            Assert.Equal(57600, total);
            decoder.Seek(57599, default);
            Assert.Equal(1, decoder.Read(samples, default));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void InvalidMpegReleasesTheFile()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp3");
        try
        {
            File.WriteAllBytes(path, new byte[4096]);
            Assert.Throws<InvalidDataException>(() => new PlaybackMpegDecoder(path));
            using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally { File.Delete(path); }
    }
}
