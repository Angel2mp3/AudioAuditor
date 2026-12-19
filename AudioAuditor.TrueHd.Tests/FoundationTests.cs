using System.Buffers.Binary;
using AudioAuditor.TrueHd.Bitstream;
using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Headers;
using AudioAuditor.TrueHd.Presentations;
using AudioAuditor.TrueHd.Reader;

namespace AudioAuditor.TrueHd.Tests;

public sealed class FoundationTests
{
    internal static string RepositoryRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "AudioQualityChecker.csproj"))) directory = directory.Parent;
            return directory?.FullName ?? throw new DirectoryNotFoundException("AudioAuditor source root not found.");
        }
    }
    /// <summary>The pinned reference corpus and oracle. Neither is distributed, so only PublicCI tests run without it.</summary>
    internal static string ReferenceWorkspace => Environment.GetEnvironmentVariable("TRUEHD_REFERENCE_ROOT")
        ?? throw new InvalidOperationException("Set TRUEHD_REFERENCE_ROOT to the pinned reference workspace, or run with --filter Category=PublicCI.");
    internal static string FixtureRoot => Environment.GetEnvironmentVariable("TRUEHD_FIXTURE_ROOT") ??
        Path.GetFullPath(Path.Combine(ReferenceWorkspace, "../truehdd-audioauditor/truehd/tests/assets"));
    internal static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(FixtureRoot, name));
    internal static List<Frame> Extract(byte[] bytes, int chunk, List<Diagnostic>? diagnostics = null)
    {
        var extractor = new FrameExtractor();
        List<Frame> frames = [];
        for (int i = 0; i < bytes.Length; i += chunk)
        {
            extractor.Push(bytes.AsSpan(i, Math.Min(chunk, bytes.Length - i)));
            while (true)
            {
                try { if (!extractor.TryRead(out var frame)) break; frames.Add(frame!); }
                catch (TrueHdException e) { if (diagnostics == null) throw; diagnostics.Add(e.Diagnostic); }
            }
        }
        return frames;
    }
    [Fact]
    [Trait("Category", "PublicCI")]
    public void SignedReadsAndBoundsPreservePosition()
    {
        var reader = new BitReader(new byte[] { 0b10110100, 0xff, 0xff, 0xff, 0xff });
        Assert.Equal(-5, reader.ReadSigned(4));
        Assert.Equal(4u, reader.ReadUnsigned(4));
        Assert.Equal(-1, reader.ReadSigned(32));
        Assert.Throws<TrueHdException>(() => reader.ReadUnsigned(1));
        Assert.Equal(40, reader.Position);
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.Skip(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.ReadUnsigned(33));
    }
    [Theory]
    [InlineData(1, 0b10000000, 0)]
    [InlineData(1, 0b11100000, 3)]
    [InlineData(2, 0b11000000, 1)]
    [InlineData(3, 0b10000000, 0)]
    [InlineData(1, 0b00100000, -1)]
    [InlineData(1, 0b01100000, 4)]
    [Trait("Category", "PublicCI")]
    public void HuffmanCodewords(int table, int encoded, int expected) =>
        Assert.Equal(expected, new BitReader(new byte[] { (byte)encoded }).ReadHuffman(table));
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [Trait("Category", "PublicCI")]
    public void HuffmanDeepestCodeUsesNineBits(int table)
    {
        var reader = new BitReader(new byte[2]);
        Assert.Equal(-7, reader.ReadHuffman(table));
        Assert.Equal(9, reader.Position);
    }
    [Fact]
    [Trait("Category", "PublicCI")]
    public void VariableIntegersRejectExcessGroupsAndOverflow()
    {
        Assert.Equal(2u, new BitReader(new byte[] { 0b01000000 }).ReadVariable(3, 2));
        Assert.Throws<TrueHdException>(() => new BitReader(new byte[] { 0xff }).ReadVariable(3, 1));
        Assert.Throws<TrueHdException>(() => new BitReader(Enumerable.Repeat((byte)255, 20).ToArray()).ReadVariable(8, 16));
    }
    [Fact]
    [Trait("Category", "PublicCI")]
    public void DiagnosticsSuppressDetailsButKeepAllCounts()
    {
        var collection = new DiagnosticCollection(2);
        for (int i = 0; i < 10000; i++) collection.Add(new("extract.skipped_bytes", Severity.Error, "Skipped input.", i));
        Assert.Equal(2, collection.Details.Count);
        Assert.Equal(10000, collection.Counts["extract.skipped_bytes"]);
        Assert.Equal(9998, collection.Suppressed);
        Assert.True(collection.HasErrors);
    }
    [Theory]
    [InlineData("fba_2ch.mlp", 152, StreamFormat.Fba)]
    [InlineData("fba_atmos_cbi.mlp", 136, StreamFormat.Fba)]
    [InlineData("fbb_6ch.mlp", 88, StreamFormat.Fbb)]
    [InlineData("fbb_copy.mlp", 88, StreamFormat.Fbb)]
    public void FixturesExtractIdenticallyAtEveryChunkBoundary(string name, int count, StreamFormat format)
    {
        byte[] bytes = Fixture(name);
        var whole = Extract(bytes, 65536);
        Assert.Equal(count, whole.Count);
        foreach (int chunk in new[] { 1, 2, 7, 29, 31, 512 })
        {
            var split = Extract(bytes, chunk);
            Assert.Equal(count, split.Count);
            for (int i = 0; i < count; i++)
            {
                Assert.Equal(whole[i].Offset, split[i].Offset);
                Assert.Equal(i, split[i].Index);
                Assert.Equal(whole[i].Data.ToArray(), split[i].Data.ToArray());
            }
        }
        var header = MajorSyncHeader.Read(whole[0]);
        Assert.Equal(format, header.Format);
        Assert.Equal(48000, header.FormatInfo.SampleRate);
        Assert.Equal(40, header.FormatInfo.SamplesPerAccessUnit);
        Assert.Equal(bytes.Length, whole.Sum(f => f.Data.Length));
    }
    [Fact]
    public void AllRestrictedFixturesArePresentAndExtractCompletely()
    {
        string[] expected = ["fba_2ch", "fba_176k", "fba_192k", "fba_192k_8ch", "fba_atmos_cbi", "fba_atmos_dimtrim",
            "fba_atmos_obj", "fba_spliced", "fbb_6ch", "fbb_6ch_single", "fbb_copy", "fbb_spliced"];
        foreach (string name in expected)
        {
            byte[] bytes = Fixture(name + ".mlp");
            List<Diagnostic> diagnostics = [];
            var frames = Extract(bytes, 7, diagnostics);
            Assert.NotEmpty(frames);
            Assert.Empty(diagnostics);
            Assert.Equal(bytes.Length, frames.Sum(f => f.Data.Length));
            foreach (var frame in frames.Where(f => f.IsMajorSync)) MajorSyncHeader.Read(frame);
        }
    }
    [Fact]
    public void TimestampSurvivesFragmentedFirstFrameAndIsNotReused()
    {
        byte[] prefix = [1, 0x10, 0, 2, 0, 0x34, 0, 0x56, 0, 0x23, 0, 0, 0, 4, 0x80, 0];
        byte[] data = [.. prefix, .. Fixture("fba_2ch.mlp")];
        foreach (int chunk in new[] { 1, 7, 30, 64, 65536 })
        {
            var frames = Extract(data, chunk);
            Assert.Equal(16, frames[0].Offset);
            Assert.Equal(new Timestamp(2, 34, 56, 23, 0, 1, false, 0, false), frames[0].Timestamp);
            Assert.All(frames.Skip(1), frame => Assert.Null(frame.Timestamp));
        }
        prefix[2] = 0xa0;
        Assert.Null(Timestamp.TryRead(prefix));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LockedFailuresAreReportedOnceAndRecover(bool mismatch)
    {
        var original = Extract(Fixture("fba_2ch.mlp"), 65536);
        byte[] bad = (mismatch ? original[0] : original[1]).Data.ToArray();
        if (mismatch) bad[20] = (byte)(0x20 | (bad[20] & 15)); else bad[0] ^= 0x10;
        byte[] bytes = [.. original[0].Data.Span, .. bad, .. original[0].Data.Span];
        foreach (int chunk in new[] { 1, 7, 65536 })
        {
            List<Diagnostic> diagnostics = [];
            var frames = Extract(bytes, chunk, diagnostics);
            Assert.Single(diagnostics);
            Assert.Equal(mismatch ? "extract.substream_mismatch" : "extract.parity_check_failed", diagnostics[0].Rule);
            Assert.Equal(2, frames.Count);
            Assert.Equal(original[0].Data.Length + bad.Length, frames[1].Offset);
        }
    }
    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(15)]
    public void InvalidSubstreamCountsCannotIndexPhysicalState(int count)
    {
        var frame = Extract(Fixture("fba_2ch.mlp"), 65536)[0];
        byte[] bad = frame.Data.ToArray();
        bad[20] = (byte)((count << 4) | (bad[20] & 15));
        BinaryPrimitives.WriteUInt16BigEndian(bad.AsSpan(30), Checksums.MajorSync(bad.AsSpan(4, 26)));
        List<Diagnostic> diagnostics = [];
        Assert.Empty(Extract(bad, 7, diagnostics));
        Assert.Equal("sync.invalid_substream_count", Assert.Single(diagnostics).Rule);
    }
    [Fact]
    public void ZeroLengthFrameMakesProgressAndBufferIsBounded()
    {
        byte[] bad = Extract(Fixture("fba_2ch.mlp"), 65536)[0].Data.ToArray();
        bad[0] &= 0xf0; bad[1] = 0;
        List<Diagnostic> diagnostics = [];
        Assert.Empty(Extract(bad, 1, diagnostics));
        Assert.Single(diagnostics);
        var extractor = new FrameExtractor();
        Assert.Throws<ArgumentException>(() => extractor.Push(new byte[131073]));
        for (int i = 0; i < 100; i++)
        {
            extractor.Push(new byte[65536]);
            Assert.False(extractor.TryRead(out _));
            Assert.InRange(extractor.BufferedBytes, 0, 23);
        }
    }
    [Fact]
    [Trait("Category", "PublicCI")]
    public void PresentationMapsRespectSyntaxCopiesAndFallbacks()
    {
        var fbb = new PresentationMap(true, 0x05, 15);
        Assert.Equal(PresentationKind.Invalid, fbb.Get(1).Kind);
        Assert.Equal(new[] { 0 }, fbb.Select(3).Effective);
        Assert.Equal((byte)1, fbb.Select(3).SubstreamMask);
        var fba = new PresentationMap(false, 0x14, 0);
        Assert.Equal(PresentationKind.CopyOf, fba.Get(1).Kind);
        Assert.Equal(new[] { 0 }, fba.Select(1, 2).Effective);
        var layered = new PresentationMap(true, 0x0c, 0);
        Assert.Equal(PresentationKind.DownmixOf, layered.Get(0).Kind);
        Assert.Equal(new[] { 0, 1 }, layered.Select(0, 3).Effective);
        Assert.Equal((byte)3, layered.Select(0, 3).SubstreamMask);
        Assert.Throws<ArgumentOutOfRangeException>(() => layered.Select(4));
    }
    [Fact]
    public async Task ProbeIsBoundedCancellableAndLeavesStreamOpen()
    {
        using var stream = new MemoryStream(Fixture("fba_2ch.mlp"));
        Assert.Equal(IdentificationStatus.LimitReached, (await TrueHdProbe.IdentifyAsync(stream, 8)).Status);
        Assert.Equal(8, stream.Position);
        stream.Position = 0;
        Assert.Equal(IdentificationStatus.Identified, (await TrueHdProbe.IdentifyAsync(stream)).Status);
        Assert.True(stream.CanRead);
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TrueHdProbe.IdentifyAsync(stream, cancellationToken: canceled.Token));
    }
    [Fact]
    public async Task ProbeDistinguishesUnrecognizedAndTruncatedStreams()
    {
        using var random = new MemoryStream(new byte[100]);
        Assert.Equal(IdentificationStatus.NotRecognized, (await TrueHdProbe.IdentifyAsync(random)).Status);
        using var partial = new MemoryStream(Fixture("fba_2ch.mlp")[..40]);
        Assert.Equal(IdentificationStatus.Truncated, (await TrueHdProbe.IdentifyAsync(partial)).Status);
    }
    [Fact]
    public async Task StreamingRejectsSkippedAndTrailingInputButAllowsTimestamp()
    {
        byte[] bytes = Fixture("fba_2ch.mlp");
        foreach (byte[] prefix in new[] { Array.Empty<byte>(), new byte[] { 0 }, new byte[] { 1, 0x10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 4, 0x80, 0 } })
        {
            var diagnostics = new DiagnosticCollection();
            using var input = new MemoryStream([.. prefix, .. bytes]);
            int count = 0;
            await foreach (var _ in Reader.StreamReader.ReadFramesAsync(input, diagnostics)) count++;
            Assert.Equal(152, count);
            Assert.Equal(prefix.Length == 1, diagnostics.HasErrors);
            Assert.True(input.CanRead);
        }
        var trailing = new DiagnosticCollection();
        using var truncated = new MemoryStream(bytes[..^1]);
        await foreach (var _ in Reader.StreamReader.ReadFramesAsync(truncated, trailing)) { }
        Assert.Contains(trailing.Details, d => d.Rule == "extract.trailing_bytes");
    }
}
