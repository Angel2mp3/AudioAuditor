using AudioQualityChecker.Abstractions;
using AudioQualityChecker.Models;
using static AudioQualityChecker.Services.AudioAnalyzer;

namespace AudioQualityChecker.Services.Analysis;

internal sealed class SilenceContributor : IFullFileAnalysisContributor
{
    private readonly IAnalysisSettings _settings;
    private readonly int _sampleRate;
    private readonly double _minMidGapMs;
    private readonly long _edgeFrames;
    private long _leadingSamples;
    private bool _foundAudio;
    private long _currentPosition;
    private long _runStart = -1;
    private int _midGaps;
    private double _totalMidSilenceMs;
    private long _lastSilenceRunLength;
    // The recording's length is not known until the end, so gaps wait here with their end
    // position while edges are being skipped.
    private readonly List<(long End, double Ms)> _gaps = new();
    public SilenceContributor(IAnalysisSettings settings, int sampleRate)
    {
        _settings = settings;
        _sampleRate = sampleRate;
        _minMidGapMs = settings.Silence.MinGapEnabled ? settings.Silence.MinGapSeconds * 1000.0 : 500.0;
        _edgeFrames = settings.Silence.SkipEdgesEnabled ? (long)(settings.Silence.SkipEdgeSeconds * sampleRate) : 0;
    }

    public void ProcessBlock(float[] buffer, float[] maxAbs, int frames, int channels)
    {
        for (int i = 0; i < frames; i++)
        {
            float frameMax = maxAbs[i];
            if (!_foundAudio)
            {
                if (frameMax > SilenceThresholdLinear)
                    _foundAudio = true;
                else
                    _leadingSamples++;
            }

            if (!_foundAudio)
                continue;
            if (frameMax <= SilenceThresholdLinear)
            {
                if (_runStart < 0)
                    _runStart = _currentPosition;
            }
            else
            {
                if (_runStart >= 0)
                {
                    long runFrames = _currentPosition - _runStart;
                    double runMs = (double)runFrames / _sampleRate * 1000.0;
                    if (runMs >= _minMidGapMs)
                    {
                        bool inEdge = _edgeFrames > 0 && (_leadingSamples + _runStart) < _edgeFrames;
                        if (!inEdge)
                        {
                            if (_edgeFrames > 0) _gaps.Add((_leadingSamples + _currentPosition, runMs));
                            _midGaps++;
                            _totalMidSilenceMs += runMs;
                        }
                    }

                    _runStart = -1;
                }
            }

            _currentPosition++;
        }
    }

    public void Complete(AudioFileInfo info)
    {
        info.SilenceNotChecked = false;
        info.LeadingSilenceMs = Math.Round((double)_leadingSamples / _sampleRate * 1000.0, 0);
        if (_runStart >= 0)
            _lastSilenceRunLength = _currentPosition - _runStart;
        info.TrailingSilenceMs = Math.Round((double)_lastSilenceRunLength / _sampleRate * 1000.0, 0);
        long edgeStart = _leadingSamples + _currentPosition - _edgeFrames;
        foreach (var (end, ms) in _gaps)
        {
            if (end <= edgeStart) continue;
            _midGaps--;
            _totalMidSilenceMs -= ms;
        }
        info.MidTrackSilenceGaps = _midGaps;
        info.TotalMidSilenceMs = Math.Round(_totalMidSilenceMs, 0);
        bool leadingExcessive = !_settings.Silence.SkipEdgesEnabled && info.LeadingSilenceMs > 5000;
        bool trailingExcessive = !_settings.Silence.SkipEdgesEnabled && info.TrailingSilenceMs > 10000;
        info.HasExcessiveSilence = leadingExcessive || trailingExcessive || _midGaps > 0;
    }
}
