using System.Buffers.Binary;
using AudioAuditor.TrueHd.Bitstream;
namespace AudioAuditor.TrueHd.Tests;

internal sealed class TestBits
{
    private readonly List<byte> bytes = [];
    public int Length { get; private set; }
    public void Write(int count, uint value)
    {
        for (int bit = count - 1; bit >= 0; bit--)
        {
            if ((Length & 7) == 0) bytes.Add(0);
            if (((value >> bit) & 1) != 0) bytes[^1] |= (byte)(1 << (7 - (Length & 7)));
            Length++;
        }
    }
    public void Append(TestBits other)
    {
        byte[] data = other.Bytes;
        for (int bit = 0; bit < other.Length; bit++) Write(1, (uint)((data[bit >> 3] >> (7 - (bit & 7))) & 1));
    }
    public byte[] Bytes => bytes.ToArray();
    public void Pad(int alignment) { while (Length % alignment != 0) Write(1, 0); }
    public static byte[] EmptyChannelFrame(bool fbb, int blocks, int matrixMax = 0, int blockSize = 8)
    {
        var first = FoundationTests.Extract(FoundationTests.Fixture(fbb ? "fbb_copy.mlp" : "fba_2ch.mlp"), 65536)[0];
        byte[] major = first.Data.Span[..32].ToArray();
        if (fbb) major[9] = (byte)((major[9] & 15) | 0x20); else major[8] = (byte)((major[8] & 15) | 0x20);
        BinaryPrimitives.WriteUInt16BigEndian(major.AsSpan(30), Checksums.MajorSync(major.AsSpan(4, 26)));
        var b = new TestBits(); b.Write(1, 1); b.Write(1, 1); int restartStart = b.Length;
        b.Write(14, 0x31ea); b.Write(16, 400); b.Write(4, 1); b.Write(4, 0); b.Write(4, (uint)matrixMax);
        b.Write(4, 0); b.Write(23, 0); b.Write(4, 0); b.Write(5, 0); b.Write(5, 24); b.Write(5, 24);
        b.Write(1, 0); b.Write(8, 0); b.Write(1, 0); b.Write(2, 0); b.Write(1, 0); b.Write(12, 0);
        for (int ch = 0; ch <= matrixMax; ch++) b.Write(6, (uint)ch);
        byte crc = new BitReader(b.Bytes).Crc8Range(restartStart, b.Length - restartStart, 0x1d); b.Write(8, crc);
        b.Write(1, 1); b.Write(8, blockSize == 8 ? 0u : 128u);
        if (blockSize != 8) { b.Write(1, 1); b.Write(9, (uint)blockSize); }
        b.Write(1, blocks == 1 ? 1u : 0);
        for (int block = 1; block < blocks; block++) { b.Write(1, 0); b.Write(1, block == blocks - 1 ? 1u : 0); }
        b.Pad(16); byte[] segment = b.Bytes;
        byte[] frame = new byte[34 + segment.Length]; major.CopyTo(frame, 0); segment.CopyTo(frame, 34);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(32), (ushort)(segment.Length / 2));
        BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)(frame.Length / 2));
        byte parity = (byte)(Checksums.NibbleParity(frame.AsSpan(0, 4)) ^ Checksums.NibbleParity(frame.AsSpan(32, 2)));
        frame[0] |= (byte)((15 ^ parity) << 4);
        return frame;
    }
}
