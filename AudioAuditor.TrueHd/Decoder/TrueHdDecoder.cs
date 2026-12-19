using AudioAuditor.TrueHd.AtmosMetadata;
using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Parser;
namespace AudioAuditor.TrueHd.Decoder;

public sealed record TimedObjectMetadata(long SamplePosition, uint EvolutionSampleOffset, OamdPayload Payload);
public sealed record PcmBlock(int Presentation, int SampleRate, int Channels, long SamplePosition, int OutputTiming,
    IReadOnlyList<ChannelLabel> ChannelLabels, ReadOnlyMemory<int> Samples, bool IsDuplicate,
    IReadOnlyList<TimedObjectMetadata> Metadata);

/// <summary>Managed integer PCM reconstruction over parsed access units.</summary>
public sealed class TrueHdDecoder
{
    private sealed class SubstreamState
    {
        public bool Initialized;
        public int[,,] History = new int[2, 16, 8];
        public int[] Recorrelated = new int[160 * 16], Output = new int[160 * 16], Dither = new int[256];
        public int Timing, LosslessAccum, LosslessAu, PreviousLossless, Decoded;
        public uint Seed, OutputBits;
        public long Samples;
        public BlockParameters? Parameters;
    }
    private SubstreamState[] states = Enumerable.Range(0, 4).Select(_ => new SubstreamState()).ToArray();
    private AccessUnit current = null!;
    private int substream;
    private bool requiresMajorSync = true;
    public DiagnosticCollection Diagnostics { get; }
    public bool Strict { get; }
    public long LosslessChecksPerformed { get; private set; }
    public long LosslessCheckFailures { get; private set; }
    public TrueHdDecoder(DiagnosticCollection? diagnostics = null, bool strict = false) { Diagnostics = diagnostics ?? new(); Strict = strict; }
    public void ResetForNextMajorSync()
    {
        states = Enumerable.Range(0, 4).Select(_ => new SubstreamState()).ToArray();
        requiresMajorSync = true;
    }
    public IReadOnlyList<PcmBlock> Decode(AccessUnit unit, int[] requested, CancellationToken cancellationToken = default, ExtraDataResult? extraData = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        current = unit;
        if (requiresMajorSync && !unit.Frame.IsMajorSync) throw Error("access_unit.missing_initial_sync", "A major sync is required after decoder reset.");
        var selection = unit.Header.Presentations.Select(requested);
        if ((selection.SubstreamMask >> unit.Segments.Count) != 0 || selection.Effective.Any(i => i >= unit.Segments.Count))
            throw Error("decode.invalid_presentation", "Presentation references an unavailable substream.");
        int count = unit.Header.FormatInfo.SamplesPerAccessUnit;
        bool duplicateTiming = false, duplicateSamples = false;
        int[] combined = new int[160 * 16];
        for (substream = 0; substream < unit.Header.Substreams; substream++)
        {
            if (((selection.SubstreamMask >> substream) & 1) == 0) continue;
            var ss = states[substream]; ss.Decoded = 0; ss.LosslessAu = 0; ss.OutputBits = 0;
            bool output = selection.Effective.Contains(substream);
            foreach (var block in unit.Segments[substream].Blocks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var p = block.Parameters;
                if (ss.Decoded + p.BlockSize > count) throw Error("decode.sample_capacity_exceeded", "Decoded block exceeds its access-unit capacity.");
                if (block.Restart != null)
                {
                    var restart = block.Restart;
                    bool branch = ss.Initialized && (unit.HasValidBranch || unit.HasInvalidBranch);
                    bool check = substream switch { 0 => true, 1 => (unit.Header.SubstreamInfo & 8) != 0 || (unit.Header.SubstreamInfo & 0x60) == 0x20, 2 => (unit.Header.SubstreamInfo & 0x40) != 0, 3 => (unit.Header.SubstreamInfo & 0x80) != 0, _ => false };
                    if (ss.Initialized && output && check && !branch)
                    {
                        int value = ss.LosslessAccum; value ^= value >> 16; value ^= value >> 8; value &= 255;
                        LosslessChecksPerformed++;
                        if (value != restart.LosslessCheck)
                        {
                            LosslessCheckFailures++;
                            Warn("restart_header.lossless_check_mismatch", "Decoded lossless check failed.");
                        }
                    }
                    duplicateTiming |= ss.Initialized && ss.Timing == restart.OutputTiming;
                    ss.History = new int[2, 16, 8]; ss.Seed = restart.DitherSeed; ss.LosslessAccum = 0;
                    ss.Timing = restart.OutputTiming; ss.Initialized = true;
                }
                else if (ss.Decoded == 0) ss.Timing = (ss.Timing + count) & 65535;
                if (!ss.Initialized) throw Error("access_unit.missing_initial_sync", "Substream decoder has no restart state.");
                for (int type = 0; type < 2; type++) for (int ch = 0; ch < 16; ch++) if (p.NewFilterStates[type, ch])
                    for (int tap = 0; tap < 8; tap++) ss.History[type, ch, tap] = p.FilterStates[type, ch, tap];
                Recorrelate(ss, p, block.Residuals.Span, cancellationToken);
                ss.Parameters = p;
                if (output)
                {
                    int mask = unit.Header.Presentations.Get(substream).SubstreamMask;
                    for (int i = 0; i <= substream; i++) if (((mask >> i) & 1) != 0)
                    {
                        var lower = states[i]; var lp = lower.Parameters!;
                        for (int sample = 0; sample < p.BlockSize; sample++) for (int ch = lp.Min; ch <= lp.Max; ch++)
                            combined[(ss.Decoded + sample) * 16 + ch] = lower.Recorrelated[(ss.Decoded + sample) * 16 + ch];
                    }
                    Rematrix(ss, p, combined, block.BypassedLsbs.Span, count, cancellationToken);
                }
                ss.Decoded += p.BlockSize;
            }
            if (output)
            {
                if (ss.OutputBits >> ss.Parameters!.MaxBits != 0) Warn("decode.outputs_exceed_max_bits", "PCM output exceeds its declared maximum precision.");
                duplicateSamples |= duplicateTiming && ss.LosslessAu == ss.PreviousLossless;
                ss.PreviousLossless = ss.LosslessAu;
            }
        }
        var metadata = selection.Effective.Contains(3) ? (extraData ?? EvolutionParser.Read(unit, Diagnostics, cancellationToken: cancellationToken)).Evolution : null;
        List<PcmBlock> result = [];
        foreach (int index in selection.Effective)
        {
            var ss = states[index]; var p = ss.Parameters!;
            int channels = p.MatrixMax + 1, valid = count - unit.Segments[index].ZeroSamples;
            if (valid < 0 || valid > count) throw Error("decode.sample_capacity_exceeded", "Invalid PCM trim count.");
            int[] pcm = new int[valid * channels];
            for (int sample = 0; sample < valid; sample++) Array.Copy(ss.Output, sample * 16, pcm, sample * channels, channels);
            List<TimedObjectMetadata> objects = [];
            if (index == 3 && metadata != null) foreach (var payload in metadata.Payloads) if (payload.ObjectMetadata != null)
                objects.Add(new(checked(ss.Samples + (payload.SampleOffset ?? 0) + (payload.ObjectMetadata.ObjectElement?.Update.SampleOffset ?? 0)), payload.SampleOffset ?? 0, payload.ObjectMetadata));
            result.Add(new(index, unit.Header.FormatInfo.SampleRate, channels, ss.Samples, ss.Timing,
                Decoder.ChannelLabels.Get(unit.Header, index, channels), pcm, duplicateTiming && duplicateSamples, objects.AsReadOnly()));
            ss.Samples = checked(ss.Samples + valid);
        }
        requiresMajorSync = false;
        return result.AsReadOnly();
    }
    private void Recorrelate(SubstreamState ss, BlockParameters p, ReadOnlySpan<int> residuals, CancellationToken ct)
    {
        long maximum = p.Sync == 0x31ec ? 1L << 31 : 1L << 23;
        for (int ch = p.Min; ch <= p.Max; ch++)
        {
            ct.ThrowIfCancellationRequested();
            int[,] history = new int[2, 168];
            for (int type = 0; type < 2; type++) for (int tap = 0; tap < 8; tap++) history[type, 160 + tap] = ss.History[type, ch, tap];
            long quantMask = ~((1 << p.Quantization[ch]) - 1);
            for (int sample = 0; sample < p.BlockSize; sample++)
            {
                long acc = 0;
                for (int type = 0; type < 2; type++) for (int tap = 0; tap < p.FilterOrder[type, ch]; tap++)
                    acc = unchecked(acc + (long)p.FilterCoefficients[type, ch, tap] * history[type, 160 - sample + tap]);
                long prediction = acc >> p.FilterQ[0, ch];
                long fir = residuals[sample * 16 + ch] + (prediction & quantMask), iir = fir - prediction;
                if (fir >= maximum || fir < -maximum) throw Error(fir >= maximum ? "decode.recorrelator_positive_saturation" : "decode.recorrelator_negative_saturation", "Reconstructed sample exceeds its precision.");
                if (iir >= maximum || iir < -maximum) throw Error(p.Sync == 0x31ec ? "decode.filter_b_input_too_wide32" : "decode.filter_b_input_too_wide24", "Filter B input exceeds its precision.");
                history[0, 159 - sample] = (int)fir; history[1, 159 - sample] = (int)iir;
                ss.Recorrelated[(ss.Decoded + sample) * 16 + ch] = (int)fir;
            }
            for (int type = 0; type < 2; type++) for (int tap = 0; tap < 8; tap++) ss.History[type, ch, tap] = history[type, 160 - p.BlockSize + tap];
        }
    }
    private void Rematrix(SubstreamState ss, BlockParameters p, int[] combined, ReadOnlySpan<int> bypass, int count, CancellationToken ct)
    {
        int ring = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)count);
        if (p.Sync != 0x31ea && ss.Decoded == 0)
            for (int i = 0; i < ring; i++) { uint top = ss.Seed >> 15; ss.Dither[i] = Dither.Table[top]; ss.Seed = ((ss.Seed << 8) ^ top ^ (top << 5)) & 0x7fffff; }
        for (int sample = 0; sample < p.BlockSize; sample++)
        {
            ct.ThrowIfCancellationRequested();
            int absolute = ss.Decoded + sample, baseIndex = absolute * 16;
            if (p.Sync == 0x31ea)
            {
                if (p.DitherShift > 7) throw Error("decode.invalid_dither_shift", "Type A dither shift exceeds signed-byte precision.");
                uint shifted = ss.Seed >> 7;
                combined[baseIndex + p.MatrixMax + 1] = unchecked((sbyte)((sbyte)(ss.Seed >> 15) << p.DitherShift));
                combined[baseIndex + p.MatrixMax + 2] = unchecked((sbyte)((sbyte)shifted << p.DitherShift));
                ss.Seed = (shifted ^ (shifted << 5) ^ (ss.Seed << 16)) & 0x7fffff;
            }
            for (int m = 0; m < p.Matrices; m++)
            {
                long acc = 0, delta = 0;
                int last = p.MatrixMax + (p.Sync == 0x31ea ? 2 : 0);
                for (int ch = 0; ch <= last; ch++)
                {
                    acc = unchecked(acc + (long)combined[baseIndex + ch] * p.Coefficients[m, ch]);
                    if (p.Sync == 0x31ec) delta = unchecked(delta + (long)combined[baseIndex + ch] * p.Deltas[m, ch]);
                }
                if (p.Sync != 0x31ea && p.DitherScale[m] != 0)
                {
                    int index = ((p.Matrices - m) * (2 * absolute + 1) + absolute) & (ring - 1);
                    acc = unchecked(acc + ((long)ss.Dither[index] << (11 + p.DitherScale[m])));
                }
                if (p.Sync == 0x31ec) acc = unchecked(acc + (delta >> 18) * absolute * (((1L << 16) / count) << 2));
                int target = p.MatrixChannel[m];
                combined[baseIndex + target] = unchecked(((int)(acc >> 18) & ~((1 << p.Quantization[target]) - 1)) + bypass[sample * 16 + m]);
            }
            for (int ch = 0; ch <= p.MatrixMax; ch++)
            {
                int value = combined[baseIndex + ch], shift = p.OutputShift[ch];
                value = shift < 0 ? value >> -shift : unchecked(value << shift);
                ss.Output[baseIndex + p.Assignment[ch]] = value;
                ss.LosslessAu ^= unchecked((value & 0xffffff) << (ch & 7));
                ss.LosslessAccum ^= unchecked((value & 0xffffff) << (ch & 7));
                ss.OutputBits |= (uint)(value ^ (value >> 31));
            }
        }
    }
    private TrueHdException Error(string rule, string message) => new(new(rule, Severity.Fatal, message, current.Frame.Offset, AccessUnit: current.Frame.Index, Substream: substream));
    private void Warn(string rule, string message)
    {
        var diagnostic = new Diagnostic(rule, Severity.Warning, message, current.Frame.Offset, AccessUnit: current.Frame.Index, Substream: substream);
        Diagnostics.Add(diagnostic);
        if (Strict) throw new TrueHdException(diagnostic, reported: true);
    }
}
