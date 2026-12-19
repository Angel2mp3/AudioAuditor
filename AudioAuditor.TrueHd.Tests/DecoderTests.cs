using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using AudioAuditor.TrueHd.Decoder;
using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Parser;
namespace AudioAuditor.TrueHd.Tests;

public sealed class DecoderTests
{
    internal static string Workspace => FoundationTests.ReferenceWorkspace;
    public static IEnumerable<object[]> Fixtures() => Directory.EnumerateFiles(FoundationTests.FixtureRoot, "*.mlp").Order().Select(p => new object[] { Path.GetFileName(p) });
    internal static Dictionary<int, byte[]> Decode(string name, int[]? requested = null)
    {
        var parser = new TrueHdParser(); var decoder = new TrueHdDecoder(); Dictionary<int, MemoryStream> output = [];
        foreach (var frame in FoundationTests.Extract(FoundationTests.Fixture(name), 65536))
            foreach (var block in decoder.Decode(parser.Parse(frame), requested ?? [0, 1, 2, 3]))
            {
                if (!output.TryGetValue(block.Presentation, out var stream)) output[block.Presentation] = stream = new();
                foreach (int value in block.Samples.Span)
                {
                    byte[] bytes = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(bytes, value); stream.Write(bytes);
                }
            }
        Assert.Equal(0, decoder.LosslessCheckFailures);
        return output.ToDictionary(x => x.Key, x => x.Value.ToArray());
    }
    [Theory]
    [MemberData(nameof(Fixtures), DisableDiscoveryEnumeration = true)]
    public void PcmMatchesEveryPinnedPresentationDigest(string name)
    {
        using var golden = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Workspace, "oracle-golden.json")));
        var expected = golden.RootElement.GetProperty("fixtures").GetProperty(name).GetProperty("presentations");
        var actual = Decode(name);
        Assert.Equal(expected.GetArrayLength(), actual.Count);
        foreach (var p in expected.EnumerateArray())
        {
            byte[] bytes = actual[p.GetProperty("index").GetInt32()];
            ulong hash = 0xcbf29ce484222325;
            foreach (byte value in bytes) hash = unchecked((hash ^ value) * 0x100000001b3);
            Assert.Equal(p.GetProperty("digest").GetString(), hash.ToString("X16"));
            Assert.Equal(p.GetProperty("samples").GetInt32() * p.GetProperty("channels").GetInt32() * 4, bytes.Length);
        }
    }
    [Theory]
    [MemberData(nameof(Fixtures), DisableDiscoveryEnumeration = true)]
    [Trait("Category", "Compatibility")]
    public async Task PcmIsByteIdenticalToPinnedRustReference(string name)
    {
        string executable = Path.Combine(Workspace, "tools/reference-oracle/target/debug/truehd-reference-oracle" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        Assert.True(File.Exists(executable), "Build the pinned development reference oracle before compatibility tests.");
        var actual = Decode(name);
        foreach (var pair in actual)
        {
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            start.ArgumentList.Add("pcm"); start.ArgumentList.Add(Path.Combine(FoundationTests.FixtureRoot, name)); start.ArgumentList.Add(pair.Key.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var process = Process.Start(start)!;
            using var expected = new MemoryStream();
            var errors = process.StandardError.ReadToEndAsync();
            await process.StandardOutput.BaseStream.CopyToAsync(expected);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(process.ExitCode == 0, await errors);
            Assert.Equal(expected.ToArray(), pair.Value);
        }
    }
    [Fact]
    public void ResetRequiresMajorSyncAndCanceledDecodeDoesNotAdvance()
    {
        var frames = FoundationTests.Extract(FoundationTests.Fixture("fba_2ch.mlp"), 65536); var parser = new TrueHdParser(); var decoder = new TrueHdDecoder();
        var first = parser.Parse(frames[0]); decoder.Decode(first, [0]);
        var second = parser.Parse(frames[1]); using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => decoder.Decode(second, [0], cancellation.Token));
        var block = Assert.Single(decoder.Decode(second, [0])); Assert.Equal(40, block.SamplePosition);
        decoder.ResetForNextMajorSync(); Assert.Throws<TrueHdException>(() => decoder.Decode(second, [0]));
    }
    [Fact]
    public void PresentationFallbackAndCopySelectionsPreservePcm()
    {
        var all = Decode("fba_2ch.mlp");
        Assert.Equal(all[0], Decode("fba_2ch.mlp", [1])[0]);
        Assert.Equal(all[0], Decode("fba_2ch.mlp", [3])[0]);
        var mlp = Decode("fbb_6ch.mlp"); Assert.Equal(mlp[1], Decode("fbb_6ch.mlp", [3])[1]);
    }
}
