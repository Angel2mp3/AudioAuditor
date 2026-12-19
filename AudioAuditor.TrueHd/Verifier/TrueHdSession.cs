using System.Runtime.CompilerServices;
using AudioAuditor.TrueHd.AtmosMetadata;
using AudioAuditor.TrueHd.Decoder;
using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Headers;
using AudioAuditor.TrueHd.Parser;
namespace AudioAuditor.TrueHd.Verifier;

public sealed record AnalysisOptions
{
    public bool Decode { get; init; }
    public bool Strict { get; init; }
    public int[] Presentations { get; init; } = [3];
    public int DiagnosticLimit { get; init; } = 1024;
    public ReadOnlyMemory<byte>? ProtectionKey { get; init; }
}
public sealed record AnalysisUnit(AccessUnit AccessUnit, ExtraDataResult ExtraData, IReadOnlyList<PcmBlock> Pcm);
public sealed record DiagnosticReport(IReadOnlyList<Diagnostic> Details, IReadOnlyDictionary<string, long> Counts, long Suppressed);
public sealed record VerificationResult(bool Complete, CheckStatus Conformance, CheckStatus DecodedLossless, CheckStatus EvolutionPrimary,
    long Frames, long ParsedAccessUnits, long DecodedLosslessChecks, long DecodedLosslessFailures, MajorSyncHeader? Header,
    IReadOnlyList<FifoPeak> FifoPeaks, int MaximumLatency, long MaximumDataRate,
    DiagnosticReport ParserDiagnostics, DiagnosticReport DecoderDiagnostics, IReadOnlyList<string> ChecksNotPerformed)
{
    public StreamFacts? StreamFacts { get; init; }
}

