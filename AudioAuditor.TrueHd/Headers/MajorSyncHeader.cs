using System.Buffers.Binary;
using AudioAuditor.TrueHd.Bitstream;
using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Presentations;
using AudioAuditor.TrueHd.Reader;
namespace AudioAuditor.TrueHd.Headers;

public enum StreamFormat { Fba, Fbb }
public sealed record FormatInfo(int SampleRate, int SamplesPerAccessUnit, int Quantization1, int Quantization2,
    int SecondSampleRateCode, int MultiChannelType, int FbbChannelAssignment, bool SixChannelMultiType,
    bool EightChannelMultiType, int TwoChannelModifier, int SixChannelModifier, int SixChannelAssignment,
    int EightChannelModifier, int EightChannelAssignment);
public sealed record MajorSyncHeader(StreamFormat Format, FormatInfo FormatInfo, ushort Flags,
    bool VariableRate, int PeakDataRate, int Substreams, byte SubstreamInfo, byte ExtendedSubstreamInfo,
    int ByteLength, PresentationMap Presentations, ReadOnlyMemory<byte> RawChannelMeaning)
{
    public static MajorSyncHeader Read(Frame frame, DiagnosticCollection? diagnostics = null)
    {
        var data = frame.Data.Span;
        if (!frame.IsMajorSync) throw Error("access_unit.missing_initial_sync", "A major sync is required.", frame);
        int length = FrameExtractor.MajorSyncLength(data) ?? throw Error("bitstream.truncated", "Major sync is truncated.", frame);
        if (data.Length < length + 6) throw Error("bitstream.truncated", "Major sync is truncated.", frame);
        if (Checksums.MajorSync(data.Slice(4, length)) != BinaryPrimitives.ReadUInt16BigEndian(data[(length + 4)..]))
            throw Error("sync.major_sync_crc_mismatch", "Major-sync checksum failed.", frame);
        bool fbb = data[7] == 0xbb;
        var reader = new BitReader(frame.Data.Slice(8, 4), frame.Offset + 8);
        int q1 = 2, q2 = 0, secondRate = 0, multi = 0, assignment = 0;
        bool sixMulti = false, eightMulti = false;
        int twoMod = 0, sixMod = 0, sixAssign = 0, eightMod = 0, eightAssign = 0;
        if (fbb) { q1 = (int)reader.ReadUnsigned(4); q2 = (int)reader.ReadUnsigned(4); }
        int rateCode = (int)reader.ReadUnsigned(4);
        int rate = rateCode switch { <= 2 => 48000 << rateCode, >= 8 and <= 10 => 44100 << (rateCode - 8), _ => 0 };
        if (rate == 0) throw Error("sync.invalid_audio_sampling_freq", "Unsupported sampling-frequency code.", frame);
        if (fbb)
        {
            secondRate = (int)reader.ReadUnsigned(4);
            reader.Skip(4);
            multi = (int)reader.ReadUnsigned(4);
            reader.Skip(3);
            assignment = (int)reader.ReadUnsigned(5);
        }
        else
        {
            sixMulti = reader.ReadBit(); eightMulti = reader.ReadBit(); reader.Skip(2);
            twoMod = (int)reader.ReadUnsigned(2); sixMod = (int)reader.ReadUnsigned(2);
            sixAssign = (int)reader.ReadUnsigned(5); eightMod = (int)reader.ReadUnsigned(2);
            eightAssign = (int)reader.ReadUnsigned(13);
        }
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(data[14..]);
        int count = data[20] >> 4;
        if (count is < 1 or > 4) throw Error("sync.invalid_substream_count", "Substream count is outside the physical range.", frame);
        if (((flags & 0x4000) != 0) != fbb)
            throw Error("sync.invalid_flags_syntax_marker", "Flags do not match the stream syntax.", frame);
        if (BinaryPrimitives.ReadUInt16BigEndian(data[12..]) != 0xb752)
            diagnostics?.Add(new("sync.invalid_major_sync_signature", Severity.Warning, "Unexpected major-sync signature.", frame.Offset + 12, AccessUnit: frame.Index));
        if ((flags & (fbb ? 0x3fff : 0x27ff)) != 0)
            diagnostics?.Add(new("sync.reserved_flags_non_zero", Severity.Warning, "Reserved flags are nonzero.", frame.Offset + 14, AccessUnit: frame.Index));
        var info = new FormatInfo(rate, rate / 44100 * 40, q1, q2, secondRate, multi, assignment,
            sixMulti, eightMulti, twoMod, sixMod, sixAssign, eightMod, eightAssign);
        return new(fbb ? StreamFormat.Fbb : StreamFormat.Fba, info, flags, (data[18] & 0x80) != 0,
            BinaryPrimitives.ReadUInt16BigEndian(data[18..]) & 0x7fff, count, data[21], (byte)(data[20] & 15),
            length + 2, new(fbb, data[21], (byte)(data[20] & 15)), frame.Data.Slice(22, length - 18));
    }
    private static TrueHdException Error(string rule, string message, Frame frame) =>
        new(new(rule, Severity.Fatal, message, frame.Offset, AccessUnit: frame.Index));
}
