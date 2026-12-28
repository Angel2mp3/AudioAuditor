using AudioQualityChecker.Services;
using Concentus.Enums;
using Concentus.Oggfile;
using Concentus.Structs;
using NAudio.Wave;

namespace AudioAuditor.Core.Tests;

public sealed class DecoderBudgetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aa-decode-budget-" + Guid.NewGuid().ToString("N"));
    public DecoderBudgetTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    private string Flac(string extension = ".flac")
    {
        string path = Path.Combine(_dir, "constant" + extension);
        File.WriteAllBytes(path, ConstantFlac());
        return path;
    }

    [Theory]
    [InlineData(".flac")]
    [InlineData(".fla")]
    public void FlacAliasesUseBoundedPlayback(string extension)
    {
        Assert.True(AudioDecoderFactory.TryOpenForPlayback(Flac(extension), out var opened));
        try { Assert.IsType<ProgressivePlaybackStream>(opened.WaveStreamReader); }
        finally { opened.Dispose(); }
    }

    [Fact]
    public void CompressedConstantFramesCannotGrowPastTheDecodedLimit()
    {
        string path = Flac();
        Assert.True(new FileInfo(path).Length < 512);
        var budget = new CompatibilityDecodeBudget(pcmBytes: 1024);
        Assert.Throws<AudioDecodeLimitException>(() => new FlacFileReader(path, default, budget));
        Assert.Equal(0, budget.Used);
    }

    [Fact]
    public void EncodedLimitAndCancellationAreCheckedBeforeWholeFileAllocation()
    {
        string path = Flac();
        var budget = new CompatibilityDecodeBudget(encodedBytes: 42);
        Assert.Throws<AudioDecodeLimitException>(() => new FlacFileReader(path, default, budget));
        Assert.Equal(0, budget.Used);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => new FlacFileReader(path, cancelled.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => AudioDecoderFactory.TryOpenForPlayback(path, out _, cancelled.Token));
    }

    [Fact]
    public void SuccessfulReaderRetainsOnlyItsPcmReservationAndDisposeReleasesIt()
    {
        var budget = new CompatibilityDecodeBudget();
        var reader = new FlacFileReader(Flac(), default, budget);
        Assert.Equal(reader.Length, budget.Used);
        reader.Dispose(); reader.Dispose();
        Assert.Equal(0, budget.Used);
    }

    [Fact]
    public void ConcurrentReservationsAndReplacementCopiesStayWithinTheSharedBudget()
    {
        var budget = new CompatibilityDecodeBudget(totalBytes: 48, pcmBytes: 32);
        using (var pcm = new BufferedPcm(budget))
        {
            pcm.EnsureAdditional(8);
            for (int i = 0; i < 8; i++) pcm.Add(0);
            Assert.Throws<AudioDecodeLimitException>(() => pcm.Finish(out _, default));
            using var concurrent = budget.Reserve(16);
            Assert.Throws<AudioDecodeLimitException>(() => budget.Reserve(1));
        }
        Assert.Equal(0, budget.Used);
    }

    [Fact]
    public void BufferedOpusStopsAtItsDecodedLimitAndReleasesFailedConstruction()
    {
        string path = Path.Combine(_dir, "long.opus");
        using (var output = File.Create(path))
        {
#pragma warning disable CS0618
            var encoder = new OpusEncoder(48000, 2, OpusApplication.OPUS_APPLICATION_AUDIO);
#pragma warning restore CS0618
            var writer = new OpusOggWriteStream(encoder, output);
            writer.WriteSamples(new short[96000], 0, 96000); writer.Finish();
        }
        var budget = new CompatibilityDecodeBudget(pcmBytes: 1024);
        Assert.Throws<AudioDecodeLimitException>(() => new OpusFileReader(path, default, budget));
        Assert.Equal(0, budget.Used);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => new OpusFileReader(path, cancelled.Token));
        File.Delete(path);
    }

    [Fact]
    public void OversizedContinuedOpusTagsAreRejectedBeforeDependencyInitialization()
    {
        string path = Path.Combine(_dir, "metadata.opus");
        using (var file = File.Create(path))
        {
            byte[] head = new byte[19];
            "OpusHead"u8.CopyTo(head); head[8] = 1; head[9] = 2;
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(12), 48000);
            WriteOggPacket(file, head, 0);
            byte[] tags = new byte[12 * 1024 * 1024];
            "OpusTags"u8.CopyTo(tags);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(tags.AsSpan(8), tags.Length - 16);
            tags.AsSpan(12, tags.Length - 16).Fill((byte)'a');
            WriteOggPacket(file, tags, 1);
        }
        var budget = new CompatibilityDecodeBudget();
        Assert.Throws<AudioDecodeLimitException>(() => new OpusFileReader(path, default, budget));
        Assert.Equal(0, budget.Used);
    }

    [Fact]
    public void SmallPacketsCannotCreateAnUnboundedIndexAndValidationCanBeCancelled()
    {
        using var file = new MemoryStream();
        for (int i = 0; i < 8; i++) WriteOggPacket(file, [0], i);
        file.Position = 0;
        Assert.Throws<AudioDecodeLimitException>(() => OpusCompatibilityInput.Validate(file, default, maxPages: 2));
        Assert.Equal(0, file.Position);
        Assert.Throws<AudioDecodeLimitException>(() => OpusCompatibilityInput.Validate(file, default, maxPackets: 2));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => OpusCompatibilityInput.Validate(file, cancelled.Token));
    }

    [Fact]
    public async Task LargeReadsDrainTheBufferAfterAPartialDecodedBlock()
    {
        using var stream = new ProgressivePlaybackStream(new PartialBlockDecoder(), default);
        byte[] buffer = new byte[stream.BufferCapacity * 2];
        int read = await Task.Run(() => stream.Read(buffer, 0, buffer.Length)).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.InRange(read, stream.BufferCapacity / 2, stream.BufferCapacity);
        Assert.Equal(0, read % stream.WaveFormat.BlockAlign);
    }

    private sealed class PartialBlockDecoder : IPlaybackPcmDecoder
    {
        private long _position;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        public long SampleFrames => 48000 * 5;
        public int Read(float[] samples, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            int count = (int)Math.Min(_position == 0 ? 100 : samples.Length, (SampleFrames - _position) * 2);
            Array.Fill(samples, .25f, 0, count);
            _position += count / 2;
            return count;
        }
        public void Seek(long sampleFrame, CancellationToken cancellation) => _position = sampleFrame;
        public void Dispose() { }
    }

    private static void WriteOggPacket(Stream output, byte[] packet, int sequence)
    {
        int offset = 0;
        do
        {
            int bytes = Math.Min(65025, packet.Length - offset);
            bool last = bytes < 65025;
            int segments = bytes / 255 + (last ? 1 : 0);
            byte[] page = new byte[27 + segments + bytes];
            "OggS"u8.CopyTo(page);
            page[5] = (byte)(offset > 0 ? 1 : sequence == 0 ? 2 : 0);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(14), 1);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(18), sequence++);
            page[26] = (byte)segments;
            page.AsSpan(27, segments).Fill(255);
            if (last) page[27 + segments - 1] = (byte)(bytes % 255);
            packet.AsSpan(offset, bytes).CopyTo(page.AsSpan(27 + segments));
            uint crc = 0;
            foreach (byte value in page)
            {
                crc ^= (uint)value << 24;
                for (int bit = 0; bit < 8; bit++) crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04c11db7 : crc << 1;
            }
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), crc);
            output.Write(page);
            offset += bytes;
            if (last) break;
        } while (true);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(9)]
    public void CorruptFrameDoesNotShiftChannelsOrTimeline(int badByte)
    {
        var data = ConstantFlac();
        const int frameSize = 15;
        for (int index = 0; index < 16; index++)
        {
            int start = 42 + frameSize * index;
            data[start + 8] = 64;
            int crc = Crc(data[start..(start + 13)], 16, 0x8005);
            data[start + 13] = (byte)(crc >> 8);
            data[start + 14] = (byte)crc;
        }
        data[42 + 5 * frameSize + badByte] ^= 0x10;
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".flac");
        try
        {
            File.WriteAllBytes(path, data);
            using var reader = new FlacFileReader(path);
            using var decoded = new MemoryStream();
            reader.CopyTo(decoded);
            byte[] bytes = decoded.ToArray();
            Assert.Equal(4096 * 8, bytes.Length);
            for (int i = 0; i < 4096; i++)
            {
                Assert.Equal(i / 256 == 5 ? 0f : .5f, BitConverter.ToSingle(bytes, i * 8));
                Assert.Equal(0f, BitConverter.ToSingle(bytes, i * 8 + 4));
            }
        }
        finally { File.Delete(path); }
    }

    private static byte[] ConstantFlac()
    {
        using var output = new MemoryStream();
        output.Write("fLaC"u8); output.Write([128, 0, 0, 34]);
        byte[] info = new byte[34];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(info, 256);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(info.AsSpan(2), 256);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(info.AsSpan(10), (48000UL << 44) | (1UL << 41) | (15UL << 36) | 4096UL);
        output.Write(info);
        for (int index = 0; index < 16; index++)
        {
            using var frame = new MemoryStream();
            frame.Write([255, 248, 96, 24, (byte)index, 255]);
            frame.WriteByte((byte)Crc(frame.ToArray(), 8, 7));
            frame.Write([0, 0, 0, 0, 0, 0]);
            int crc = Crc(frame.ToArray(), 16, 0x8005);
            frame.WriteByte((byte)(crc >> 8)); frame.WriteByte((byte)crc);
            frame.Position = 0; frame.CopyTo(output);
        }
        return output.ToArray();
    }

    private static int Crc(byte[] bytes, int bits, int polynomial)
    {
        int crc = 0;
        foreach (byte value in bytes)
        {
            crc ^= value << (bits - 8);
            for (int bit = 0; bit < 8; bit++) crc = ((crc & (1 << (bits - 1))) != 0 ? (crc << 1) ^ polynomial : crc << 1) & ((1 << bits) - 1);
        }
        return crc;
    }
}