/// <summary>A single-use sequential analysis session with bounded diagnostic retention.</summary>
public sealed class TrueHdSession
{
    private readonly AnalysisOptions options;
    private int used;
    public DiagnosticCollection ParserDiagnostics { get; }
    public DiagnosticCollection DecoderDiagnostics { get; }
    public VerificationResult? Result { get; private set; }
    public TrueHdSession(AnalysisOptions? options = null)
    {
        this.options = options ?? new();
        if (this.options.Presentations.Length == 0 || this.options.Presentations.Any(x => x is < 0 or > 3))
            throw new ArgumentException("Select presentations from 0 through 3.", nameof(options));
        this.options = this.options with { Presentations = (int[])this.options.Presentations.Clone() };
        ParserDiagnostics = new(this.options.DiagnosticLimit); DecoderDiagnostics = new(this.options.DiagnosticLimit);
    }
    public async IAsyncEnumerable<AnalysisUnit> AnalyzeAsync(Stream input, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref used, 1) != 0) throw new InvalidOperationException("An analysis session can process only one stream.");
        var parser = new TrueHdParser(ParserDiagnostics); var decoder = new TrueHdDecoder(DecoderDiagnostics, options.Strict);
        var streamFacts = new StreamFactsCollector();
        bool recovering = false, complete = true;
        long frames = 0, parsed = 0; MajorSyncHeader? firstHeader = null;
        FifoPeak[] peaks = Enumerable.Range(0, 5).Select(_ => new FifoPeak(0, 0, 0)).ToArray();
        int maxLatency = 0; long maxRate = 0;
        CheckStatus primary = CheckStatus.Absent;
        SortedSet<string> notPerformed = new(StringComparer.Ordinal);
        long previousErrors = 0;
        await foreach (var frame in Reader.StreamReader.ReadFramesAsync(input, ParserDiagnostics, cancellationToken).ConfigureAwait(false))
        {
            frames++;
            long errors = ParserDiagnostics.Counts.Where(x => x.Key.StartsWith("extract.", StringComparison.Ordinal)).Sum(x => x.Value);
            if (errors != previousErrors) { parser.ResetForNextMajorSync(); decoder.ResetForNextMajorSync(); recovering = true; complete = false; }
            previousErrors = errors;
            if (recovering && !frame.IsMajorSync) continue;
            AnalysisUnit? result = null;
            try
            {
                var unit = parser.Parse(frame, cancellationToken);
                var extra = EvolutionParser.Read(unit, ParserDiagnostics, options.ProtectionKey, cancellationToken);
                firstHeader ??= unit.Header; parsed++;
                if (extra.Evolution != null)
                {
                    var status = extra.Evolution.PrimaryStatus;
                    if (status == CheckStatus.Failed) primary = CheckStatus.Failed;
                    else if (primary != CheckStatus.Failed && status == CheckStatus.NotPerformed) primary = CheckStatus.NotPerformed;
                    else if (primary is CheckStatus.Absent && status == CheckStatus.Passed) primary = CheckStatus.Passed;
                    if (status == CheckStatus.NotPerformed) notPerformed.Add("evolution.primary_protection");
                    if (!extra.Evolution.SecondaryProtection.IsEmpty) notPerformed.Add("evolution.secondary_protection");
                }
                if (unit.Segments.Any(s => s.Blocks.Any(b => b.Parameters.ErrorProtection))) notPerformed.Add("block.header_crc");
                IReadOnlyList<PcmBlock> pcm = options.Decode ? decoder.Decode(unit, options.Presentations, cancellationToken, extra) : [];
                streamFacts.Observe(unit, extra);
                recovering = false;
                for (int i = 0; i < 5; i++) if (parser.FifoPeaks[i].Total > peaks[i].Total) peaks[i] = parser.FifoPeaks[i];
                maxLatency = Math.Max(maxLatency, parser.MaximumLatency); maxRate = Math.Max(maxRate, parser.MaximumDataRate);
                result = new(unit, extra, pcm);
            }
            catch (TrueHdException error)
            {
                bool decodeError = error.Diagnostic.Rule.StartsWith("decode.", StringComparison.Ordinal) || error.Diagnostic.Rule == "restart_header.lossless_check_mismatch";
                var collection = decodeError ? DecoderDiagnostics : ParserDiagnostics;
                // Strict decoder warnings are already recorded before the exception is raised.
                if (!error.Reported) collection.Add(error.Diagnostic);
                parser.ResetForNextMajorSync(); decoder.ResetForNextMajorSync(); recovering = true; complete = false;
            }
            if (result != null) yield return result;
        }
        if (ParserDiagnostics.HasErrors) complete = false;
        if (!options.Decode || decoder.LosslessChecksPerformed == 0) notPerformed.Add("decode.lossless_check");
        var threshold = options.Strict ? Severity.Warning : Severity.Error;
        Result = new(complete, ParserDiagnostics.Total != 0 && ParserDiagnostics.MaximumSeverity >= threshold ? CheckStatus.Failed : parsed == 0 ? CheckStatus.Failed : CheckStatus.Passed,
            !options.Decode || decoder.LosslessChecksPerformed == 0 ? CheckStatus.NotPerformed : decoder.LosslessCheckFailures != 0 ? CheckStatus.Failed : CheckStatus.Passed,
            primary, frames, parsed, decoder.LosslessChecksPerformed, decoder.LosslessCheckFailures, firstHeader, Array.AsReadOnly(peaks), maxLatency, maxRate,
            Report(ParserDiagnostics), Report(DecoderDiagnostics), Array.AsReadOnly(notPerformed.ToArray())) { StreamFacts = streamFacts.Snapshot() };
    }
    private static DiagnosticReport Report(DiagnosticCollection collection) => new(collection.Details, collection.Counts, collection.Suppressed);
}

public static class TrueHdVerifier
{
    public static async Task<VerificationResult> VerifyAsync(Stream stream, AnalysisOptions? options = null, CancellationToken cancellationToken = default)
    {
        var session = new TrueHdSession(options);
        await foreach (var _ in session.AnalyzeAsync(stream, cancellationToken).ConfigureAwait(false)) { }
        return session.Result!;
    }
}
