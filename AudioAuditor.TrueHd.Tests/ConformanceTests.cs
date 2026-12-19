using System.Text.Json;
using AudioAuditor.TrueHd.Parser;
namespace AudioAuditor.TrueHd.Tests;

public sealed class ConformanceTests
{
    [Theory]
    [MemberData(nameof(DecoderTests.Fixtures), MemberType = typeof(DecoderTests), DisableDiscoveryEnumeration = true)]
    public void DiagnosticsAndFifoMatchPinnedReference(string name)
    {
        using var golden = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(DecoderTests.Workspace, "oracle-golden.json")));
        var expected = golden.RootElement.GetProperty("fixtures").GetProperty(name);
        var parser = new TrueHdParser();
        foreach (var frame in FoundationTests.Extract(FoundationTests.Fixture(name), 65536)) parser.Parse(frame);
        var rules = expected.GetProperty("diagnostics").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt64());
        Assert.Equal(string.Join(";", rules.OrderBy(x => x.Key)), string.Join(";", parser.Diagnostics.Counts.OrderBy(x => x.Key)));
        var fifo = expected.GetProperty("fifo");
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(fifo[i].GetProperty("total").GetInt64(), parser.FifoPeaks[i].Total);
            Assert.Equal(fifo[i].GetProperty("stream").GetInt64(), parser.FifoPeaks[i].Stream);
            Assert.Equal(fifo[i].GetProperty("overhead").GetInt64(), parser.FifoPeaks[i].Overhead);
        }
        Assert.Equal(expected.GetProperty("latency").GetInt32(), parser.MaximumLatency);
    }
}
