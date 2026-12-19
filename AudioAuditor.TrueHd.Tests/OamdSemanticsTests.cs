using AudioAuditor.TrueHd.AtmosMetadata;
namespace AudioAuditor.TrueHd.Tests;

[Trait("Category", "PublicCI")]
public sealed class OamdSemanticsTests
{
    private static OamdPayload Payload(int objects, int blocks, Action<TestBits> write)
    {
        var body = new TestBits(); body.Write(2, 0); body.Write(3, (uint)(blocks - 1));
        for (int i = 0; i < blocks; i++) body.Write(8, 0);
        body.Write(1, 1); write(body);
        var element = new TestBits(); element.Write(1, 0); element.Append(body); element.Pad(8);
        var bits = new TestBits(); bits.Write(2, 0); bits.Write(5, (uint)(objects - 1));
        bits.Write(1, 1); bits.Write(1, 0); bits.Write(1, 0); bits.Write(4, 1); bits.Write(4, 1);
        int size = element.Length / 8 - 1;
        if (size < 16) { bits.Write(4, (uint)size); bits.Write(1, 0); }
        else { bits.Write(4, (uint)((size >> 4) - 1)); bits.Write(1, 1); bits.Write(4, (uint)(size & 15)); bits.Write(1, 0); }
        bits.Append(element);
        return OamdParser.Read(bits.Bytes);
    }
    private static void FirstBlock(TestBits bits, int gainCode, int gainIndex = 0, int? depth = null)
    {
        bits.Write(1, 0); bits.Write(2, (uint)gainCode);
        if (gainCode == 2) bits.Write(6, (uint)gainIndex);
        bits.Write(1, 1);
        bits.Write(6, 31); bits.Write(6, 31); bits.Write(1, 1); bits.Write(4, 0); bits.Write(1, 0);
        bits.Write(4, 0); bits.Write(2, 0); bits.Write(1, depth.HasValue ? 1u : 0u);
        if (depth.HasValue) { bits.Write(3, 7); bits.Write(2, (uint)depth.Value); }
        bits.Write(1, 0); bits.Write(1, 0);
    }
    [Theory]
    [InlineData(0, .25)]
    [InlineData(1, .5)]
    [InlineData(2, 1.0)]
    [InlineData(3, 2.0)]
    public void DepthFactorUsesTheSpecifiedTable(int index, double expected)
    {
        var info = Payload(1, 1, b => FirstBlock(b, 0, depth: index)).ObjectElement!.Objects[0][0];
        Assert.True(info.Render.UseScreenReference); Assert.Equal(1, info.Render.ScreenFactor);
        Assert.Equal(expected, info.Render.DepthFactor);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreviousGainIncludesInactiveAndInheritedObjects(bool inactive)
    {
        var payload = Payload(3, 1, b =>
        {
            FirstBlock(b, 2, 9);
            if (inactive) { b.Write(1, 1); b.Write(1, 0); } else FirstBlock(b, 3);
            FirstBlock(b, 3);
        });
        int inherited = inactive ? -128 : 6;
        Assert.Equal(new[] { 6, inherited, inherited }, payload.ObjectElement!.Objects.Select(x => x[0].Basic.Gain));
    }
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, -128)]
    [InlineData(2, 6)]
    [InlineData(3, 0)]
    public void FirstObjectGainCodesAndFollowingInheritance(int code, int expected)
    {
        var payload = Payload(2, 1, b => { FirstBlock(b, code, 9); FirstBlock(b, 3); });
        Assert.All(payload.ObjectElement!.Objects, obj => Assert.Equal(expected, obj[0].Basic.Gain));
    }
    [Theory]
    [InlineData(1, 6, .5)]
    [InlineData(2, -128, 1)]
    [InlineData(3, -128, .5)]
    public void PartialBasicInfoUpdatesOnlyTheSelectedFields(int mask, int gain, double priority)
    {
        var payload = Payload(1, 2, b =>
        {
            FirstBlock(b, 2, 9);
            b.Write(1, 0); b.Write(2, 3); b.Write(2, (uint)mask);
            if ((mask & 2) != 0) b.Write(2, 1);
            if ((mask & 1) != 0) { b.Write(1, 0); b.Write(5, 16); }
            b.Write(2, 0); b.Write(1, 0);
        });
        var info = payload.ObjectElement!.Objects[0][1];
        Assert.Equal(gain, info.Basic.Gain); Assert.Equal(priority, info.Basic.Priority);
    }
    [Fact]
    public void ReusedBlockGainUpdatesTheNextObjectsPredictor()
    {
        var payload = Payload(3, 2, b =>
        {
            FirstBlock(b, 2, 9);
            b.Write(1, 0); b.Write(2, 1); b.Write(2, 2); b.Write(6, 4); b.Write(1, 1); b.Write(2, 0); b.Write(1, 0);
            FirstBlock(b, 0);
            b.Write(1, 0); b.Write(2, 2); b.Write(2, 0); b.Write(1, 0);
            FirstBlock(b, 3);
            b.Write(1, 0); b.Write(2, 1); b.Write(2, 3); b.Write(1, 1); b.Write(2, 0); b.Write(1, 0);
        });
        Assert.Equal(11, payload.ObjectElement!.Objects[0][1].Basic.Gain);
        Assert.Equal(0, payload.ObjectElement.Objects[1][1].Basic.Gain);
        Assert.Equal(0, payload.ObjectElement.Objects[2][1].Basic.Gain);
    }
}
