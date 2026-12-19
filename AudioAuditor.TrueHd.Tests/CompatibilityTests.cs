using System.Security.Cryptography;
using System.Text.Json;
using AudioAuditor.TrueHd.AtmosMetadata;
using AudioAuditor.TrueHd.Decoder;
using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Parser;
using AudioAuditor.TrueHd.Presentations;
namespace AudioAuditor.TrueHd.Tests;

public sealed class CompatibilityTests
{
    [Fact]
    public void FixtureHashesMatchThePinnedManifest()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(DecoderTests.Workspace, "fixture-manifest.json")));
        Assert.Equal("b0e6d8f8b3bcb06c69de6e0d2a1805d8823be0c9", manifest.RootElement.GetProperty("reference").GetString());
        foreach (var fixture in manifest.RootElement.GetProperty("fixtures").EnumerateArray())
        {
            byte[] bytes = FoundationTests.Fixture(fixture.GetProperty("name").GetString()!);
            Assert.Equal(fixture.GetProperty("bytes").GetInt32(), bytes.Length);
            Assert.Equal(fixture.GetProperty("sha256").GetString(), Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }
    }
    [Theory]
    [MemberData(nameof(DecoderTests.Fixtures), MemberType = typeof(DecoderTests), DisableDiscoveryEnumeration = true)]
    public void NormalizedMetadataAndTimingMatchPinnedReference(string name)
    {
        using var golden = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(DecoderTests.Workspace, "oracle-golden.json")));
        var expected = golden.RootElement.GetProperty("fixtures").GetProperty(name).GetProperty("metadata");
        var parser = new TrueHdParser(); int payloadIndex = 0;
        foreach (var frame in FoundationTests.Extract(FoundationTests.Fixture(name), 65536))
        {
            var unit = parser.Parse(frame); var extra = EvolutionParser.Read(unit, parser.Diagnostics);
            if (extra.Evolution == null) continue;
            foreach (var payload in extra.Evolution.Payloads)
            {
                var metadata = payload.ObjectMetadata; if (metadata == null) continue;
                var reference = expected[payloadIndex++];
                Assert.Equal(reference.GetProperty("frame").GetInt64(), frame.Index);
                Assert.Equal(reference.GetProperty("offset").GetUInt32(), payload.SampleOffset ?? 0);
                Assert.Equal(reference.GetProperty("objects").GetInt32(), metadata.ObjectCount);
                Assert.Equal(reference.GetProperty("trim").GetBoolean(), metadata.Trim != null);
                Assert.Equal(reference.GetProperty("extended").GetBoolean(), metadata.Extended != null);
                Assert.Equal(reference.GetProperty("headphones").GetBoolean(), metadata.Headphones != null);
                Assert.Equal(reference.GetProperty("description").GetBoolean(), metadata.Description != null);
                Assert.Equal(reference.GetProperty("bed").GetBoolean(), metadata.Bed != null);
                var positions = metadata.GetPositions(); var rp = reference.GetProperty("positions");
                Assert.Equal(rp.GetArrayLength(), positions.Count);
                for (int obj = 0; obj < positions.Count; obj++)
                {
                    Assert.Equal(rp[obj].GetArrayLength(), positions[obj].Count);
                    for (int block = 0; block < positions[obj].Count; block++)
                    {
                        Assert.Equal(rp[obj][block][0].GetDouble(), positions[obj][block].X, 12);
                        Assert.Equal(rp[obj][block][1].GetDouble(), positions[obj][block].Y, 12);
                        Assert.Equal(rp[obj][block][2].GetDouble(), positions[obj][block].Z, 12);
                    }
                }
            }
        }
        Assert.Equal(expected.GetArrayLength(), payloadIndex);
    }
    [Fact]
    public void DeterministicPayloadMutationsAndTruncationsRemainBoundedTypedFailures()
    {
        var original = FoundationTests.Extract(FoundationTests.Fixture("fba_atmos_cbi.mlp"), 65536)[0];
        var random = new Random(81273);
        for (int attempt = 0; attempt < 512; attempt++)
        {
            byte[] bytes = original.Data.ToArray();
            int index = random.Next(34, bytes.Length); bytes[index] ^= (byte)(1 << random.Next(8));
            var parser = new TrueHdParser(new DiagnosticCollection(2)); var decoder = new TrueHdDecoder(new DiagnosticCollection(2));
            try
            {
                var unit = parser.Parse(original with { Data = bytes });
                decoder.Decode(unit, [0, 1, 2, 3]); EvolutionParser.Read(unit, parser.Diagnostics);
            }
            catch (TrueHdException) { }
        }
        for (int length = 0; length < original.Data.Length; length += 7)
        {
            Assert.Throws<TrueHdException>(() => new TrueHdParser().Parse(original with { Data = original.Data[..length] }));
        }
    }
    [Fact]
    public void PresentationClaimsCannotReferenceUnallocatedSubstreamState()
    {
        var first = FoundationTests.Extract(FoundationTests.Fixture("fba_2ch.mlp"), 65536)[0];
        var unit = new TrueHdParser().Parse(first);
        var impossible = unit with { Header = unit.Header with { Presentations = new PresentationMap(false, 0xfc, 3) } };
        var error = Assert.Throws<TrueHdException>(() => new TrueHdDecoder().Decode(impossible, [3]));
        Assert.Equal("decode.invalid_presentation", error.Diagnostic.Rule);
    }
}
