using System.Buffers.Binary;
using AudioAuditor.TrueHd.Bitstream;
using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Headers;
using AudioAuditor.TrueHd.Parser;
namespace AudioAuditor.TrueHd.Verifier;

internal sealed class ConformanceState(DiagnosticCollection diagnostics)
{
    private AccessUnit? previous, current;
    private long lastMajor, firstInput, arrival, firstOutput, outputClock, totalBytes;
    private int deviation, previousAdvance, previousDuration, lastRestartOutput;
    private bool started, previousValidBranch;
    private readonly int[] latency = new int[4], output = new int[4], drcCount = new int[4], drcTime = new int[4], drcGain = new int[4], heavyCount = new int[4], heavyTime = new int[4], heavyGain = new int[4];
    private readonly bool[] drcActive = new bool[4], heavyActive = new bool[4];
    private readonly HiresTiming[] hires = Enumerable.Range(0, 4).Select(_ => new HiresTiming()).ToArray();
    private readonly FifoDepth fifo = new();
    public IReadOnlyList<FifoPeak> FifoPeaks => Array.AsReadOnly(fifo.Peaks);
    public IReadOnlyList<long> SubstreamPeaks => Array.AsReadOnly(fifo.SubstreamPeaks);
    public long MaximumDataRate { get; private set; }
    public int MaximumLatency { get; private set; }
    public void Observe(AccessUnit unit)
    {
        current = unit; int samples = unit.Header.FormatInfo.SamplesPerAccessUnit, rate = unit.Header.FormatInfo.SampleRate;
        int duration = unit.Header.PeakDataRate == 0 ? 0 : (unit.Frame.Data.Length * 128 + unit.Header.PeakDataRate - 1) / unit.Header.PeakDataRate;
        int limit = (rate * 3 + 39) / 40;
        bool changed = previous != null && (unit.Header.SubstreamInfo != previous.Header.SubstreamInfo || unit.Header.ExtendedSubstreamInfo != previous.Header.ExtendedSubstreamInfo);
        bool init = !started || changed;
        bool validBranch = changed, invalidBranch = false;
        if (unit.Frame.IsMajorSync)
        {
            if (started && unit.Frame.Index - lastMajor is > 1 and < 8) Warn("access_unit.restart_gap_invalid");
            lastMajor = unit.Frame.Index;
            HeaderChecks(unit, previous?.Header);
        }
        else if (unit.Frame.Index - lastMajor > (unit.Header.Format == StreamFormat.Fba ? 128 : 32))
            Warn(unit.Header.Format == StreamFormat.Fba ? "access_unit.fba_sync_too_far" : "access_unit.fbb_sync_too_far");
        if ((long)unit.Header.PeakDataRate * rate > (unit.Header.Format == StreamFormat.Fba ? 288000000 : 153600000)) Warn("access_unit.peak_data_rate_too_high");
        long unwrapped = (unit.InputTiming - deviation) & 65535;
        while (unwrapped < arrival) unwrapped += 65536;
        bool inputJump = false, peakJump = started && previous!.Header.PeakDataRate != unit.Header.PeakDataRate;
        bool major = unit.Frame.IsMajorSync;
        if (!init)
        {
            int interval = (unit.InputTiming - previous!.InputTiming) & 65535;
            void Jump(bool failed, string rule)
            {
                if (!failed) return;
                inputJump = true;
                if (!major) Warn(rule);
                if (previousValidBranch) Warn(rule == "access_unit.timing_shorter_than_previous" ? "access_unit.timing_shorter_than_previous_after_jump" : rule + "_after_jump");
            }
            Jump(interval < samples / 4, "access_unit.timing_too_short");
            Jump(interval < previousDuration, "access_unit.timing_shorter_than_previous");
            Jump(unit.Header.VariableRate && (long)previous.Frame.Data.Length * 128 > (long)interval * unit.Header.PeakDataRate, "access_unit.data_rate_exceeded");
            Jump(interval > limit, "access_unit.timing_too_long");
            if (!inputJump && interval > 0) MaximumDataRate = Math.Max(MaximumDataRate, ((long)rate * previous.Frame.Data.Length * 8 + interval - 1) / interval);
            if (!unit.Header.VariableRate && Math.Abs((unwrapped - firstInput) * unit.Header.PeakDataRate - totalBytes * 128) >= 256) Warn("access_unit.fixed_rate_mismatch");
        }
        var first = unit.Segments[0].Blocks[0].Restart;
        int rawOutput = first?.OutputTiming ?? lastRestartOutput;
        if (first != null) lastRestartOutput = rawOutput;
        bool outputJump = !init && first != null && rawOutput != ((output[0] + samples) & 65535);
        if (outputJump && previousValidBranch) Warn("restart_header.output_timing_after_jump");
        int advance = (int)(((unit.Frame.Index - lastMajor) * samples + rawOutput - samples - unit.InputTiming) & 65535);
        if (init)
        {
            firstInput = unit.InputTiming; arrival = unwrapped = unit.InputTiming; deviation = 0;
            firstOutput = rawOutput < unit.InputTiming ? rawOutput + 65536L : rawOutput;
            outputClock = firstOutput; fifo.Restart();
        }
        else if (first != null && (inputJump || outputJump || peakJump))
        {
            int interval = (samples + previousAdvance - advance) & 65535;
            if (interval == 0) Warn("restart_header.zero_input_timing_interval");
            else
            {
                MaximumDataRate = Math.Max(MaximumDataRate, ((long)rate * previous!.Frame.Data.Length * 8 + interval - 1) / interval);
                bool c1 = advance <= previousAdvance + 3 * (samples / 4), c2 = previousAdvance + samples >= previousDuration && advance <= previousAdvance + samples - previousDuration,
                    c3 = limit >= samples && advance <= limit - samples, c4 = (long)previous.Frame.Data.Length * 128 <= (long)previous.Header.PeakDataRate * interval;
                if (c1 && c2 && c3 && c4)
                {
                    validBranch = true;
                    outputClock += samples;
                    deviation = (int)((rawOutput - firstOutput - unit.Frame.Index * samples) & 65535);
                    unwrapped = (unit.InputTiming - deviation) & 65535; while (unwrapped < arrival) unwrapped += 65536;
                }
                else
                {
                    if (!c1) Warn("restart_header.branch_advance_too_large"); if (!c2) Warn("restart_header.branch_advance_exceeds_buffer");
                    if (!c3) Warn("restart_header.branch_advance_exceeds_75ms"); if (!c4) Warn("restart_header.branch_data_rate_exceeded");
                    Warn("restart_header.invalid_seamless_branch"); invalidBranch = true;
                    deviation = 0; firstInput = unit.InputTiming; unwrapped = unit.InputTiming; firstOutput = rawOutput < unit.InputTiming ? rawOutput + 65536L : rawOutput;
                    outputClock = firstOutput; fifo.Restart();
                }
            }
            foreach (var timing in hires) timing.Reset();
        }
        else if (started) outputClock += samples;
        for (int i = 0; i < unit.Segments.Count; i++)
        {
            var directory = unit.Directories[i]; var restart = unit.Segments[i].Blocks[0].Restart;
            if (unit.Header.Format == StreamFormat.Fba)
            {
                drcCount[i]++; if (drcActive[i] && (1 << drcTime[i]) < drcCount[i]) Warn("substream.drc_time_update_exceeded", i);
                if (directory.ExtraWord) { drcActive[i] = true; drcGain[i] = directory.DrcGain; drcTime[i] = directory.DrcTime; drcCount[i] = 0; }
            }
            output[i] = restart?.OutputTiming ?? ((output[i] + samples) & 65535);
            int value = (int)(((unit.Frame.Index - lastMajor) * samples + rawOutput - unit.InputTiming) & 65535);
            int preceding = latency[i]; latency[i] = value; MaximumLatency = Math.Max(MaximumLatency, value);
            if ((unit.Header.Flags & 0x8000) == 0 || init) preceding = value;
            else if (preceding != value) Warn("block.latency_inconsistent", i);
            if (duration > preceding) Warn("block.duration_exceeds_latency", i);
            if (preceding > limit) Warn("block.latency_too_high", i);
            if (preceding < samples) Warn("block.latency_too_low", i);
            foreach (var block in unit.Segments[i].Blocks)
            {
                var rh = block.Restart;
                if (rh == null) continue;
                string? fault = hires[i].Update(unit.Frame.Index, samples, rawOutput, rh.HiresOutputTiming);
                if (fault != null) Warn(fault, i);
                if (unit.Header.Format == StreamFormat.Fba && (unit.Header.Flags & 0x2000) != 0)
                {
                    heavyCount[i]++; if (heavyActive[i] && (1 << heavyTime[i]) < heavyCount[i]) Warn("restart_header.heavy_drc_time_update_exceeded", i);
                    if (rh.HeavyDrcPresent) { heavyActive[i] = true; heavyGain[i] = rh.HeavyDrcGain; heavyTime[i] = rh.HeavyDrcTime; heavyCount[i] = 0; }
                }
            }
        }
        if (unit.Header.Format == StreamFormat.Fba && major)
        {
            var values = unit.Segments.Select(s => s.Blocks[0].Restart?.HiresOutputTiming).ToArray();
            for (int a = 0; a < values.Length; a++) for (int b = a + 1; b < values.Length; b++)
                if (values[a] != values[b]) Warn("access_unit.hires_output_timing_mismatch");
        }
        FifoChecks(unit, unwrapped, outputClock + samples);
        unit.HasValidBranch = validBranch; unit.HasInvalidBranch = invalidBranch; previousValidBranch = validBranch;
        arrival = unwrapped; previousAdvance = advance; previousDuration = duration; totalBytes += unit.Frame.Data.Length; previous = unit; started = true;
    }
    private void HeaderChecks(AccessUnit unit, MajorSyncHeader? prior)
    {
        var h = unit.Header; bool fbb = h.Format == StreamFormat.Fbb; int info = h.SubstreamInfo;
        if (prior != null)
        {
            if (((prior.Flags ^ h.Flags) & (fbb ? 0xc000 : 0xd800)) != 0) Warn("sync.flags_mismatch");
            if (prior.Substreams != h.Substreams) Warn("sync.substream_count_mismatch");
            if ((fbb ? (prior.SubstreamInfo & 15) : prior.SubstreamInfo) != (fbb ? (info & 15) : info)) Warn("sync.substream_info_mismatch");
            if (!fbb && prior.ExtendedSubstreamInfo != h.ExtendedSubstreamInfo) Warn("sync.extended_substream_info_mismatch");
        }
        if (fbb)
        {
            if (h.ExtendedSubstreamInfo != 0) Debug("sync.reserved_before_substream_info");
            if ((info & 15) is not (4 or 5 or 7 or 13)) Error("sync.invalid_substream_info");
            if ((info & 8) != 0 && h.Substreams < 2) Warn("sync.substream_count_insufficient");
            var r = new BitReader(h.RawChannelMeaning); r.Skip(48);
            if (r.ReadUnsigned(7) != 0) Debug("sync.reserved_channel_meaning_non_zero");
            return;
        }
        if ((info & 3) != 0) Debug("sync.reserved_substream_info");
        if ((h.ExtendedSubstreamInfo >> 2) != 0) Debug("sync.reserved_extended_substream_info");
        int value = info & 0x7c, ext = h.ExtendedSubstreamInfo & 3;
        bool legal = value is >= 20 and <= 76 && ((76562297473007889UL >> (value - 20)) & 1) != 0 || value >= 88 && ((68987981841UL >> (value - 88)) & 1) != 0;
        if (!legal) Error("sync.invalid_substream_info");
        if ((value >> 7) != 0 && ext == 3 && value != 0x7c || ext == 2 && value != 0x68 || ext == 1 && (value & 0x78) != 0x48) Warn("sync.substream_info_in_compatible");
        if ((info & 0x80) == 0 && ext != 0) Debug("sync.reserved_extended_substream_info");
        if (((info >> 4) & 7) == ((info >> 2) & 0xc))
        {
            if (h.FormatInfo.SixChannelAssignment != h.FormatInfo.EightChannelAssignment) Debug("sync.sixch_and_eightch_channel_assignment_mismatch");
            if ((h.FormatInfo.SixChannelAssignment == 1 || h.FormatInfo.EightChannelAssignment == 1) && h.FormatInfo.SixChannelModifier != h.FormatInfo.EightChannelModifier)
                Warn("sync.sixch_and_eightch_channel_modifier_mismatch");
        }
        foreach (var pair in new[] { (2, 3), (2, 5), (3, 6), (4, 7) }) if ((info & (1 << pair.Item2)) != 0 && h.Substreams < pair.Item1) Warn("sync.substream_count_insufficient");
        int expected = (info & 0x80) != 0 ? 4 : (info & 0x48) != 0 || (info & 0x60) == 0x20 ? ((info >> 6) & 1) + 2 : 1;
        if (expected != h.Substreams) Debug("sync.substream_count_info_inconsistent");
        var cm = new BitReader(h.RawChannelMeaning); int heavy = cm.ReadSigned(6); cm.Skip(4); int gain = cm.ReadSigned(7);
        if (prior != null) for (int i = 0; i < h.Substreams; i++)
        {
            if (heavyActive[i] && heavy * 8 > heavyGain[i]) Warn("channel.heavy_drc_start_up_gain_too_large", i);
            if (drcActive[i] && gain * 4 > drcGain[i]) Warn("channel.drc_start_up_gain_too_large", i);
        }
    }
    private void FifoChecks(AccessUnit unit, long playhead, long removal)
    {
        long[] total = new long[5], payload = new long[5], own = new long[4], regions = new long[4];
        int previousEnd = 0; long overhead = unit.Frame.IsMajorSync ? 4 + unit.Header.ByteLength : 4;
        if (unit.ExtraData.Length >= 2)
        {
            int words = BinaryPrimitives.ReadUInt16BigEndian(unit.ExtraData.Span) & 0xfff;
            if (words != 0) overhead += words * 2 + 2;
        }
        for (int i = 0; i < unit.Directories.Count; i++)
        {
            int end = unit.Directories[i].EndWord; own[i] = (end - previousEnd) * 2; regions[i] = own[i] + (unit.Directories[i].ExtraWord ? 4 : 2); previousEnd = end;
        }
        bool fbb = unit.Header.Format == StreamFormat.Fbb;
        for (int k = 0; k < 4; k++)
        {
            int mask = unit.Header.Presentations.Get(k).SubstreamMask;
            if (mask == 0 || fbb && k >= 2 || k == 3 && unit.Header.Substreams < 4) continue;
            total[k] = overhead;
            for (int i = 0; i < 4; i++) if (((mask >> i) & 1) != 0) { total[k] += regions[i]; payload[k] += own[i]; }
        }
        total[4] = unit.Frame.Data.Length; payload[4] = previousEnd * 2;
        var report = fifo.Push(playhead, removal, total, payload, own);
        if (report.Underrun != null) Warn("fifo.underrun");
        for (int k = 0; k < 5; k++)
        {
            long? cap;
            if (fbb)
            {
                if (k is 2 or 3) continue; int index = (unit.Header.SubstreamInfo & 15) - 4;
                long[] limits = k == 0 ? [90000, 30000, 0, 30000, 0, 0, 0, 0, 0, 30000] : [90000, 30000, 0, 30000, 0, 0, 0, 0, 0, 90000];
                cap = index is >= 0 and < 10 ? limits[index] : 0;
            }
            else { if (k == 3 && ((unit.Header.SubstreamInfo & 0x80) == 0 || unit.Header.Substreams <= 3)) continue; cap = k == 0 ? 30000 : k == 1 ? 90000 : 120000; }
            if (report.Depth[k] > cap) Warn(k == 0 ? "fifo.substream0_depth_exceeded" : k == 4 ? "fifo.whole_stream_depth_exceeded" : "fifo.group_depth_exceeded");
        }
    }
    private void Warn(string rule, int? substream = null) => Add(rule, Severity.Warning, substream);
    private void Debug(string rule) => Add(rule, Severity.Debug, null);
    private void Error(string rule) => Add(rule, Severity.Error, null);
    private void Add(string rule, Severity severity, int? substream) => diagnostics.Add(new(rule, severity, "Stream conformance check failed.", current!.Frame.Offset, AccessUnit: current.Frame.Index, Substream: substream));
}
