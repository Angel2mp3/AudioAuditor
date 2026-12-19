using System.Globalization;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services.Analysis;

/// <summary>Bounded, per-channel waveform heuristics. Findings describe evidence, not confirmed damage.</summary>
internal sealed class AudioDefectContributor : IFullFileAnalysisContributor
{
    internal const int EventLimit = 1000;
    private readonly int _rate;
    private readonly ChannelState[] _channels;
    private readonly AudioDefectSensitivity _sensitivity;
    private readonly List<AudioDefectFinding> _findings = new();
    private readonly List<AudioDefectFinding> _overflowRecent = new();
    private readonly Dictionary<AudioDefectKind, int> _counts = new();
    private long _position;
    private int _omitted;
    private bool _nonFinite;
    private readonly CancellationToken _token;
    internal long Frames => _position;

    internal AudioDefectContributor(int rate, int channels, AudioDefectSensitivity sensitivity, CancellationToken token = default)
    {
        if (rate <= 0 || channels <= 0 || channels > 64) throw new NotSupportedException("Unsupported decoded audio layout.");
        _rate = rate;
        _sensitivity = sensitivity;
        _token = token;
        _channels = Enumerable.Range(0, channels).Select(_ => new ChannelState(rate)).ToArray();
    }

    private sealed class ChannelState
    {
        internal readonly float[] History;
        // The most recent repeat anchors (one every 16 frames), newest at AnchorNext - 1. Only anchors
        // up to rate/20 back can pass the period check, so that is all the ring keeps.
        internal readonly ulong[] AnchorHashes;
        internal readonly long[] AnchorStarts;
        internal int AnchorNext, AnchorCount;
        internal ulong HalfHash;
        internal double Power, Activity, Difference = .0001, PreviousDifference;
        internal float Previous, BeforePrevious, First;
        internal long ZeroStart = -1, ConstantStart, LastRepeatEnd = -1;
        // History index of the current position, kept in step with it so the per-sample paths
        // avoid a 64-bit modulo (position only ever advances by one).
        internal int Head;
        internal double ZeroBeforePower, ZeroBeforeActivity, ZeroEntry, ConstantEntry;
        internal long PendingZeroStart = -1, PendingZeroEnd;
        internal double PendingZeroPower, PendingZeroEntry, PendingAfterPower;
        internal int PendingAfterFrames, PendingAfterActive;
        internal ChannelState(int rate)
        {
            History = new float[Math.Max(2048, rate / 4 + 64)];
            int anchors = Math.Max(1, rate / 20 / 16);
            AnchorHashes = new ulong[anchors];
            AnchorStarts = new long[anchors];
        }
        internal float At(long position) => History[(int)(position % History.Length)];
    }

    // Findings from one block, replayed through Add in frame-then-channel order (see ProcessBlock).
    private readonly List<(int Frame, int Channel, AudioDefectKind Kind, long Start, long End, string Evidence)> _pending = new();

    public void ProcessBlock(float[] buffer, float[] maxAbs, int frames, int channels)
    {
        if (channels != _channels.Length) throw new InvalidDataException("The decoded channel count changed.");
        _token.ThrowIfCancellationRequested();
        long basePosition = _position;
        // One channel at a time, so its running state stays in registers rather than heap fields.
        for (int ch = 0; ch < channels; ch++) ScanChannel(_channels[ch], ch, buffer, frames, channels, basePosition);
        _position = basePosition + frames;
        if (_pending.Count == 0) return;
        // Add merges and suppresses across channels, so it must see events in the order a
        // frame-outer scan raises them. OrderBy is stable, keeping each channel's own order.
        foreach (var e in _pending.OrderBy(e => e.Frame).ThenBy(e => e.Channel))
            Add(e.Kind, e.Start, e.End, e.Channel, e.Evidence);
        _pending.Clear();
    }

