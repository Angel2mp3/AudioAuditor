using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using AudioAuditor.TrueHd.Decoder;
using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Worker;
namespace AudioAuditor.TrueHd.Tests;

public sealed class WorkerTests
{
    private static string AssemblyPath => typeof(WorkerServer).Assembly.Location;
    private static WorkerLimits Limits => new(TimeSpan.FromSeconds(30), 512L * 1024 * 1024);
    private static WorkerRequest Request(WorkerOperation operation) => new(operation, Path.Combine(FoundationTests.FixtureRoot, "fba_2ch.mlp"), [0]);
    [Fact]
    public async Task WorkerProbeRoundTripsPresentationFacts()
    {
        var result = await new WorkerClient(AssemblyPath).RunAsync(Request(WorkerOperation.Probe), Limits);
        Assert.Equal(IdentificationStatus.Identified, result.Probe!.Status);
        Assert.Equal(48000, result.Probe.Header!.FormatInfo.SampleRate);
        Assert.Equal(new[] { 0 }, result.Probe.Header.Presentations.Select(3).Effective);
    }
    [Theory]
    [InlineData(WorkerOperation.Parse)]
    [InlineData(WorkerOperation.Verify)]
    [InlineData(WorkerOperation.Decode)]
    public async Task WorkerUsesBinaryPcmAndReturnsStructuredVerification(WorkerOperation operation)
    {
        using var actual = new MemoryStream(); int units = 0;
        var result = await new WorkerClient(AssemblyPath).RunWithParsedMessagesAsync(Request(operation), Limits, (message, parsed, _) =>
        {
            if (message.Kind == MessageKind.AccessUnit) units++;
            if (message.Kind == MessageKind.Pcm)
            {
                Assert.Equal(WorkerOperation.Decode, operation);
                var pcm = Assert.IsType<PcmBlock>(parsed); byte[] bytes = new byte[pcm.Samples.Length * 4];
                for (int i = 0; i < pcm.Samples.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(i * 4), pcm.Samples.Span[i]);
                actual.Write(bytes);
            }
            else Assert.Null(parsed);
            return ValueTask.CompletedTask;
        });
        Assert.True(result.Verification!.Complete); Assert.Equal(CheckStatus.Passed, result.Verification.Conformance);
        Assert.Equal(operation == WorkerOperation.Decode ? CheckStatus.Passed : CheckStatus.NotPerformed, result.Verification.DecodedLossless);
        Assert.Equal(operation == WorkerOperation.Verify ? 0 : 152, units);
        if (operation == WorkerOperation.Decode) Assert.Equal(DecoderTests.Decode("fba_2ch.mlp")[0], actual.ToArray()); else Assert.Empty(actual.ToArray());
    }
    [Fact]
    public async Task AtmosMetadataCrossesTheWorkerBoundaryWithTiming()
    {
        int metadata = 0, refined = 0;
        var request = new WorkerRequest(WorkerOperation.Decode, Path.Combine(FoundationTests.FixtureRoot, "fba_atmos_dimtrim.mlp"), [3]);
        var result = await new WorkerClient(AssemblyPath).RunAsync(request, Limits, (message, _) =>
        {
            if (message.Kind == MessageKind.Metadata)
            {
                var envelope = message.Json<MetadataMessage>();
                Assert.True(envelope.AccessUnitIndex >= 0);
                foreach (var timed in envelope.TimedObjects)
                {
                    metadata++; if (timed.Payload.Extended != null) refined++;
                    Assert.Equal(timed.Payload.ObjectCount, timed.Payload.GetPositions().Count);
                }
            }
            return ValueTask.CompletedTask;
        });
        Assert.True(result.Verification!.Complete); Assert.True(metadata > 0); Assert.Equal(1, refined);
    }
    [Fact]
    public async Task WorkerEnforcesMemoryAndTimeBudgets()
    {
        var client = new WorkerClient(AssemblyPath); var watch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<WorkerLimitException>(() => client.RunAsync(Request(WorkerOperation.Decode), new(TimeSpan.FromSeconds(30), 1)));
        await Assert.ThrowsAsync<WorkerLimitException>(() => client.RunAsync(Request(WorkerOperation.Decode), new(TimeSpan.FromMilliseconds(1), 512L * 1024 * 1024)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }
    [Fact]
    public async Task LongVerificationKeepsDiagnosticsBoundedUnderTheWorkerMemoryBudget()
    {
        string path = Path.Combine(Path.GetTempPath(), "truehd-streaming-" + Guid.NewGuid() + ".mlp");
        try
        {
            byte[] slice = FoundationTests.Fixture("fba_spliced.mlp");
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                for (int i = 0; i < 32; i++) await file.WriteAsync(slice);
            var result = await new WorkerClient(AssemblyPath).RunAsync(new(WorkerOperation.Verify, path, DiagnosticLimit: 2), Limits);
            Assert.True(result.Verification!.Complete);
            Assert.Equal(512 * 32, result.Verification.ParsedAccessUnits);
            Assert.True(result.Verification.ParserDiagnostics.Details.Count <= 2);
            Assert.True(result.Verification.ParserDiagnostics.Suppressed > 0);
        }
        finally { File.Delete(path); }
    }
    [Fact]
    public async Task CallerCancellationStopsTheActiveWorker()
    {
        using var cancel = new CancellationTokenSource(); int blocks = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new WorkerClient(AssemblyPath).RunAsync(Request(WorkerOperation.Decode), Limits, (message, _) =>
        { if (message.Kind == MessageKind.Pcm) { blocks++; cancel.Cancel(); } return ValueTask.CompletedTask; }, cancel.Token));
        Assert.Equal(1, blocks);
    }
    [Fact]
    public async Task WorkerInputFailuresAndPrematureExitAreReported()
    {
        await Assert.ThrowsAsync<WorkerException>(() => new WorkerClient(AssemblyPath).RunAsync(Request(WorkerOperation.Verify) with { InputPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mlp") }, Limits));
        await Assert.ThrowsAsync<WorkerException>(() => new WorkerClient(typeof(TrueHdProbe).Assembly.Location).RunAsync(Request(WorkerOperation.Verify), Limits));
    }
    [Fact]
    public async Task ProtocolRejectsUnknownVersionsOversizedLengthsAndTruncation()
    {
        using var bytes = new MemoryStream(); await WorkerProtocol.WriteAsync(bytes, MessageKind.Cancel, ReadOnlyMemory<byte>.Empty);
        byte[] header = bytes.ToArray(); header[4] = 2;
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerProtocol.ReadAsync(new MemoryStream(header)).AsTask());
        header[4] = 1; BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), int.MaxValue);
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerProtocol.ReadAsync(new MemoryStream(header)).AsTask());
        await Assert.ThrowsAsync<EndOfStreamException>(() => WorkerProtocol.ReadAsync(new MemoryStream(header[..7])).AsTask());
        using var empty = new MemoryStream(); Assert.Null(await WorkerProtocol.ReadAsync(empty));
    }
    [Fact]
    public void PcmDimensionsAreCheckedBeforeAllocation()
    {
        var descriptor = new PcmDescriptor(0, 48000, int.MaxValue, 0, 0, [], 160, false);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(descriptor, WorkerProtocol.JsonOptions);
        byte[] payload = new byte[4 + json.Length]; BinaryPrimitives.WriteInt32LittleEndian(payload, json.Length); json.CopyTo(payload, 4);
        Assert.Throws<InvalidDataException>(() => new WorkerMessage(MessageKind.Pcm, payload).ReadPcm());
    }
}
