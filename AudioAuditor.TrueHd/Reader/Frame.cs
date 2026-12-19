using System.Buffers.Binary;
using AudioAuditor.TrueHd.Headers;
namespace AudioAuditor.TrueHd.Reader;

public sealed record Frame(ReadOnlyMemory<byte> Data, long Index, long Offset, Timestamp? Timestamp)
{
    public bool IsMajorSync => Data.Length >= 8 && BinaryPrimitives.ReadUInt32BigEndian(Data.Span[4..]) is 0xf8726fba or 0xf8726fbb;
}
