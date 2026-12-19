using AudioAuditor.TrueHd.Bitstream;
using AudioAuditor.TrueHd.Headers;
namespace AudioAuditor.TrueHd.Decoder;

public enum ChannelLabel { L, R, C, LFE, Ls, Rs, Tfl, Tfr, Tsl, Tsr, Tbl, Tbr, Lsc, Rsc, Lb, Rb, Cb, Tc, Lsd, Rsd, Lw, Rw, Tfc, LFE2 }
internal static class ChannelLabels
{
    private static readonly ChannelLabel[][] Six = [[ChannelLabel.L, ChannelLabel.R], [ChannelLabel.C], [ChannelLabel.LFE], [ChannelLabel.Ls, ChannelLabel.Rs], [ChannelLabel.Tfl, ChannelLabel.Tfr]];
    private static readonly ChannelLabel[][] Eight = [.. Six, [ChannelLabel.Lsc, ChannelLabel.Rsc], [ChannelLabel.Lb, ChannelLabel.Rb], [ChannelLabel.Cb], [ChannelLabel.Tc], [ChannelLabel.Lsd, ChannelLabel.Rsd], [ChannelLabel.Lw, ChannelLabel.Rw], [ChannelLabel.Tfc], [ChannelLabel.LFE2]];
    private static readonly ChannelLabel[][] Sixteen = [.. Six.Take(4), [ChannelLabel.Lb, ChannelLabel.Rb], [ChannelLabel.Tfl, ChannelLabel.Tfr], [ChannelLabel.Tsl, ChannelLabel.Tsr], [ChannelLabel.Tbl, ChannelLabel.Tbr], [ChannelLabel.Lw, ChannelLabel.Rw], [ChannelLabel.LFE2]];
    public static IReadOnlyList<ChannelLabel> Get(MajorSyncHeader header, int presentation, int channels)
    {
        if (header.Format == StreamFormat.Fbb)
        {
            if (header.FormatInfo.FbbChannelAssignment == 20 && channels == 6) return new[] { ChannelLabel.L, ChannelLabel.R, ChannelLabel.Ls, ChannelLabel.Rs, ChannelLabel.C, ChannelLabel.LFE };
            return presentation == 0 ? channels == 1 ? new[] { ChannelLabel.C } : channels == 2 ? new[] { ChannelLabel.L, ChannelLabel.R } : [] : [];
        }
        if (presentation == 0) return channels == 1 ? new[] { ChannelLabel.C } : new[] { ChannelLabel.L, ChannelLabel.R };
        if (presentation == 1) return FromMask(header.FormatInfo.SixChannelAssignment, Six);
        if (presentation == 2)
        {
            if ((header.Flags & 0x800) != 0)
                return FromMask(header.FormatInfo.EightChannelAssignment, [.. Six.Take(4), [ChannelLabel.Tsl, ChannelLabel.Tsr]]);
            return FromMask(header.FormatInfo.EightChannelAssignment, Eight);
        }
        var r = new BitReader(header.RawChannelMeaning);
        if (r.Length < 64) return [];
        r.Skip(63);
        if (!r.ReadBit() || (header.SubstreamInfo & 0x80) == 0) return [];
        r.Skip(4 + 5 + 6 + 5);
        if (r.ReadBit()) return r.ReadBit() ? new[] { ChannelLabel.LFE } : [];
        int content = (int)r.ReadUnsigned(4);
        if ((content & 1) == 0) return [];
        r.Skip(2);
        if (r.ReadBit()) return new[] { ChannelLabel.LFE };
        r.Skip(1);
        return FromMask((int)r.ReadUnsigned(10), Sixteen);
    }
    private static IReadOnlyList<ChannelLabel> FromMask(int mask, ChannelLabel[][] groups) =>
        Array.AsReadOnly(groups.Where((_, i) => ((mask >> i) & 1) != 0).SelectMany(x => x).ToArray());
}
