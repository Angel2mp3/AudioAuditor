using System.Buffers.Binary;
using AudioAuditor.TrueHd.Bitstream;
using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Headers;
namespace AudioAuditor.TrueHd.Reader;

/// <summary>Incremental raw FBA/FBB extraction with a fixed input-buffer ceiling.</summary>
public sealed class FrameExtractor
{
    public const int MaximumFrameBytes = 8190; // 12-bit length in 16-bit words.
    private readonly byte[] buffer;
    private int start, end, substreams;
    private bool initialized, locked;
    private Timestamp? timestamp;
    public long Position { get; private set; }
    public long ErrorCount { get; private set; }
    public long FrameCount { get; private set; }
    public int BufferedBytes => end - start;
    internal bool HasPendingFrame => locked && BufferedBytes > 0 || BufferedBytes >= 8 &&
        BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(start + 4, 4)) is 0xf8726fba or 0xf8726fbb;
    public FrameExtractor(int bufferLimit = 131072)
    {
        if (bufferLimit < MaximumFrameBytes) throw new ArgumentOutOfRangeException(nameof(bufferLimit));
        buffer = new byte[bufferLimit];
    }
    public void Push(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > buffer.Length - BufferedBytes)
            throw new ArgumentException("Drain extracted frames before adding more input.", nameof(bytes));
        if (buffer.Length - end < bytes.Length)
        {
            buffer.AsSpan(start, BufferedBytes).CopyTo(buffer);
            end -= start;
            start = 0;
        }
        bytes.CopyTo(buffer.AsSpan(end));
        end += bytes.Length;
    }
    public bool TryRead(out Frame? frame)
    {
        frame = null;
        if (!locked && !Resync()) return false;
        var data = buffer.AsSpan(start, BufferedBytes);
        if (data.Length < 6) return false;
        int directory = 4;
        if (data[4] == 0xf8 && data[5] == 0x72)
        {
            if (data.Length < 21) return false;
            if (data[20] >> 4 != substreams)
                Fail("extract.substream_mismatch", "Substream count changed while extraction was locked.", 1);
            int? length = MajorSyncLength(data);
            if (length is null) return false;
            directory += length.Value + 2;
        }
        byte parity = Checksums.Parity(data[..4]);
        for (int i = 0; i < substreams; i++)
        {
            if (directory >= data.Length) return false;
            int length = (data[directory] & 0x80) != 0 ? 4 : 2;
            if (length > data.Length - directory) return false;
            parity ^= Checksums.Parity(data.Slice(directory, length));
            directory += length;
        }
        if ((((parity >> 4) ^ parity) & 15) != 15)
            Fail("extract.parity_check_failed", "Access-unit header parity failed.", 1);
        int frameLength = (BinaryPrimitives.ReadUInt16BigEndian(data) & 0xfff) * 2;
        if (frameLength < directory)
            Fail("extract.invalid_access_unit_length", "Access unit is shorter than its header and directory.", 1);
        if (frameLength > data.Length) return false;
        frame = new(data[..frameLength].ToArray(), FrameCount++, Position, timestamp);
        Consume(frameLength);
        return true;
    }
    private bool Resync()
    {
        var data = buffer.AsSpan(start, BufferedBytes);
        int candidate = -1;
        for (int i = 4; i <= data.Length - 4; i++)
            if (BinaryPrimitives.ReadUInt32BigEndian(data[i..]) is 0xf8726fba or 0xf8726fbb)
            { candidate = i - 4; break; }
        if (candidate < 0)
        {
            Consume(Math.Max(0, data.Length - (initialized ? 7 : 23)));
            return false;
        }
        if (!initialized && candidate >= 16)
        {
            Consume(candidate - 16);
            var parsed = Timestamp.TryRead(buffer.AsSpan(start, 16));
            Consume(16);
            timestamp = parsed;
        }
        else Consume(candidate);
        initialized = true;
        data = buffer.AsSpan(start, BufferedBytes);
        int? majorLength = MajorSyncLength(data);
        if (majorLength is null) return false;
        int frameLength = (BinaryPrimitives.ReadUInt16BigEndian(data) & 0xfff) * 2;
        if (frameLength < majorLength.Value + 8)
            Fail("extract.invalid_access_unit_length", "Major access unit is shorter than its required header.", 1);
        if (data.Length < frameLength) return false;
        ushort stored = BinaryPrimitives.ReadUInt16BigEndian(data[(4 + majorLength.Value)..]);
        if (Checksums.MajorSync(data.Slice(4, majorLength.Value)) != stored)
            Fail("extract.parity_check_failed", "Major-sync checksum failed.", frameLength);
        substreams = data[20] >> 4;
        if (substreams is < 1 or > 4)
            Fail("sync.invalid_substream_count", "Substream count is outside the physical range.", 1);
        locked = true;
        return true;
    }
    public static int? MajorSyncLength(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8) return null;
        if (data[7] == 0xbb) return 26;
        if (data.Length < 30) return null;
        if ((data[29] & 1) == 0) return 26;
        return data.Length < 31 ? null : 28 + ((data[30] >> 3) & 0x1e);
    }
    private void Consume(int bytes)
    {
        if (bytes != 0) timestamp = null;
        start += bytes;
        Position = checked(Position + bytes);
        if (start == end) start = end = 0;
    }
    private void Fail(string rule, string message, int discard)
    {
        long position = Position;
        ErrorCount++;
        locked = false;
        Consume(discard);
        throw new TrueHdException(new(rule, Severity.Error, message, position, AccessUnit: FrameCount));
    }
}
