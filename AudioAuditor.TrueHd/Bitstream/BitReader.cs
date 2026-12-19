using AudioAuditor.TrueHd.Diagnostics;
namespace AudioAuditor.TrueHd.Bitstream;

/// <summary>Bounded MSB-first reads. Failed fixed-width reads do not advance.</summary>
public sealed class BitReader(ReadOnlyMemory<byte> data, long byteOffset = 0)
{
    public long ByteOffset => byteOffset;
    public int Position { get; private set; }
    public int Length => checked(data.Length * 8);
    public int Remaining => Length - Position;
    public bool ReadBit() => ReadUnsigned(1) != 0;
    public uint ReadUnsigned(int bits)
    {
        if (bits is < 0 or > 32) throw new ArgumentOutOfRangeException(nameof(bits));
        Require(bits);
        uint value = 0;
        for (int i = 0; i < bits; i++, Position++)
            value = (value << 1) | (uint)((data.Span[Position >> 3] >> (7 - (Position & 7))) & 1);
        return value;
    }
    public int ReadSigned(int bits)
    {
        if (bits is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(bits));
        return unchecked((int)(ReadUnsigned(bits) << (32 - bits))) >> (32 - bits);
    }
    public void Skip(int bits)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bits);
        Require(bits);
        Position += bits;
    }
    public void Seek(int position)
    {
        if (position < 0 || position > Length) throw new ArgumentOutOfRangeException(nameof(position));
        Position = position;
    }
    public uint ReadVariable(int width, int maximumGroups)
    {
        if (width is < 1 or > 32 || maximumGroups is < 1 or > 32)
            throw new ArgumentOutOfRangeException(nameof(width));
        ulong value = 0;
        for (int group = 0; group < maximumGroups; group++)
        {
            value += ReadUnsigned(width);
            if (value > uint.MaxValue) throw Invalid("bitstream.variable_overflow", "Variable value exceeds 32 bits.");
            if (!ReadBit()) return (uint)value;
            if (group + 1 == maximumGroups || width == 32 || value + 1 > (uint.MaxValue >> width))
                throw Invalid("bitstream.variable_overflow", "Variable value exceeds its group limit.");
            value = (value + 1) << width;
        }
        throw new InvalidOperationException();
    }
    public int ReadHuffman(int table)
    {
        if (table is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(table));
        if (ReadBit()) return table == 1 ? (int)ReadUnsigned(2) : table == 2 ? (int)ReadUnsigned(1) : 0;
        bool positive = ReadBit();
        int depth = 0;
        while (depth < 7)
        {
            bool end = ReadBit();
            if (end || depth == 6) break;
            depth++;
        }
        return positive ? (table == 1 ? 4 : table == 2 ? 2 : 1) + depth : -1 - depth;
    }
    public byte[] ReadBytes(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count > Remaining / 8) throw Invalid("bitstream.truncated", "Byte sequence exceeds its enclosing payload.");
        byte[] result = new byte[count];
        for (int i = 0; i < count; i++) result[i] = (byte)ReadUnsigned(8);
        return result;
    }
    public byte Crc8Range(int start, int length, byte polynomial, byte initial = 0)
    {
        if (start < 0 || length < 0 || start > Length - length) throw new ArgumentOutOfRangeException(nameof(length));
        int saved = Position;
        try
        {
            Seek(start);
            byte crc = initial;
            int prefix = start & 7;
            if (prefix > length) throw new ArgumentOutOfRangeException(nameof(length));
            int suffix = (length - prefix) & 7;
            int middle = length - prefix - suffix;
            void ConsumeBits(int width)
            {
                for (int i = 0; i < width; i++) crc = unchecked((byte)((crc << 1) ^ ((crc & 128) != 0 ? polynomial : 0)));
                crc ^= (byte)ReadUnsigned(width);
            }
            if (prefix != 0) ConsumeBits(prefix);
            for (int i = 0; i < middle; i += 8) ConsumeBits(8);
            if (suffix != 0) ConsumeBits(suffix);
            return crc;
        }
        finally { Position = saved; }
    }
    private void Require(int bits)
    {
        if (bits > Remaining) throw Invalid("bitstream.truncated", "Bit sequence exceeds its enclosing payload.");
    }
    private TrueHdException Invalid(string rule, string message) => new(new(rule, Severity.Fatal, message,
        checked(byteOffset + Position / 8), Position & 7));
}
