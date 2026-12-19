using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Parser;
namespace AudioAuditor.TrueHd.Tests;

public sealed class ParserTests
{
    [Theory]
    [InlineData("fba_2ch.mlp")]
    [InlineData("fba_176k.mlp")]
    [InlineData("fba_192k.mlp")]
    [InlineData("fba_192k_8ch.mlp")]
    [InlineData("fba_atmos_cbi.mlp")]
    [InlineData("fba_atmos_dimtrim.mlp")]
    [InlineData("fba_atmos_obj.mlp")]
    [InlineData("fba_spliced.mlp")]
    [InlineData("fbb_6ch.mlp")]
    [InlineData("fbb_6ch_single.mlp")]
    [InlineData("fbb_copy.mlp")]
    [InlineData("fbb_spliced.mlp")]
    public void ParsesAllAccessUnitsWithBoundedBlocks(string name)
    {
        var frames = FoundationTests.Extract(FoundationTests.Fixture(name), 65536);
        var parser = new TrueHdParser();
        foreach (var frame in frames)
        {
            var au = parser.Parse(frame);
            Assert.Equal(au.Header.Substreams, au.Segments.Count);
            foreach (var segment in au.Segments)
            {
                Assert.InRange(segment.Blocks.Count, 1, au.Header.Format == Headers.StreamFormat.Fba ? 3 : 5);
                Assert.Equal(au.Header.FormatInfo.SamplesPerAccessUnit, segment.Blocks.Sum(b => b.SampleCount));
                Assert.All(segment.Blocks, b => Assert.Equal(b.SampleCount * 16, b.Residuals.Length));
            }
        }
    }
    [Fact]
    public void ResetRequiresAMajorSyncAndCancellationPreservesState()
    {
        var frames = FoundationTests.Extract(FoundationTests.Fixture("fba_2ch.mlp"), 65536);
        var parser = new TrueHdParser();
        parser.Parse(frames[0]);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => parser.Parse(frames[1], cancellation.Token));
        parser.Parse(frames[1]);
        parser.ResetForNextMajorSync();
        Assert.Throws<TrueHdException>(() => parser.Parse(frames[1]));
        parser.Parse(frames[0]);
    }
    [Fact]
    public void ResidualCorruptionCannotBypassSubstreamChecks()
    {
        var frames = FoundationTests.Extract(FoundationTests.Fixture("fba_2ch.mlp"), 65536);
        byte[] corrupt = frames[1].Data.ToArray(); corrupt[^3] ^= 1;
        var parser = new TrueHdParser(); parser.Parse(frames[0]);
        Assert.Throws<TrueHdException>(() => parser.Parse(frames[1] with { Data = corrupt }));
    }
}