    private void ScanChannel(ChannelState s, int ch, float[] buffer, int frames, int channels, long basePosition)
    {
        bool sensitive = _sensitivity == AudioDefectSensitivity.Sensitive;
        double minimumImpulse = sensitive ? .06 : .12;
        double contrast = sensitive ? 8 : 14;
        double alpha = 1.0 - Math.Exp(-1.0 / (_rate * .01));
        int contextFrames = Math.Max(1, _rate / 200);
        int dropoutMinimum = Math.Max(2, _rate / (sensitive ? 4000 : 2000)), dropoutMaximum = _rate / 4;
        double dropoutPower = sensitive ? .000025 : .0001;
        int stuckMinimum = Math.Max(3, _rate / 500), stuckMaximum = _rate / 2;

        float[] history = s.History;
        float previous = s.Previous, beforePrevious = s.BeforePrevious;
        double difference = s.Difference, power = s.Power, activity = s.Activity, previousDifference = s.PreviousDifference;
        double constantEntry = s.ConstantEntry;
        long zeroStart = s.ZeroStart, pendingZeroStart = s.PendingZeroStart, constantStart = s.ConstantStart;
        int head = s.Head;
        long position = basePosition;
        for (int frame = 0, sample = ch; frame < frames; frame++, sample += channels, position++)
        {
            float value = buffer[sample];
            if (!float.IsFinite(value)) { _nonFinite = true; value = 0; }
            double diff = value - previous;
            double magnitude = Math.Abs(value);
            if (position == 0) s.First = value;

            // A spike must return toward its prior trajectory; a large ordinary attack alone is insufficient.
            // The rarely-true size test goes first: the sign test alone is a coin flip on real audio,
            // and as the leading branch it mispredicted on half of all samples. All terms are pure,
            // so the order does not change the outcome.
            double residual = Math.Abs(previous - (beforePrevious + value) / 2.0);
            if (residual > minimumImpulse && position > contextFrames && diff * previousDifference < 0
                && residual > contrast * difference && Math.Abs(value - beforePrevious) < residual * .25)
                Pend(frame, ch, AudioDefectKind.ClickPop, position - 1, position, "Impulse change", residual, "local mean sample difference", difference);

            if (magnitude <= .00001)
            {
                if (zeroStart < 0)
                {
                    zeroStart = position; s.ZeroBeforePower = power; s.ZeroBeforeActivity = activity; s.ZeroEntry = Math.Abs(diff);
                }
            }
            else if (zeroStart >= 0)
            {
                long length = position - zeroStart;
                if (length >= dropoutMinimum && length <= dropoutMaximum
                    && s.ZeroBeforeActivity > .8 && s.ZeroBeforePower > dropoutPower && s.ZeroEntry > minimumImpulse / 3)
                {
                    pendingZeroStart = zeroStart; s.PendingZeroEnd = position;
                    s.PendingZeroPower = s.ZeroBeforePower; s.PendingZeroEntry = s.ZeroEntry;
                    s.PendingAfterPower = 0; s.PendingAfterFrames = 0; s.PendingAfterActive = 0;
                }
                zeroStart = -1;
            }
            if (pendingZeroStart >= 0)
            {
                s.PendingAfterPower += value * (double)value;
                if (magnitude > .001) s.PendingAfterActive++;
                if (++s.PendingAfterFrames >= contextFrames)
                {
                    if (s.PendingAfterActive > contextFrames / 2 && s.PendingAfterPower / s.PendingAfterFrames > s.PendingZeroPower * .1)
                        Pend(frame, ch, AudioDefectKind.Dropout, pendingZeroStart, s.PendingZeroEnd, "Entry change", s.PendingZeroEntry, "preceding RMS", Math.Sqrt(s.PendingZeroPower));
                    pendingZeroStart = -1;
                }
            }

            if (position > 0 && value != previous)
            {
                long length = position - constantStart;
                double exit = Math.Abs(diff);
                if (length >= stuckMinimum && length <= stuckMaximum
                    && Math.Abs(previous) > .001 && Math.Abs(previous) < .95
                    && constantEntry > minimumImpulse / 2 && exit > minimumImpulse / 2)
                    PendStuck(frame, ch, constantStart, position, length, previous);
                constantStart = position;
                constantEntry = Math.Abs(diff);
            }

            // A discontinuity that persists is an edit/cut candidate, rather than a returning impulse.
            // RMS is only needed here, and only once the cheaper terms pass: power is not
            // updated until below, so this is the same value a per-sample Sqrt produced.
            if (position > contextFrames && Math.Abs(diff) > minimumImpulse * 2
                && Math.Abs(diff) > contrast * 2 * difference && Math.Sqrt(power) is var rms && rms > .01)
                Pend(frame, ch, AudioDefectKind.AbruptCut, position, position + 1, "Boundary change", Math.Abs(diff), "preceding RMS", rms);

            history[head] = value;
            if (position % 16 == 15) CheckRepeated(s, ch, frame, position, head, minimumImpulse);
            if (++head == history.Length) head = 0;
            // Use the prior difference envelope for detection, then let sustained high-frequency audio raise it normally.
            difference += alpha * (Math.Abs(diff) - difference);
            power += alpha * (value * (double)value - power);
            // Branch-free 0/1, the same value the conditional produced; quiet passages made it unpredictable.
            activity += alpha * (System.Runtime.CompilerServices.Unsafe.BitCast<bool, byte>(magnitude > .001) - activity);
            beforePrevious = previous;
            previous = value;
            previousDifference = diff;
        }
        s.Previous = previous; s.BeforePrevious = beforePrevious;
        s.Difference = difference; s.Power = power; s.Activity = activity; s.PreviousDifference = previousDifference;
        s.ConstantEntry = constantEntry;
        s.ZeroStart = zeroStart; s.PendingZeroStart = pendingZeroStart; s.ConstantStart = constantStart;
        s.Head = head;
    }

