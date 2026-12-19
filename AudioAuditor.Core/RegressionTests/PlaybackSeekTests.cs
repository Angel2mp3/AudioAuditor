using System.Buffers.Binary;
using AudioQualityChecker.Services;
using NAudio.Wave;

namespace AudioAuditor.Core.Tests;

public sealed class PlaybackSeekTests
{
    [Fact]
    public void LongFlacSeeksIgnoreFalseFrameSyncInsideSamples()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".flac");
        try
        {
            File.WriteAllBytes(path, Flac());
            Assert.True(AudioDecoderFactory.TryOpenForPlayback(path, out var decoded));
            try
            {
                var stream = Assert.IsType<ProgressivePlaybackStream>(decoded.WaveStreamReader);
                foreach (int frame in new[] { 48000, 8000, 56000, 0, 64000, 24000 })
                {
                    stream.PrepareSeek();
                    stream.Position = frame * 4L;
                    byte[] buffer = new byte[256];
                    int read = stream.Read(buffer, 0, buffer.Length);
                    Assert.Equal(frame == 64000 ? 0 : buffer.Length, read);
                    for (int i = 0; i < read / 4; i++)
                    {
                        float expected = ((frame + i) % 2 == 0 ? -8 : -1) / 32768f;
                        Assert.Equal(expected, BitConverter.ToSingle(buffer, i * 4));
                    }
                }
            }
            finally { decoded.Dispose(); }
        }
        finally { File.Delete(path); }
    }

    private static byte[] Flac()
    {
        using var file = new MemoryStream();
        file.Write("fLaC"u8); file.Write(new byte[] { 128, 0, 0, 34 });
        byte[] info = new byte[34];
        BinaryPrimitives.WriteUInt16BigEndian(info, 1024);
        BinaryPrimitives.WriteUInt16BigEndian(info.AsSpan(2), 1024);
        info[8] = 8; info[9] = 12;
        BinaryPrimitives.WriteUInt64BigEndian(info.AsSpan(10), (8000UL << 44) | (15UL << 36) | 64000);
        file.Write(info);
        for (int start = 0, index = 0; start < 64000; start += 1024, index++)
        {
            using var frame = new MemoryStream();
            int count = Math.Min(1024, 64000 - start);
            frame.Write(new byte[] { 255, 248, 0x70, 8, (byte)index, (byte)((count - 1) >> 8), (byte)(count - 1) });
            frame.WriteByte((byte)Crc(frame.ToArray(), 8, 7));
            frame.WriteByte(2);
            for (int i = 0; i < count; i++)
            {
                short sample = (short)(i % 2 == 0 ? -8 : -1);
                frame.WriteByte((byte)(sample >> 8)); frame.WriteByte((byte)sample);
            }
            int crc = Crc(frame.ToArray(), 16, 0x8005);
            frame.WriteByte((byte)(crc >> 8)); frame.WriteByte((byte)crc);
            frame.Position = 0; frame.CopyTo(file);
        }
        return file.ToArray();
    }

    private static int Crc(byte[] bytes, int bits, int polynomial)
    {
        int crc = 0, mask = (1 << bits) - 1;
        foreach (byte value in bytes)
        {
            crc ^= value << (bits - 8);
            for (int bit = 0; bit < 8; bit++)
                crc = ((crc & (1 << (bits - 1))) != 0 ? (crc << 1) ^ polynomial : crc << 1) & mask;
        }
        return crc;
    }
}
