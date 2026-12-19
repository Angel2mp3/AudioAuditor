using System.Buffers.Binary;
using AudioAuditor.TrueHd.Bitstream;
using AudioAuditor.TrueHd.Decoder;
using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Parser;
using AudioAuditor.TrueHd.Verifier;
namespace AudioAuditor.TrueHd.Tests;

public sealed class LosslessRegressionTests
{
    private static byte[] Corrupt(string name, int target, int substreams)
    {
        byte[] bytes = FoundationTests.Fixture(name); var frames = FoundationTests.Extract(bytes, 65536);
        var frame = frames[target]; Assert.False(frame.IsMajorSync);
        int p = (int)frame.Offset + 4, end0 = 0;
        for (int i = 0; i < substreams; i++)
        {
            int entry = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(p)); p += 2;
            if ((entry & 0x8000) != 0) p += 2;
            if (i == 0) { Assert.True((entry & 0x2000) != 0); end0 = entry & 0xfff; }
        }
        int end = p + end0 * 2 - 2; bytes[p + 20] ^= 1;
        RepairSegment(bytes, p, end); return bytes;
    }
    private static void RepairSegment(byte[] data, int start, int end)
    {
        data[end] = (byte)(Checksums.Parity(data.AsSpan(start, end - start)) ^ 0xa9);
        data[end + 1] = Checksums.Crc8(data.AsSpan(start, end - start), 0x63, 0xa2);
    }
    private static int Decode(byte[] bytes, bool strict = true)
    {
        var parser = new TrueHdParser(); var decoder = new TrueHdDecoder(strict: strict); int branches = 0;
        foreach (var frame in FoundationTests.Extract(bytes, 65536))
        {
            var unit = parser.Parse(frame); if (unit.HasInvalidBranch) branches++;
            decoder.Decode(unit, [0, 1, 2, 3]);
        }
        return branches;
    }
    [Theory]
    [InlineData("fba_2ch.mlp", 40, 1)]
    [InlineData("fba_spliced.mlp", 50, 3)]
    [InlineData("fba_atmos_cbi.mlp", 40, 4)]
    public void LosslessChecksCatchCorruptionAfterRepairingTransportChecksums(string name, int target, int substreams)
    {
        var error = Assert.Throws<TrueHdException>(() => Decode(Corrupt(name, target, substreams)));
        Assert.Equal("restart_header.lossless_check_mismatch", error.Diagnostic.Rule);
        Assert.Equal(0, error.Diagnostic.Substream);
    }
    [Theory]
    [InlineData("fba_spliced.mlp")]
    [InlineData("fbb_spliced.mlp")]
    public void OnlyTheRejectedBranchAccessUnitIsExcused(string name) => Assert.True(Decode(FoundationTests.Fixture(name)) > 0);
    private static byte[] UnderstateMaxBits()
    {
        byte[] bytes = FoundationTests.Fixture("fba_2ch.mlp");
        void Set(int start, int count, uint value)
        {
            for (int i = 0; i < count; i++)
            {
                int at = start + i; byte mask = (byte)(1 << (7 - (at & 7)));
                if (((value >> (count - 1 - i)) & 1) != 0) bytes[at >> 3] |= mask; else bytes[at >> 3] &= (byte)~mask;
            }
        }
        const int restartStart = 274, restartLength = 125;
        Set(restartStart + 78, 5, 1); Set(restartStart + 83, 5, 1);
        Set(restartStart + restartLength, 8, new BitReader(bytes).Crc8Range(restartStart, restartLength, 0x1d));
        int segment = (restartStart - 2) / 8, entry = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(segment - 2));
        RepairSegment(bytes, segment, segment + (entry & 0xfff) * 2 - 2); return bytes;
    }
    [Fact]
    public void UnderstatedPrecisionIsReportedWithoutChangingNonStrictPcm()
    {
        var error = Assert.Throws<TrueHdException>(() => Decode(UnderstateMaxBits())); Assert.Equal("decode.outputs_exceed_max_bits", error.Diagnostic.Rule);
        var parser = new TrueHdParser(); var decoder = new TrueHdDecoder();
        ulong hash = 0xcbf29ce484222325;
        foreach (var frame in FoundationTests.Extract(UnderstateMaxBits(), 65536))
            foreach (var block in decoder.Decode(parser.Parse(frame), [0]))
                foreach (int value in block.Samples.Span)
                    for (int shift = 0; shift < 32; shift += 8)
                        hash = unchecked((hash ^ (byte)(value >> shift)) * 0x100000001b3);
        Assert.Equal(0xC566B961F6993F02UL, hash);
    }
    [Fact]
    public async Task SuppressedStrictWarningsAreCountedOnce()
    {
        using var source = new MemoryStream(UnderstateMaxBits());
        var result = await TrueHdVerifier.VerifyAsync(source, new() { Decode = true, Strict = true, DiagnosticLimit = 0, Presentations = [0] });
        Assert.False(result.Complete); Assert.Empty(result.DecoderDiagnostics.Details);
        Assert.Equal(1, result.DecoderDiagnostics.Counts["decode.outputs_exceed_max_bits"]);
        Assert.Equal(1, result.DecoderDiagnostics.Suppressed);
    }
}
