using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services.Analysis;

internal sealed class DynamicRangeContributor : IFullFileAnalysisContributor
{
    private readonly int _blockFrames;
    private readonly List<(double Rms, double Peak)> _blocks = new();
    private double _sumSq;
    private double _peak;
    private int _frameCount;
    public DynamicRangeContributor(int sampleRate)
    {
        _blockFrames = sampleRate * 3;
    }

    public void ProcessBlock(float[] buffer, float[] maxAbs, int frames, int channels)
    {
        for (int i = 0; i < frames; i++)
        {
            double max = maxAbs[i];
            _sumSq += max * max;
            if (max > _peak)
                _peak = max;
            _frameCount++;
            if (_frameCount >= _blockFrames)
            {
                if (_peak >= 1e-10)
                {
                    double rms = Math.Sqrt(_sumSq / _frameCount);
                    if (rms >= 1e-10)
                        _blocks.Add((rms, _peak));
                }

                _sumSq = 0;
                _peak = 0;
                _frameCount = 0;
            }
        }
    }

    public void Complete(AudioFileInfo info)
    {
        if (_blocks.Count < 2)
            return;
        // Loudest 20% of blocks by RMS — not the 20% with the widest peak-to-RMS spread.
        _blocks.Sort(static (a, b) => a.Rms.CompareTo(b.Rms));
        int topCount = Math.Max(2, _blocks.Count / 5);
        int firstIdx = _blocks.Count - topCount;
        // RMS of those blocks' RMS values (power average, not an average of dB), and the
        // second-highest peak among them — the reference uses the 2nd peak so one stray
        // sample cannot set the whole figure.
        double sumSq = 0;
        double highestPeak = 0, secondPeak = 0;
        for (int idx = firstIdx; idx < _blocks.Count; idx++)
        {
            var(rms, peak) = _blocks[idx];
            sumSq += rms * rms;
            if (peak > highestPeak)
            {
                secondPeak = highestPeak;
                highestPeak = peak;
            }
            else if (peak > secondPeak)
            {
                secondPeak = peak;
            }
        }

        double loudRms = Math.Sqrt(sumSq / topCount);
        double refPeak = secondPeak > 1e-10 ? secondPeak : highestPeak;
        if (loudRms < 1e-10 || refPeak < 1e-10)
            return;
        info.DynamicRange = Math.Round(20.0 * Math.Log10(refPeak / loudRms), 1);
        info.HasDynamicRange = true;
    }
}
