using AudioAuditor.TrueHd.AtmosMetadata;
using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Parser;
namespace AudioAuditor.TrueHd.Tests;

public sealed class MetadataTests
{
    internal static List<OamdPayload> Metadata(string name)
    {
        var parser = new TrueHdParser(); List<OamdPayload> result = [];
        foreach (var frame in FoundationTests.Extract(FoundationTests.Fixture(name), 65536))
        {
            var unit = parser.Parse(frame);
            var extra = EvolutionParser.Read(unit, parser.Diagnostics);
            if (extra.Evolution != null) foreach (var payload in extra.Evolution.Payloads)
                if (payload.ObjectMetadata != null) result.Add(payload.ObjectMetadata);
        }
        return result;
    }
    [Theory]
    [InlineData("fba_atmos_cbi.mlp")]
    [InlineData("fba_atmos_dimtrim.mlp")]
    [InlineData("fba_atmos_obj.mlp")]
    public void AtmosMetadataParsesWithoutPcmReconstruction(string name)
    {
        var payloads = Metadata(name);
        if (name == "fba_atmos_cbi.mlp") Assert.Empty(payloads); else Assert.NotEmpty(payloads);
        foreach (var payload in payloads)
        {
            Assert.InRange(payload.ObjectCount, 1, 159);
            if (payload.ObjectElement != null)
            {
                Assert.Equal(payload.ObjectCount, payload.ObjectElement.Objects.Count);
                Assert.InRange(payload.ObjectElement.Update.Blocks.Count, 1, 8);
                Assert.Equal(payload.ObjectCount, payload.GetPositions().Count);
            }
        }
    }
    [Fact]
    public void OptionalElementsAndFifthStepPositionsMatchTheReference()
    {
        var payloads = Metadata("fba_atmos_dimtrim.mlp");
        Assert.Contains(payloads, p => p.Trim != null);
        var extended = Assert.Single(payloads, p => p.Extended != null);
        double expected = (.5 - 16.0 / 310) * 2;
        var positions = extended.GetPositions();
        Assert.Equal(2, positions.Count(obj => obj.Count > 0 && Math.Abs(obj[0].Y - expected) < 1e-12));
        Assert.All(positions.SelectMany(x => x), pos => Assert.InRange(pos.Y, -1, 1));
        var bad = extended with { Extended = extended.Extended! with { PositionRefinements = new[] { (IReadOnlyList<Position3>)new Position3[9] } } };
        Assert.Throws<ArgumentException>(() => bad.GetPositions());
    }
    [Fact]
    public void MetadataWithoutAnObjectElementPreservesDeclaredObjectRows()
    {
        var payload = Metadata("fba_atmos_dimtrim.mlp").First() with { ObjectElement = null, Extended = null };
        var positions = payload.GetPositions();
        Assert.Equal(payload.ObjectCount, positions.Count);
        Assert.All(positions, row => Assert.Empty(row));
        var malformed = payload with { Extended = new ExtendedObjectElement(new[] { (IReadOnlyList<double>)new double[1] }, []) };
        Assert.Throws<ArgumentException>(() => malformed.GetPositions());
    }
    [Fact]
    public void TruncatedMetadataFailsWithTypedErrors()
    {
        var payload = Metadata("fba_atmos_dimtrim.mlp").First();
        Assert.NotEmpty(payload.Elements);
        Assert.Throws<TrueHdException>(() => OamdParser.Read(new byte[] { 0xff }));
        Assert.Throws<TrueHdException>(() => OamdParser.Read(Array.Empty<byte>()));
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => OamdParser.Read(new byte[1], cancellation.Token));
    }
}
