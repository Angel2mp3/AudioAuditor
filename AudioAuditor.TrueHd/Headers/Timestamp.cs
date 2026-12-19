using System.Buffers.Binary;
namespace AudioAuditor.TrueHd.Headers;

public sealed record Timestamp(int Hours, int Minutes, int Seconds, int Frames, int Samples,
    int FrameRateCode, bool DropFrame, int Reserved, bool ReservedFlag)
{
    public static Timestamp? TryRead(ReadOnlySpan<byte> data)
    {
        if (data.Length < 16 || data[0] != 1 || data[1] != 0x10 || data[14] != 0x80 || data[15] != 0) return null;
        int[] fields = new int[4];
        for (int i = 0; i < 4; i++)
        {
            int word = BinaryPrimitives.ReadUInt16BigEndian(data[(2 + 2 * i)..]);
            int value = 0;
            for (int shift = 12; shift >= 0; shift -= 4)
            {
                int digit = (word >> shift) & 15;
                if (digit > 9) return null;
                value = value * 10 + digit;
            }
            fields[i] = value;
        }
        int last = BinaryPrimitives.ReadUInt16BigEndian(data[12..]);
        return new(fields[0], fields[1], fields[2], fields[3], BinaryPrimitives.ReadUInt16BigEndian(data[10..]),
            (last >> 2) & 15, (last & 1) != 0, last >> 6, (last & 2) != 0);
    }
}
