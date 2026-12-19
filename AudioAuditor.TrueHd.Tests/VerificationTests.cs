using System.Security.Cryptography;
using System.Buffers.Binary;
using AudioAuditor.TrueHd.AtmosMetadata;
using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Parser;
using AudioAuditor.TrueHd.Reader;
using AudioAuditor.TrueHd.Verifier;
namespace AudioAuditor.TrueHd.Tests;

public sealed class VerificationTests
{
    [Fact]
    public async Task ParseConformanceAndDecodedLosslessAreDistinct()
    {
        using var input = new MemoryStream(FoundationTests.Fixture("fba_2ch.mlp"));
        var parsed = await TrueHdVerifier.VerifyAsync(input);
        Assert.True(parsed.Complete); Assert.Equal(CheckStatus.Passed, parsed.Conformance);
        Assert.Equal(CheckStatus.NotPerformed, parsed.DecodedLossless); Assert.Contains("decode.lossless_check", parsed.ChecksNotPerformed);
        input.Position = 0;
        var decoded = await TrueHdVerifier.VerifyAsync(input, new() { Decode = true, Presentations = [0] });
        Assert.True(decoded.Complete); Assert.Equal(CheckStatus.Passed, decoded.DecodedLossless); Assert.True(decoded.DecodedLosslessChecks > 0);
        Assert.Equal(CheckStatus.Absent, decoded.EvolutionPrimary); Assert.True(input.CanRead);
    }
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(24)]
    public async Task UnknownPrefixesAndTruncationCannotReportCleanConformance(int prefix)
    {
        using var input = new MemoryStream([.. new byte[prefix], .. FoundationTests.Fixture("fba_2ch.mlp"), 0]);
        var result = await TrueHdVerifier.VerifyAsync(input, new() { DiagnosticLimit = 0 });
        Assert.False(result.Complete); Assert.Equal(CheckStatus.Failed, result.Conformance);
        Assert.True(result.ParserDiagnostics.Suppressed > 0); Assert.Empty(result.ParserDiagnostics.Details);
        Assert.Contains("extract.trailing_bytes", result.ParserDiagnostics.Counts.Keys);
    }
    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 5)]
    public void ExcessBlocksStopAtPhysicalAllocationLimits(bool fbb, int maximum)
    {
        byte[] bytes = TestBits.EmptyChannelFrame(fbb, maximum + 1);
        var frame = Assert.Single(FoundationTests.Extract(bytes, 7));
        var error = Assert.Throws<TrueHdException>(() => new TrueHdParser().Parse(frame));
        Assert.Equal("substream.too_many_blocks", error.Diagnostic.Rule);
    }
    [Fact]
    public void EmptyChannelSpansRemainValidWithoutInvertedArrayRanges()
    {
        var frame = Assert.Single(FoundationTests.Extract(TestBits.EmptyChannelFrame(false, 1, blockSize: 160), 7));
        var unit = new TrueHdParser().Parse(frame);
        Assert.Equal(160, Assert.Single(unit.Segments[0].Blocks).SampleCount);
    }
    [Theory]
    [InlineData(14)]
    [InlineData(15)]
    public void TypeARestartReservesBothDitherChannels(int maximum)
    {
        var frame = Assert.Single(FoundationTests.Extract(TestBits.EmptyChannelFrame(false, 1, maximum, 160), 7));
        var error = Assert.Throws<TrueHdException>(() => new TrueHdParser().Parse(frame));
        Assert.Equal("restart_header.matrix_channel_capacity", error.Diagnostic.Rule);
    }
    [Fact]
    public void EvolutionProtectionRequiresAnExplicitKeyAndReportsMismatch()
    {
        var frame = FoundationTests.Extract(FoundationTests.Fixture("fba_2ch.mlp"), 65536)[0];
        var unit = new TrueHdParser().Parse(frame);
        byte[] key = "synthetic-test-key"u8.ToArray();
        byte[] MakeFrame(byte[] tag)
        {
            var bits = new TestBits(); bits.Write(2, 0); bits.Write(3, 0); bits.Write(5, 0); bits.Write(2, 3); bits.Write(2, 0);
            foreach (byte value in tag) bits.Write(8, value); bits.Pad(8); return bits.Bytes;
        }
        byte[] zeroed = MakeFrame(new byte[16]);
        byte[] message = [.. frame.Data.Span, .. zeroed]; byte[] digest = HMACSHA256.HashData(key, message);
        byte[] evo = MakeFrame(digest[..16]);
        int words = (2 + evo.Length + 1 + 1) / 2;
        int check = 15 ^ ((words >> 8) & 15) ^ ((words >> 4) & 15) ^ (words & 15);
        byte[] extra = new byte[2 + words * 2]; BinaryPrimitives.WriteUInt16BigEndian(extra, (ushort)((check << 12) | words));
        BinaryPrimitives.WriteUInt16BigEndian(extra.AsSpan(2), (ushort)evo.Length); evo.CopyTo(extra, 4);
        extra[^1] = (byte)(Bitstream.Checksums.Parity(extra.AsSpan(2, extra.Length - 3)) ^ 0xa9);
        var protectedUnit = unit with { Frame = frame with { Data = (byte[])[.. frame.Data.Span, .. extra] }, Header = unit.Header with { Flags = (ushort)(unit.Header.Flags | 0x1000) }, ExtraData = extra };
        var diagnostics = new DiagnosticCollection();
        Assert.Equal(CheckStatus.NotPerformed, EvolutionParser.Read(protectedUnit, diagnostics).Evolution!.PrimaryStatus);
        Assert.Equal(CheckStatus.Passed, EvolutionParser.Read(protectedUnit, diagnostics, key).Evolution!.PrimaryStatus);
        Assert.Equal(CheckStatus.Failed, EvolutionParser.Read(protectedUnit, diagnostics, "wrong-key"u8.ToArray()).Evolution!.PrimaryStatus);
    }
    [Fact]
    public void ReplacingObjectsCannotLeaveStaleExtendedDimensions()
    {
        TestBits Inactive(int blocks)
        {
            var b = new TestBits(); b.Write(2, 0); b.Write(3, (uint)(blocks - 1)); for (int i = 0; i < blocks; i++) b.Write(8, 0);
            b.Write(1, 1); for (int i = 0; i < blocks; i++) { b.Write(1, 1); b.Write(1, 0); }
            return b;
        }
        byte[] Payload(int replacementBlocks)
        {
            var b = new TestBits(); b.Write(2, 0); b.Write(5, 0); b.Write(1, 1); b.Write(1, 0); b.Write(1, 0); b.Write(4, 3);
            var extended = new TestBits(); extended.Write(1, 0); extended.Write(1, 1);
            foreach (var (id, body) in new[] { (1, Inactive(2)), (5, extended), (1, Inactive(replacementBlocks)) })
            {
                var element = new TestBits(); element.Write(1, 0); element.Append(body); element.Pad(8);
                b.Write(4, (uint)id); b.Write(4, (uint)(element.Length / 8 - 1)); b.Write(1, 0); b.Append(element);
            }
            return b.Bytes;
        }
        Assert.Throws<TrueHdException>(() => OamdParser.Read(Payload(1)));
        Assert.Equal(2, OamdParser.Read(Payload(2)).GetPositions()[0].Count);
    }
}
