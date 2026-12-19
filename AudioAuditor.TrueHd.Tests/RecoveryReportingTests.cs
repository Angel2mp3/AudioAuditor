using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Verifier;
using AudioAuditor.TrueHd.Worker;
namespace AudioAuditor.TrueHd.Tests;

public sealed class RecoveryReportingTests
{
    private static byte[] Damaged()
    {
        byte[] bytes = FoundationTests.Fixture("fba_2ch.mlp");
        int offset = 0;
        for (int i = 0; i < 8; i++) offset += 2 * (((bytes[offset] & 15) << 8) | bytes[offset + 1]);
        bytes[offset] ^= 0x10;
        return bytes;
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RecoveredSessionsNeverClaimACompleteSuccessfulStream(bool decode, bool strict)
    {
        var session = new TrueHdSession(new() { Decode = decode, Strict = strict, Presentations = [0], DiagnosticLimit = 0 });
        await foreach (var _ in session.AnalyzeAsync(new MemoryStream(Damaged()))) { }
        var result = session.Result!;
        Assert.False(result.Complete); Assert.Equal(CheckStatus.Failed, result.Conformance);
        Assert.Equal(32, result.Frames);
        Assert.Contains("extract.parity_check_failed", result.ParserDiagnostics.Counts.Keys);
        Assert.Empty(result.ParserDiagnostics.Details); Assert.True(result.ParserDiagnostics.Suppressed > 0);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerPreservesTheIncompleteResultAfterExtractionLoss(bool strict)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mlp");
        try
        {
            await File.WriteAllBytesAsync(path, Damaged());
            var request = new WorkerRequest(WorkerOperation.Decode, path, [0], Strict: strict, DiagnosticLimit: 0);
            var result = await new WorkerClient(typeof(WorkerServer).Assembly.Location).RunAsync(request,
                new(TimeSpan.FromSeconds(30), 512L * 1024 * 1024));
            Assert.False(result.Verification!.Complete);
            Assert.Equal(CheckStatus.Failed, result.Verification.Conformance);
            Assert.Equal(32, result.Verification.Frames);
        }
        finally { File.Delete(path); }
    }
}
