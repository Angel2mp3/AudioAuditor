using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services.Analysis;

/// <summary>
/// The published DR meter: each channel in 3 s blocks, RMS on a sine-equals-peak scale, the second
/// highest block peak over the RMS of the loudest 20% of blocks, averaged across the channels.
/// </summary>
internal sealed class DynamicRangeContributor : IFullFileAnalysisContributor
{
    // The reference drops a channel whose range is beyond what 24-bit audio can hold.
    private static readonly double MaximumPlausibleRange = 20 * Math.Log10(1 << 24);
    private readonly int _blockFrames;
    private readonly List<(double Power, double Peak)>[] _blocks;
    private readonly double[] _sumSq;
    private readonly float[] _peak;
    private int _frameCount;

    public DynamicRangeContributor(int sampleRate, int channels)
    {
        // The reference meter counts 60 extra samples per second at 44.1 kHz.
        _blockFrames = 3 * (sampleRate == 44100 ? 44160 : sampleRate);
        _blocks = new List<(double, double)>[channels];
        for (int ch = 0; ch < channels; ch++) _blocks[ch] = new();
        _sumSq = new double[channels];
        _peak = new float[channels];
    }

    public void ProcessBlock(float[] buffer, float[] maxAbs, int frames, int channels)
    {
        for (int start = 0; start < frames;)
        {
            int count = Math.Min(frames - start, _blockFrames - _frameCount);
            for (int ch = 0; ch < channels; ch++)
            {
                double sum = _sumSq[ch];
                float peak = _peak[ch];
                for (int i = start * channels + ch, end = (start + count) * channels; i < end; i += channels)
                {
                    float value = Math.Abs(buffer[i]);
                    sum += (double)value * value;
                    if (value > peak) peak = value;
                }
                _sumSq[ch] = sum;
                _peak[ch] = peak;
            }
            start += count;
            _frameCount += count;
            if (_frameCount == _blockFrames) CloseBlock();
        }
    }

    private void CloseBlock()
    {
        for (int ch = 0; ch < _blocks.Length; ch++)
        {
            _blocks[ch].Add((2 * _sumSq[ch] / _frameCount, _peak[ch]));
            _sumSq[ch] = 0;
            _peak[ch] = 0;
        }
        _frameCount = 0;
    }

    public void Complete(AudioFileInfo info)
    {
        if (_frameCount > 0) CloseBlock();
        if (_blocks[0].Count < 2) return;
        double total = 0;
        bool audible = false;
        foreach (var blocks in _blocks)
        {
            double peak = blocks.OrderByDescending(block => block.Peak).ElementAt(1).Peak;
            double power = blocks.OrderByDescending(block => block.Power).Take(Math.Max(1, blocks.Count / 5)).Average(block => block.Power);
            if (peak < 1e-10 || power < 1e-20) continue;
            audible = true;
            double range = 20 * Math.Log10(peak / Math.Sqrt(power));
            // As in the reference, a silent channel or an implausible one adds nothing to the average.
            if (Math.Abs(range) <= MaximumPlausibleRange) total += range;
        }
        if (!audible) return;
        double average = total / _blocks.Length;
        // Two decimals: rounding to one here and again for display could show the next DR value.
        // Values that display as zero lose their sign, so a steady tone reads DR-0 and not DR--0.
        info.DynamicRange = average is > -0.5 and < 0 ? 0 : Math.Round(average, 2);
        info.HasDynamicRange = true;
    }
}
