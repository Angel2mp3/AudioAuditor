using AudioQualityChecker.Models;
using static AudioQualityChecker.Services.AudioAnalyzer;

namespace AudioQualityChecker.Services.Analysis;

internal sealed class TruePeakContributor : IFullFileAnalysisContributor
{
    private readonly int _channels;
    private readonly double[][] _phases;
    private readonly int _filterLength;
    private readonly double[][] _history;
    private int _historyPosition;
    private long _frames;
    private double _maxTruePeak;
    public TruePeakContributor(int channels)
    {
        _channels = channels;
        _phases = GetOversamplingPhases();
        _filterLength = _phases[0].Length;
        _history = new double[channels][];
        for (int ch = 0; ch < channels; ch++)
            // Twice the filter length: each sample is written to slot `pos` and to
            // `pos + filterLength`, so buffer[m] always holds ring slot m % filterLength.
            // That lets the tap loop read a contiguous descending window without the
            // per-tap integer modulo the ring index used to need — one integer division
            // per tap, per phase, per channel, per frame was the single hottest
            // instruction in the whole full-file pass.
            _history[ch] = new double[_filterLength * 2];
    }

    public void ProcessBlock(float[] buffer, float[] maxAbs, int frames, int channels)
    {
        int len = _filterLength;
        int pos = _historyPosition;
        double[] phase1 = _phases[1], phase2 = _phases[2], phase3 = _phases[3];
        for (int i = 0; i < frames; i++)
        {
            int offset = i * channels;
            for (int ch = 0; ch < _channels; ch++)
            {
                double[] h = _history[ch];
                double sample = buffer[offset + ch];
                h[pos] = sample;
                h[pos + len] = sample;
                double abs = Math.Abs(sample);
                if (abs > _maxTruePeak)
                    _maxTruePeak = abs;
                if (_frames >= TruePeakWarmupFrames)
                {
                    double interp1 = 0, interp2 = 0, interp3 = 0;
                    // Keep each phase's ascending-tap addition order while sharing the history load.
                    for (int k = 0; k < len; k++)
                    {
                        double history = h[pos + len - k];
                        interp1 += history * phase1[k];
                        interp2 += history * phase2[k];
                        interp3 += history * phase3[k];
                    }

                    abs = Math.Abs(interp1);
                    if (abs > _maxTruePeak)
                        _maxTruePeak = abs;
                    abs = Math.Abs(interp2);
                    if (abs > _maxTruePeak)
                        _maxTruePeak = abs;
                    abs = Math.Abs(interp3);
                    if (abs > _maxTruePeak)
                        _maxTruePeak = abs;
                }
            }

            _frames++;
            if (++pos == len)
                pos = 0;
        }

        _historyPosition = pos;
    }

    public void Complete(AudioFileInfo info)
    {
        if (_maxTruePeak <= 1e-10)
            return;
        info.TruePeakDbTP = 20.0 * Math.Log10(_maxTruePeak);
        info.HasTruePeak = true;
    }
}
