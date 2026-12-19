using System.Buffers.Binary;
using AudioAuditor.TrueHd.Bitstream;
using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Headers;
using AudioAuditor.TrueHd.Reader;
using AudioAuditor.TrueHd.Verifier;
namespace AudioAuditor.TrueHd.Parser;

/// <summary>Stateful access-unit parsing. One instance belongs to one sequential stream.</summary>
public sealed class TrueHdParser
{
    private BlockParameters[] state = Enumerable.Range(0, 4).Select(_ => new BlockParameters()).ToArray();
    private MajorSyncHeader? header;
    private Frame current = null!;
    private int substream;
    private BitReader? activeReader;
    private ConformanceState? conformance;
    internal ConformanceState Conformance => conformance ??= new(Diagnostics);
    public DiagnosticCollection Diagnostics { get; }
    public IReadOnlyList<FifoPeak> FifoPeaks => Conformance.FifoPeaks;
    public IReadOnlyList<long> SubstreamPeaks => Conformance.SubstreamPeaks;
    public long MaximumDataRate => Conformance.MaximumDataRate;
    public int MaximumLatency => Conformance.MaximumLatency;
    public TrueHdParser(DiagnosticCollection? diagnostics = null) => Diagnostics = diagnostics ?? new();
    public void ResetForNextMajorSync()
    {
        header = null;
        conformance = null;
        state = Enumerable.Range(0, 4).Select(_ => new BlockParameters()).ToArray();
    }
    public AccessUnit Parse(Frame frame, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        current = frame;
        activeReader = null;
        if (frame.Data.Length < 8 || frame.Data.Length != (BinaryPrimitives.ReadUInt16BigEndian(frame.Data.Span) & 0xfff) * 2)
            throw Error("extract.invalid_access_unit_length", "Access-unit length does not match its bytes.");
        if (frame.IsMajorSync) header = MajorSyncHeader.Read(frame, Diagnostics);
        if (header == null) throw Error("access_unit.missing_initial_sync", "A major sync is required before continuation frames.");
        int offset = frame.IsMajorSync ? 4 + header.ByteLength : 4;
        var r = new BitReader(frame.Data, frame.Offset);
        activeReader = r;
        r.Skip(offset * 8);
        List<SubstreamDirectory> directories = [];
        for (substream = 0; substream < header.Substreams; substream++)
        {
            bool extra = r.ReadBit(), nonexistent = r.ReadBit(), crc = r.ReadBit(), reserved = r.ReadBit();
            int end = (int)r.ReadUnsigned(12), gain = 0, time = 0;
            if (extra) { gain = r.ReadSigned(9); time = (int)r.ReadUnsigned(3); r.Skip(4); }
            directories.Add(new(extra, nonexistent, crc, reserved, end, gain, time));
            if (extra && header.Format == StreamFormat.Fbb) Warn("substream.invalid_extra_substream_word_fbb", "Extra substream word is invalid in FBB.", r);
            if (frame.IsMajorSync == nonexistent) Warn("substream.invalid_restart_nonexistent", "Restart-directory flag does not match the sync type.", r);
        }
        byte parity = Checksums.Parity(frame.Data.Span[..4]);
        parity ^= Checksums.Parity(frame.Data.Span.Slice(offset, r.Position / 8 - offset));
        if (((parity ^ (parity >> 4)) & 15) != 15) throw Error("access_unit.nibble_parity", "Header and directory parity failed.");
        int segmentBase = r.Position / 8;
        List<SubstreamSegment> segments = [];
        int? outputTiming = null;
        for (substream = 0; substream < header.Substreams; substream++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int segmentStart = r.Position / 8;
            int end = checked(segmentBase + directories[substream].EndWord * 2);
            if (end < segmentStart || end > frame.Data.Length) throw Error("substream.substream_size_underflow", "Substream directory points outside its access unit.");
            var segment = frame.Data.Slice(segmentStart, end - segmentStart);
            var sr = new BitReader(segment, frame.Offset + segmentStart);
            activeReader = sr;
            List<ParsedBlock> blocks = [];
            int decoded = 0;
            bool last;
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (blocks.Count >= (header.Format == StreamFormat.Fba ? 3 : 5)) throw Error("substream.too_many_blocks", "Substream block count exceeds its format limit.");
                if (decoded >= header.FormatInfo.SamplesPerAccessUnit) throw Error("substream.sample_count_mismatch", "Block samples exceed the access unit.");
                var block = ReadBlock(sr, cancellationToken);
                if (block.Restart != null)
                {
                    if (outputTiming != null && outputTiming != block.Restart.OutputTiming)
                        Warn("restart_header.output_timing_mismatch", "Output timing differs across substreams.", sr);
                    outputTiming ??= block.Restart.OutputTiming;
                }
                decoded += block.SampleCount;
                if (decoded > header.FormatInfo.SamplesPerAccessUnit) throw Error("substream.sample_count_mismatch", "Block samples exceed the access unit.");
                blocks.Add(block);
                last = sr.ReadBit();
            } while (!last);
            sr.Skip((16 - (sr.Position & 15)) & 15);
            int crcBytes = directories[substream].CrcPresent ? 2 : 0;
            int zeroSamples = 0;
            if (sr.Remaining >= 32 + crcBytes * 8)
            {
                uint terminator = sr.ReadUnsigned(18);
                if (terminator != 0x348d3) throw Error("substream.invalid_termination_word", "Invalid substream termination word.");
                bool trim = sr.ReadBit();
                int tail = (int)sr.ReadUnsigned(13);
                if (trim)
                {
                    if (tail >= header.FormatInfo.SamplesPerAccessUnit) throw Error("substream.too_many_zero_samples", "Trailing trim exceeds the access unit.");
                    zeroSamples = tail;
                }
                else if (tail != 0x1234) Warn("substream.invalid_terminator_b", "Invalid substream termination suffix.", sr);
            }
            if (decoded != header.FormatInfo.SamplesPerAccessUnit)
                Warn("substream.sample_count_mismatch", "Substream sample count does not match its access unit.", sr);
            if (sr.Remaining != crcBytes * 8) throw Error("substream.substream_end_mismatch", "Substream end does not match its directory.");
            if (crcBytes != 0)
            {
                var payload = segment.Span[..^2];
                if ((Checksums.Parity(payload) ^ 0xa9) != sr.ReadUnsigned(8)) throw Error("substream.parity_mismatch", "Substream parity failed.");
                if (Checksums.Crc8(payload, 0x63, 0xa2) != sr.ReadUnsigned(8)) throw Error("substream.crc_mismatch", "Substream CRC failed.");
            }
            segments.Add(new(blocks.AsReadOnly(), zeroSamples));
            r.Seek(end * 8);
            var p = state[substream];
            if (p.Sync == 0x31ec)
                for (int m = 0; m < p.Matrices; m++) for (int ch = 0; ch <= p.MatrixMax; ch++)
                    p.Coefficients[m, ch] = unchecked(p.Coefficients[m, ch] + p.Deltas[m, ch]);
        }
        var unit = new AccessUnit(frame, BinaryPrimitives.ReadUInt16BigEndian(frame.Data.Span[2..]), header,
            directories.AsReadOnly(), segments.AsReadOnly(), frame.Data[(r.Position / 8)..]);
        Conformance.Observe(unit);
        return unit;
    }
    private ParsedBlock ReadBlock(BitReader r, CancellationToken ct)
    {
        RestartHeader? restart = null;
        Array.Clear(state[substream].NewFilterStates);
        if (r.ReadBit())
        {
            if (r.ReadBit()) restart = ReadRestart(r);
            ReadBlockHeader(r);
        }
        var p = state[substream];
        if (!p.Initialized) throw Error("access_unit.missing_initial_sync", "Substream has no restart state.");
        int? dataBits = p.ErrorProtection ? (int)r.ReadUnsigned(16) : null;
        if (dataBits > 16000) throw Error("block.block_data_bits_too_large", "Block data length exceeds its limit.");
        int start = r.Position;
        int[] residuals = new int[p.BlockSize * 16], bypass = new int[p.BlockSize * 16];
        for (int ch = p.Min; ch <= p.Max; ch++)
        {
            if (p.HuffLsbs[ch] > p.MaxLsbs) throw Error("block.huff_lsbs_too_large", "Huffman precision exceeds its declared maximum.");
            if (p.Quantization[ch] > p.HuffLsbs[ch]) throw Error("block.quantiser_step_too_large", "Quantization exceeds Huffman precision.");
        }
        for (int sample = 0; sample < p.BlockSize; sample++)
        {
            ct.ThrowIfCancellationRequested();
            for (int m = 0; m < p.Matrices; m++) bypass[sample * 16 + m] = (int)r.ReadUnsigned(p.BypassBits[m]);
            for (int ch = p.Min; ch <= p.Max; ch++)
            {
                int bits = p.HuffLsbs[ch] - p.Quantization[ch];
                int type = p.HuffType[ch], before = r.Position;
                int code = type != 0 ? r.ReadHuffman(type) : 0;
                if (code == -7 && type != 0)
                {
                    r.Seek(r.Position - 1);
                    if (!r.ReadBit()) Warn("block.huffman_ninth_bit_missing", "Huffman terminal bit is missing.", r);
                }
                int low = unchecked((int)r.ReadUnsigned(bits));
                int shift = bits + 2 - type;
                if (type != 0 && shift >= 32) throw Error("block.huff_lsbs_too_large", "Residual bias exceeds integer precision.");
                int value = type != 0 ? unchecked(low + (code << bits) - (shift < 0 ? 0 : 1 << shift)) :
                    unchecked(low - (bits > 0 ? 1 << (bits - 1) : 0));
                value = unchecked((value + p.HuffOffset[ch]) << p.Quantization[ch]);
                if (p.Sync != 0x31ec && value >= (1 << 23)) throw Error("block.huffman_positive_saturation", "Residual exceeds signed 24-bit precision.");
                if (p.Sync != 0x31ec && value < -(1 << 23)) throw Error("block.huffman_negative_saturation", "Residual exceeds signed 24-bit precision.");
                if (p.Sync != 0x31ec && r.Position - before > 29) throw Error("block.huffman_sample_too_long", "Huffman sample exceeds its bit limit.");
                residuals[sample * 16 + ch] = value;
            }
        }
        if (dataBits != null && dataBits != r.Position - start) throw Error("block.block_data_bit_count_mismatch", "Block data length does not match its declaration.");
        if (p.ErrorProtection) r.Skip(8); // The reference reads, but does not validate, this block-header CRC.
        return new(restart, p.Copy(), residuals, bypass);
    }
    private RestartHeader ReadRestart(BitReader r)
    {
        int start = r.Position, sync = (int)r.ReadUnsigned(14);
        if (sync is < 0x31ea or > 0x31ec) throw Error("restart_header.invalid_restart_sync_word", "Invalid restart sync word.");
        int timing = (int)r.ReadUnsigned(16);
        var p = new BlockParameters
        {
            Initialized = true,
            Sync = sync,
            Min = (int)r.ReadUnsigned(4),
            Max = (int)r.ReadUnsigned(4),
            MatrixMax = (int)r.ReadUnsigned(4),
            DitherShift = (int)r.ReadUnsigned(4),
            Seed = r.ReadUnsigned(23),
            MaxShift = (int)r.ReadUnsigned(4),
            MaxLsbs = (int)r.ReadUnsigned(5),
            MaxBits = (int)r.ReadUnsigned(5)
        };
        int repeated = (int)r.ReadUnsigned(5);
        p.ErrorProtection = r.ReadBit();
        byte lossless = (byte)r.ReadUnsigned(8);
        if (sync == 0x31ea && p.MatrixMax > 13) throw Error("restart_header.matrix_channel_capacity", "Type A needs space for two dither channels.");
        if (repeated != p.MaxBits) throw Error("restart_header.max_bits_mismatch", "Repeated maximum precision differs.");
        if (sync == 0x31ec && substream != 3) throw Error("restart_header.invalid_sync_c", "Type C is restricted to substream 3.");
        if (sync == 0x31eb && substream == 0) throw Error("restart_header.invalid_sync_b_for_substream0", "Type B is invalid for substream 0.");
        if (sync == 0x31ea && substream == 1 && (header!.SubstreamInfo & 8) == 0)
            throw Error("restart_header.invalid_sync_b_for_substream1", "Restart type is invalid for substream 1.");
        bool hires = r.ReadBit();
        r.Skip(2);
        bool heavy = r.ReadBit() && (header!.Flags & 0x2000) != 0;
        if (heavy && header!.Format == StreamFormat.Fbb) Warn("restart_header.heavy_drc_present_in_fbb", "Heavy DRC is not defined for FBB.", r);
        int heavyGain = 0, heavyTime = 0;
        if (heavy && header!.Format == StreamFormat.Fba) { heavyGain = r.ReadSigned(9); heavyTime = (int)r.ReadUnsigned(3); }
        else if (!heavy) r.Skip(12);
        int permutation = 0;
        for (int ch = 0; ch <= p.MatrixMax; ch++)
        {
            int assign = (int)r.ReadUnsigned(6);
            if (assign > p.MatrixMax) throw Error("restart_header.channel_assign_too_high", "Channel assignment exceeds its matrix bounds.");
            if ((permutation & (1 << assign)) != 0) throw Error("restart_header.channel_assign_duplicate", "Invalid channel permutation.");
            if (header!.Format == StreamFormat.Fba && substream == 0 && header.FormatInfo.SampleRate >= 176400 && assign != ch)
                throw Error("restart_header.channel_assign_misordered", "High-rate substream 0 requires ordered channel assignments.");
            permutation |= 1 << assign;
            p.Assignment[ch] = assign;
        }
        byte crc = r.Crc8Range(start, r.Position - start, 0x1d);
        if (crc != r.ReadUnsigned(8)) throw Error("restart_header.restart_header_crc_mismatch", "Restart-header CRC failed.");
        state[substream] = p;
        return new(sync, timing, p.Min, p.Max, p.MatrixMax, p.DitherShift, p.Seed, p.MaxShift, p.MaxLsbs, p.MaxBits,
            p.ErrorProtection, lossless, hires, Array.AsReadOnly((int[])p.Assignment.Clone()), heavy, heavyGain, heavyTime);
    }
    private void ReadBlockHeader(BitReader r)
    {
        var p = state[substream];
        bool Change(int bit) => (p.Guards & (1 << bit)) != 0 && r.ReadBit();
        if (Change(0)) p.Guards = (int)r.ReadUnsigned(8);
        if (Change(7))
        {
            int size = (int)r.ReadUnsigned(9);
            if (size is < 8 or > 160) throw Error("block.invalid_block_size_range", "Invalid block sample count.");
            if (size > header!.FormatInfo.SamplesPerAccessUnit) throw Error("block.block_size_exceeds_au", "Block sample count exceeds its access unit.");
            p.BlockSize = size;
        }
        if (Change(6)) ReadMatrix(r, p);
        if (Change(5)) for (int ch = 0; ch <= p.MatrixMax; ch++)
        {
            int shift = r.ReadSigned(4);
            if (shift > p.MaxShift) throw Error("block.output_shift_too_large", "Output shift exceeds its declared maximum.");
            p.OutputShift[ch] = shift;
        }
        if (Change(4)) for (int ch = 0; ch <= p.Max; ch++) p.Quantization[ch] = (int)r.ReadUnsigned(4);
        for (int ch = p.Min; ch <= p.Max; ch++) if (r.ReadBit())
        {
            bool newA = Change(3), newB;
            if (newA) ReadFilter(r, p, 0, ch);
            newB = Change(2);
            if (newB) ReadFilter(r, p, 1, ch);
            if (newA && newB && p.FilterOrder[0, ch] != 0 && p.FilterOrder[1, ch] != 0 && p.FilterQ[0, ch] != p.FilterQ[1, ch])
                throw Error("channel.coeff_q_mismatch", "Filter coefficient precision differs between active filters.");
            if (p.FilterOrder[0, ch] + p.FilterOrder[1, ch] > 8) throw Error("channel.filter_order_too_high", "Combined filter order exceeds eight.");
            if (p.FilterOrder[0, ch] == 0 && p.FilterOrder[1, ch] != 0) p.FilterQ[0, ch] = p.FilterQ[1, ch];
            if (Change(1)) p.HuffOffset[ch] = r.ReadSigned(15);
            p.HuffType[ch] = (int)r.ReadUnsigned(2);
            p.HuffLsbs[ch] = (int)r.ReadUnsigned(5);
            if (p.HuffLsbs[ch] > (p.Sync == 0x31ec ? 31 : 24)) throw Error("channel.huff_lsbs_too_large", "Huffman precision exceeds the restart type.");
        }
    }
    private void ReadFilter(BitReader r, BlockParameters p, int type, int ch)
    {
        int order = (int)r.ReadUnsigned(4);
        if (order > (type == 0 ? 8 : 4)) throw Error(type == 0 ? "filter.filter_a_order_too_high" : "filter.filter_b_order_too_high", "Filter order exceeds its physical capacity.");
        p.FilterOrder[type, ch] = order;
        if (order == 0) return;
        int q = (int)r.ReadUnsigned(4), bits = (int)r.ReadUnsigned(5), shift = (int)r.ReadUnsigned(3);
        if (q < 8) throw Error("filter.invalid_coeff_q", "Invalid filter coefficient quantization.");
        if (bits is < 1 or > 16) throw Error("filter.invalid_coeff_bits", "Invalid filter coefficient precision.");
        if (bits + shift > 16) throw Error("filter.total_coeff_bits_too_large", "Filter coefficient precision exceeds 16 bits.");
        p.FilterQ[type, ch] = q;
        for (int i = 0; i < order; i++)
        {
            int value = r.ReadSigned(bits) << shift;
            if (value == -32768) throw Error("filter.invalid_coeff_value", "Invalid filter coefficient.");
            p.FilterCoefficients[type, ch, i] = value;
        }
        if (!r.ReadBit()) return;
        if (type == 0) throw Error("filter.filter_a_new_states_not_allowed", "Filter A cannot supply replacement states.");
        int stateBits = (int)r.ReadUnsigned(4), stateShift = (int)r.ReadUnsigned(4);
        p.NewFilterStates[type, ch] = true;
        for (int i = 0; i < order; i++)
        {
            int value = stateBits == 0 ? 0 : r.ReadSigned(stateBits) << stateShift;
            if (value < -(1 << 23) || value >= (1 << 23)) throw Error("filter.filter_state_out_of_range", "Filter state exceeds signed 24-bit precision.");
            p.FilterStates[type, ch, i] = value;
        }
    }
    private void ReadMatrix(BitReader r, BlockParameters p)
    {
        if (p.Sync != 0x31ec)
        {
            p.Matrices = (int)r.ReadUnsigned(4);
            for (int m = 0; m < p.Matrices; m++)
            {
                p.MatrixChannel[m] = (int)r.ReadUnsigned(4); p.FracBits[m] = (int)r.ReadUnsigned(4);
                p.BypassBits[m] = r.ReadBit() ? 1 : 0;
                ValidateMatrix(p, m);
                for (int ch = 0; ch <= p.MatrixMax + (p.Sync == 0x31ea ? 2 : 0); ch++)
                    p.Coefficients[m, ch] = r.ReadBit() ? r.ReadSigned(p.FracBits[m] + 2) << (18 - p.FracBits[m]) : 0;
                if (p.Sync == 0x31eb) p.DitherScale[m] = (int)r.ReadUnsigned(4);
            }
            return;
        }
        if (r.ReadBit())
        {
            if (r.ReadBit())
            {
                p.Matrices = (int)r.ReadUnsigned(4) + 1;
                for (int m = 0; m < p.Matrices; m++)
                {
                    p.MatrixChannel[m] = (int)r.ReadUnsigned(4); p.FracBits[m] = (int)r.ReadUnsigned(4);
                    p.CfShift[m] = (int)r.ReadUnsigned(3) - 1; p.BypassBits[m] = (int)r.ReadUnsigned(2);
                    p.DitherScale[m] = (int)r.ReadUnsigned(4); p.CfMask[m] = (int)r.ReadUnsigned(p.MatrixMax + 1);
                    ValidateMatrix(p, m);
                }
            }
            for (int m = 0; m < p.Matrices; m++) for (int ch = 0; ch <= p.MatrixMax; ch++)
                p.Coefficients[m, ch] = ((p.CfMask[m] >> ch) & 1) == 0 ? 0 :
                    Scale(r.ReadSigned(p.FracBits[m] + 2), 18 + p.CfShift[m] - p.FracBits[m]);
        }
        if (!r.ReadBit()) { Array.Clear(p.Deltas); return; }
        if (!r.ReadBit()) return;
        if (r.ReadBit()) for (int m = 0; m < p.Matrices; m++)
        { p.DeltaBits[m] = (int)r.ReadUnsigned(4); p.DeltaPrecision[m] = (int)r.ReadUnsigned(2); }
        for (int m = 0; m < p.Matrices; m++) for (int ch = 0; ch <= p.MatrixMax; ch++)
            p.Deltas[m, ch] = p.DeltaBits[m] == 0 || ((p.CfMask[m] >> ch) & 1) == 0 ? 0 :
                Scale(r.ReadSigned(p.DeltaBits[m] + 1), 18 + p.CfShift[m] - p.FracBits[m] - p.DeltaPrecision[m]);
    }
    private int Scale(int value, int shift)
    {
        if (shift is < 0 or > 31) throw Error("matrix.invalid_scale", "Matrix scaling exceeds integer precision.");
        return unchecked(value << shift);
    }
    private void ValidateMatrix(BlockParameters p, int matrix)
    {
        if (p.MatrixChannel[matrix] > p.MatrixMax) throw Error("matrix.matrix_channel_too_high", "Matrix channel exceeds its bounds.");
        if (p.FracBits[matrix] > 14) throw Error("matrix.frac_bits_too_high", "Matrix precision exceeds its bounds.");
        if (substream == 0 && p.BypassBits[matrix] != 0 && ((header!.SubstreamInfo & 2) != 0 || header.FormatInfo.SampleRate >= 176400))
            Warn("matrix.invalid_lsb_bypass", "LSB bypass is not permitted for this presentation.", activeReader!);
    }
    private TrueHdException Error(string rule, string message) => new(new(rule, Severity.Fatal, message, activeReader == null ? current.Offset : activeReader.ByteOffset + activeReader.Position / 8, activeReader?.Position % 8 ?? 0, current.Index, substream));
    private void Warn(string rule, string message, BitReader r) => Diagnostics.Add(new(rule, Severity.Warning, message,
        r.ByteOffset + r.Position / 8, r.Position & 7, current.Index, substream));
}
