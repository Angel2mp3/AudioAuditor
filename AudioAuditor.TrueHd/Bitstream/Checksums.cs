namespace AudioAuditor.TrueHd.Bitstream;

/// <summary>TrueHD shifts the CRC register before XORing each input byte.</summary>
public static class Checksums
{
    public static ushort MajorSync(ReadOnlySpan<byte> bytes)
    {
        ushort crc = 0;
        foreach (byte value in bytes)
        {
            for (int bit = 0; bit < 8; bit++) crc = unchecked((ushort)((crc << 1) ^ ((crc & 0x8000) != 0 ? 0x2d : 0)));
            crc ^= value;
        }
        return crc;
    }
    public static byte Crc8(ReadOnlySpan<byte> bytes, byte polynomial, byte initial = 0)
    {
        byte crc = initial;
        foreach (byte value in bytes)
        {
            for (int bit = 0; bit < 8; bit++) crc = unchecked((byte)((crc << 1) ^ ((crc & 0x80) != 0 ? polynomial : 0)));
            crc ^= value;
        }
        return crc;
    }
    public static byte Parity(ReadOnlySpan<byte> bytes)
    {
        byte result = 0;
        foreach (byte value in bytes) result ^= value;
        return result;
    }
    public static byte NibbleParity(ReadOnlySpan<byte> bytes)
    {
        byte value = Parity(bytes);
        return (byte)((value ^ (value >> 4)) & 15);
    }
}
