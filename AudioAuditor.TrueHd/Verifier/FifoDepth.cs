namespace AudioAuditor.TrueHd.Verifier;

public sealed record FifoPeak(long Total, long Stream, long Overhead);
internal sealed class FifoDepth
{
    private readonly long[,] contribution = new long[5, 128], stream = new long[5, 128], substream = new long[4, 128];
    private readonly long[] removal = new long[128], depth = new long[5], streamDepth = new long[5], substreamDepth = new long[4];
    private int read, write;
    public FifoPeak[] Peaks { get; } = Enumerable.Range(0, 5).Select(_ => new FifoPeak(0, 0, 0)).ToArray();
    public long[] SubstreamPeaks { get; } = new long[4];
    public (long[] Depth, int? Underrun) Push(long playhead, long at, long[] total, long[] payload, long[] own)
    {
        int slot = write; removal[slot] = at;
        for (int k = 0; k < 5; k++) { contribution[k, slot] = total[k]; stream[k, slot] = payload[k]; }
        for (int k = 0; k < 4; k++) substream[k, slot] = own[k];
        int drained = 0; int? underrun = null;
        while (playhead > removal[read] && drained < 128)
        {
            for (int k = 0; k < 5; k++)
            {
                if (depth[k] >= contribution[k, read]) { depth[k] -= contribution[k, read]; streamDepth[k] = Math.Max(0, streamDepth[k] - stream[k, read]); }
                else { depth[k] = streamDepth[k] = 0; underrun = k; }
                Peak(k);
            }
            for (int k = 0; k < 4; k++) { substreamDepth[k] = Math.Max(0, substreamDepth[k] - substream[k, read]); SubstreamPeaks[k] = Math.Max(SubstreamPeaks[k], substreamDepth[k]); }
            read = (read + 1) & 127; drained++; if (underrun != null) break;
        }
        for (int k = 0; k < 5; k++) { depth[k] += total[k]; streamDepth[k] += payload[k]; Peak(k); }
        for (int k = 0; k < 4; k++) { substreamDepth[k] += own[k]; SubstreamPeaks[k] = Math.Max(SubstreamPeaks[k], substreamDepth[k]); }
        write = (slot + 1) & 127;
        return ((long[])depth.Clone(), underrun);
    }
    private void Peak(int k)
    {
        if (depth[k] > Peaks[k].Total) Peaks[k] = new(depth[k], streamDepth[k], depth[k] - Math.Min(depth[k], streamDepth[k]));
    }
    public void Restart()
    {
        read = write = 0; Array.Clear(depth); Array.Clear(streamDepth); Array.Clear(substreamDepth);
    }
}