    // Event construction stays out of line: inlined, its string formatting bloated the per-sample
    // loop's frame and pushed its running state out of registers.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void Pend(int frame, int ch, AudioDefectKind kind, long start, long end, string label, double value, string context, double background) =>
        _pending.Add((frame, ch, kind, start, end, Evidence(label, value, context, background)));

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void PendStuck(int frame, int ch, long start, long end, long length, float level) =>
        _pending.Add((frame, ch, AudioDefectKind.StuckSamples, start, end,
            FormattableString.Invariant($"{length} identical nonzero decoded samples; level {level:0.######}.")));

    private void CheckRepeated(ChannelState s, int ch, int frame, long position, int head, double threshold)
    {
        long start = position - 31;
        // FNV-1a of the 32 samples ending here. Windows overlap by 16, so the first half's state was
        // computed by the previous call; this call continues it over the newest 16 samples and,
        // in the same loop, starts the next window's first half. Two independent multiply chains
        // of 16 instead of one of 32, and the same hash values.
        const ulong basis = 14695981039346656037UL, prime = 1099511628211UL;
        ulong hash = s.HalfHash, next = basis;
        float[] history = s.History;
        int index = head - 15;
        if (index < 0) index += history.Length;
        for (int n = 0; n < 16; n++)
        {
            uint bits = (uint)BitConverter.SingleToInt32Bits(history[index]);
            hash = unchecked((hash ^ bits) * prime);
            next = unchecked((next ^ bits) * prime);
            if (++index == history.Length) index = 0;
        }
        s.HalfHash = next;
        if (position < 63) return;
        // The newest anchor with this hash, as a hash-to-latest map would hold it: the newer
        // segment of the ring [0, AnchorNext) first, then the wrapped older tail.
        ulong[] hashes = s.AnchorHashes;
        int newer = Math.Min(s.AnchorCount, s.AnchorNext), older = s.AnchorCount - newer;
        int found = hashes.AsSpan(s.AnchorNext - newer, newer).LastIndexOf(hash);
        if (found >= 0) found += s.AnchorNext - newer;
        else if (older > 0 && hashes.AsSpan(hashes.Length - older, older).LastIndexOf(hash) is var tail && tail >= 0)
            found = hashes.Length - older + tail;
        if (found >= 0)
        {
            long previous = s.AnchorStarts[found];
            long period = start - previous;
            if (period >= Math.Max(32, _rate / 1000) && period <= _rate / 20 && start >= period * 2 + 1
                && start > s.LastRepeatEnd)
            {
                bool same = true;
                double power = 0, changes = 0;
                for (long i = start - period * 2; i <= position; i++)
                {
                    if (i >= start - period && s.At(i) != s.At(i - period)) { same = false; break; }
                    power += s.At(i) * (double)s.At(i);
                    if (i > start - period * 2) changes += Math.Abs(s.At(i) - s.At(i - 1));
                }
                long boundary = start - period;
                double jump = Math.Abs(s.At(boundary) - s.At(boundary - 1));
                // Seamless periodic tones and repeating digital silence are not evidence of a broken buffer.
                if (same && power / (period * 2 + 32) > .0001 && jump > threshold
                    && jump > changes / (period * 2 + 31) * 4)
                {
                    _pending.Add((frame, ch, AudioDefectKind.RepeatedAudio, start - period * 2, position + 1,
                        FormattableString.Invariant($"Exact decoded block repeats; period {period} frames ({period * 1000.0 / _rate:0.###} ms); seam change {jump:0.######}.")));
                    s.LastRepeatEnd = position + period * 2;
                }
            }
        }
        hashes[s.AnchorNext] = hash;
        s.AnchorStarts[s.AnchorNext] = start;
        if (++s.AnchorNext == hashes.Length) s.AnchorNext = 0;
        if (s.AnchorCount < hashes.Length) s.AnchorCount++;
    }

    private static string Evidence(string label, double value, string context, double background) =>
        string.Create(CultureInfo.InvariantCulture, $"{label} {value:0.######}; {context} {background:0.######} (decoded full scale = 1).");

