using AudioAuditor.TrueHd.Decoder;
using AudioAuditor.TrueHd.AtmosMetadata;
using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Parser;
using System.Reflection;
using AudioAuditor.TrueHd.Verifier;

namespace AudioAuditor.TrueHd.Tests;

public sealed class StreamFactsTests
{
    [Fact]
    public void UnrelatedEvolutionPayloadDoesNotEstablishAtmosOrOamd()
    {
        var frame = FoundationTests.Extract(FoundationTests.Fixture("fba_2ch.mlp"), 65536)[0];
        var unit = new TrueHdParser().Parse(frame);
        var type = typeof(StreamFacts).Assembly.GetType("AudioAuditor.TrueHd.Verifier.StreamFactsCollector")!;
        var collector = Activator.CreateInstance(type, nonPublic: true)!;
        var extra = new ExtraDataResult(default, new EvolutionFrame(0, 0,
            [new(1, null, null, null, null, null, null, null, null, new byte[] { 1, 2, 3 }, null)],
            default, default, CheckStatus.Absent));
        type.GetMethod("Observe", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(collector, [unit, extra]);
        var facts = (StreamFacts)type.GetMethod("Snapshot", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(collector, null)!;
        Assert.False(facts.ObjectPresentationSignaled);
        Assert.Equal(0, facts.OamdPayloads);
        Assert.Equal(0, facts.MaximumObjects);
    }

    [Theory]
    [InlineData("fba_2ch.mlp", false, false)]
    [InlineData("fba_atmos_cbi.mlp", true, false)]
    [InlineData("fba_atmos_dimtrim.mlp", true, true)]
    [InlineData("fba_atmos_obj.mlp", true, true)]
    [InlineData("fbb_6ch.mlp", false, false)]
    public async Task HeaderSignalingAndParsedOamdRemainDistinct(string name, bool objectPresentation, bool oamd)
    {
        using var input = new MemoryStream(FoundationTests.Fixture(name));
        var report = await TrueHdVerifier.VerifyAsync(input);
        var facts = Assert.IsType<StreamFacts>(report.StreamFacts);
        Assert.Equal(objectPresentation, facts.ObjectPresentationSignaled);
        Assert.Equal(oamd, facts.OamdPayloads > 0);
        Assert.NotEmpty(facts.ChannelPresentations);
        Assert.All(facts.ChannelPresentations, layout => Assert.InRange(layout.Presentation, 0, 2));
        Assert.False(facts.LayoutVaries);
        input.Position = 0;
        var stereo = await TrueHdVerifier.VerifyAsync(input, new() { Decode = true, Presentations = [0] });
        Assert.Equal(facts.ObjectPresentationSignaled, stereo.StreamFacts!.ObjectPresentationSignaled);
        Assert.Equal(facts.OamdPayloads, stereo.StreamFacts.OamdPayloads);
        Assert.Equal(facts.ChannelPresentations.Select(p => (p.Presentation, p.Channels, string.Join(",", p.Labels))),
            stereo.StreamFacts.ChannelPresentations.Select(p => (p.Presentation, p.Channels, string.Join(",", p.Labels))));
    }

    [Fact]
    public async Task ChannelAssignmentsAreAvailableWithoutPcmReconstruction()
    {
        using var input = new MemoryStream(FoundationTests.Fixture("fba_192k_8ch.mlp"));
        var result = await TrueHdVerifier.VerifyAsync(input);
        var highest = result.StreamFacts!.ChannelPresentations.MaxBy(p => p.Presentation)!;
        Assert.Equal(8, highest.Channels);
        Assert.Equal(8, highest.Labels.Count);
        Assert.Contains(ChannelLabel.LFE, highest.Labels);
    }
}