    private void Add(AudioDefectKind kind, long start, long end, int channel, string evidence, bool boundary = false)
    {
        double from = start / (double)_rate, to = end / (double)_rate;
        if (!boundary && kind == AudioDefectKind.AbruptCut && _findings.Concat(_overflowRecent).Any(f => f.Kind == AudioDefectKind.ClickPop
            && f.Channels.Contains(channel + 1) && f.StartSeconds <= to + .001 && f.EndSeconds >= from - .001)) return;
        if (kind is AudioDefectKind.ClickPop or AudioDefectKind.Dropout or AudioDefectKind.StuckSamples or AudioDefectKind.RepeatedAudio)
        {
            Suppress(_findings, false);
            Suppress(_overflowRecent, true);
        }
        void Suppress(List<AudioDefectFinding> events, bool omitted)
        {
            for (int i = events.Count - 1; i >= 0; i--)
            {
                var old = events[i];
                bool superseded = old.Kind == AudioDefectKind.AbruptCut || kind != AudioDefectKind.ClickPop && old.Kind == AudioDefectKind.ClickPop;
                if (!superseded || old.AtFileBoundary || old.StartSeconds < from - .001 || old.EndSeconds > to + .001
                    || !old.Channels.Contains(channel + 1)) continue;
                int[] remaining = old.Channels.Where(c => c != channel + 1).ToArray();
                if (remaining.Length > 0) events[i] = old with { Channels = remaining };
                else { events.RemoveAt(i); _counts[old.Kind]--; if (omitted) _omitted--; }
            }
        }
        // Searching only the recent tail keeps event coalescing independent of recording length.
        bool MergeRecent(List<AudioDefectFinding> events)
        {
            for (int i = events.Count - 1; i >= Math.Max(0, events.Count - 32); i--)
            {
                var old = events[i];
                if (old.Kind != kind || old.AtFileBoundary != boundary || from > old.EndSeconds + .01 || to < old.StartSeconds - .01) continue;
                events[i] = old with { StartSeconds = Math.Min(from, old.StartSeconds), EndSeconds = Math.Max(to, old.EndSeconds),
                    Channels = old.Channels.Append(channel + 1).Distinct().Order().ToArray() };
                return true;
            }
            return false;
        }
        if (MergeRecent(_findings) || MergeRecent(_overflowRecent)) return;
        _counts[kind] = _counts.GetValueOrDefault(kind) + 1;
        var finding = new AudioDefectFinding { Kind = kind, StartSeconds = from, EndSeconds = to, Channels = [channel + 1], Evidence = evidence, AtFileBoundary = boundary };
        if (_findings.Count < EventLimit) _findings.Add(finding);
        else
        {
            _omitted++; _overflowRecent.Add(finding);
            if (_overflowRecent.Count > 32) _overflowRecent.RemoveAt(0);
        }
    }

    internal AudioDefectResult Finish(bool complete = true, string details = "")
    {
        _token.ThrowIfCancellationRequested();
        if (complete && _position > _rate / 50)
            for (int ch = 0; ch < _channels.Length; ch++)
            {
                var s = _channels[ch];
                double threshold = _sensitivity == AudioDefectSensitivity.Sensitive ? .08 : .2;
                if (Math.Abs(s.First) > threshold)
                    Add(AudioDefectKind.AbruptCut, 0, 1, ch, Evidence("First sample", Math.Abs(s.First), "ending RMS", Math.Sqrt(s.Power)), true);
                if (Math.Abs(s.Previous) > threshold && s.Power > .0001)
                    Add(AudioDefectKind.AbruptCut, _position - 1, _position, ch, Evidence("Last sample", Math.Abs(s.Previous), "ending RMS", Math.Sqrt(s.Power)), true);
            }
        var events = _findings.OrderBy(f => f.StartSeconds).ThenBy(f => f.Kind).ToArray();
        bool finished = complete && !_nonFinite && _position > 0;
        return new()
        {
            Status = !finished ? AudioDefectStatus.Incomplete : _counts.Values.Sum() > 0 ? AudioDefectStatus.SuspectedDefects : AudioDefectStatus.NoSuspectedDefects,
            Sensitivity = _sensitivity, SampleRate = _rate, ChannelCount = _channels.Length,
            CoverageSeconds = _position / (double)_rate, Findings = events, Counts = new(_counts), OmittedEvents = _omitted,
            Details = details + (_nonFinite ? " Non-finite decoded samples prevent complete assessment." : "")
                + " Findings are waveform heuristics, not proof of damage. Intentional percussion, edits and effects can look similar."
                + " Repeated-audio checks target exact short blocks aligned to 16 decoded frames; approximate repetitions can be missed."
                + (_omitted > 0 ? $" Marker limit reached; {_omitted} additional events are counted but not retained." : "")
        };
    }

    public void Complete(AudioFileInfo info) => Complete(info, true, "");

    internal void Complete(AudioFileInfo info, bool complete, string details)
    {
        var result = AudioDefectScanner.Stamp(Finish(complete, details), info);
        if (info.FileSizeBytes > 0 && (result.SourceLength != info.FileSizeBytes
            || info.DateModified != default && result.SourceLastWriteUtc != info.DateModified.ToUniversalTime()))
            result = result with { Status = AudioDefectStatus.Incomplete, Details = "The source changed while it was being scanned. Scan it again. " + result.Details };
        info.AudioDefects = result;
    }
}
