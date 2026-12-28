using System.Buffers.Binary;
using System.Numerics;
using AudioQualityChecker.Models;
using NAudio.Wave;
using static AudioQualityChecker.Services.AudioAnalyzer;

namespace AudioQualityChecker.Services.Analysis;

internal sealed class LufsContributor : IFullFileAnalysisContributor
{
    public double? IntegratedLoudness { get; private set; }

    private readonly int _channels;
    private readonly BiquadState[] _preFilters;
    private readonly BiquadState[] _rlbFilters;
    private readonly BiquadCoefficients _preCoefficients;
    private readonly BiquadCoefficients _rlbCoefficients;
    private readonly int _blockSamples;
    private readonly int _stepSamples;
    private readonly double[] _gateBuffer;
    private readonly List<double> _blockLoudness = new();
    /// <summary>Loudness of every 400 ms block, so several files can be gated together as one album.</summary>
    internal IReadOnlyList<double> BlockLoudness => _blockLoudness;
    private readonly double[] _channelWeight;
    private int _gatePosition;
    private int _gateCount;
    private int _stepCounter;
    // Loudness Range (EBU Tech 3342) reads 3 s short-term blocks at a 100 ms hop. It keeps its
    // own 100 ms power steps so the integrated measurement above is unchanged.
    private readonly List<double> _stepPowers = new();
    private double _stepPowerSum;
    private int _stepPowerFill;
    public LufsContributor(int sampleRate, int channels)
    {
        _channels = channels;
        _preFilters = new BiquadState[channels];
        _rlbFilters = new BiquadState[channels];
        for (int ch = 0; ch < channels; ch++)
        {
            _preFilters[ch] = new BiquadState();
            _rlbFilters[ch] = new BiquadState();
        }

        GetKWeightingCoefficients(sampleRate, out _preCoefficients, out _rlbCoefficients);
        _blockSamples = (int)(sampleRate * 0.4);
        _stepSamples = (int)(sampleRate * 0.1);
        _gateBuffer = new double[_blockSamples];
        _channelWeight = new double[channels];
        Array.Fill(_channelWeight, 1);
    }

    /// <summary>
    /// Applies the speaker mask in WAVEFORMATEXTENSIBLE interleave order.
    /// </summary>
    internal bool SetWaveChannelMask(uint mask)
    {
        const uint front = 0x007, lfe = 0x008, surround = 0x730;
        if ((mask & ~(front | lfe | surround)) != 0 || BitOperations.PopCount(mask) != _channels)
            return false;
        for (int channel = 0; channel < _channels; channel++)
        {
            uint speaker = 1u << BitOperations.TrailingZeroCount(mask);
            _channelWeight[channel] = speaker == lfe ? 0 : (speaker & surround) != 0 ? 1.41 : 1;
            mask &= mask - 1;
        }
        return true;
    }

    internal bool SetWaveChannelLayout(WaveFormat format)
        => SetWaveChannelMask(ReadWaveChannelMask(format));

    internal static uint ReadWaveChannelMask(WaveFormat format)
    {
        if (format is WaveFormatExtraData { Encoding: WaveFormatEncoding.Extensible, ExtraSize: >= 22 } extra)
            return BinaryPrimitives.ReadUInt32LittleEndian(extra.ExtraData.AsSpan(2, 4));
        if (format is not WaveFormatExtensible) return 0;
        using var serialized = new MemoryStream();
        using var writer = new BinaryWriter(serialized);
        format.Serialize(writer);
        // NAudio writes the chunk size before WAVEFORMATEXTENSIBLE, whose mask is at offset 20.
        return BinaryPrimitives.ReadUInt32LittleEndian(serialized.GetBuffer().AsSpan(24, 4));
    }

    internal bool SetTrueHdChannelLabels(IReadOnlyList<string> labels)
    {
        if (labels.Count != _channels || labels.Any(l => l is not ("L" or "R" or "C" or "LFE" or "LFE2" or "Ls" or "Rs" or "Lb" or "Rb" or "Lsc" or "Rsc" or "Cb" or "Lsd" or "Rsd" or "Lw" or "Rw")))
            return false;
        for (int ch = 0; ch < _channels; ch++)
            _channelWeight[ch] = labels[ch] is "LFE" or "LFE2" ? 0 : labels[ch] is "Ls" or "Rs" or "Lb" or "Rb" or "Lsd" or "Rsd" or "Cb" ? 1.41 : 1;
        return true;
    }

    public void ProcessBlock(float[] buffer, float[] maxAbs, int frames, int channels)
    {
        for (int i = 0; i < frames; i++)
        {
            int offset = i * channels;
            double weightedSum = 0;
            for (int ch = 0; ch < _channels; ch++)
            {
                double sample = buffer[offset + ch];
                sample = ApplyBiquad(ref _preFilters[ch], _preCoefficients, sample);
                sample = ApplyBiquad(ref _rlbFilters[ch], _rlbCoefficients, sample);
                weightedSum += _channelWeight[ch] * sample * sample;
            }

            _stepPowerSum += weightedSum;
            if (++_stepPowerFill == _stepSamples)
            {
                _stepPowers.Add(_stepPowerSum / _stepSamples);
                _stepPowerSum = 0;
                _stepPowerFill = 0;
            }

            _gateBuffer[_gatePosition] = weightedSum;
            _gatePosition = (_gatePosition + 1) % _blockSamples;
            _gateCount = Math.Min(_gateCount + 1, _blockSamples);
            _stepCounter++;
            if (_stepCounter >= _stepSamples && _gateCount >= _blockSamples)
            {
                _stepCounter = 0;
                double sum = 0;
                for (int k = 0; k < _blockSamples; k++)
                    sum += _gateBuffer[k];
                double meanPower = sum / _blockSamples;
                if (meanPower > 1e-20)
                    _blockLoudness.Add(-0.691 + 10.0 * Math.Log10(meanPower));
            }
        }
    }

    public void Complete(AudioFileInfo info)
    {
        if (LoudnessRange(_stepPowers) is { } range)
        {
            info.LoudnessRange = Math.Round(range, 1);
            info.HasLoudnessRange = true;
        }

        if (Integrate(_blockLoudness) is not double integratedLoudness) return;
        IntegratedLoudness = integratedLoudness;
        info.IntegratedLufs = Math.Round(integratedLoudness, 1);
        info.HasLufs = true;
    }

    /// <summary>BS.1770 gating over 400 ms blocks. Null when none is above the absolute gate.</summary>
    internal static double? Integrate(IReadOnlyList<double> blocks)
    {
        double sum = 0;
        int count = 0;
        foreach (double loudness in blocks)
        {
            if (!(loudness > -70)) continue;
            sum += Math.Pow(10, (loudness + 0.691) / 10.0);
            count++;
        }
        if (count == 0) return null;
        double absLoudness = -0.691 + 10.0 * Math.Log10(sum / count);
        double relThreshold = absLoudness - 10.0;
        sum = 0;
        count = 0;
        foreach (double loudness in blocks)
        {
            if (!(loudness > -70 && loudness > relThreshold)) continue;
            sum += Math.Pow(10, (loudness + 0.691) / 10.0);
            count++;
        }
        return count == 0 ? null : -0.691 + 10.0 * Math.Log10(sum / count);
    }

    /// <summary>
    /// EBU Tech 3342 Loudness Range from 100 ms mean-square steps: 3 s short-term blocks at a
    /// 100 ms hop, gated at -70 LUFS absolute and 20 LU below their power mean, then the spread
    /// between the 10th and 95th percentiles. Null when no block survives (under 3 s, or silence).
    /// </summary>
    internal static double? LoudnessRange(IReadOnlyList<double> stepPowers)
    {
        const int window = 30;
        if (stepPowers.Count < window) return null;
        var blocks = new List<double>(stepPowers.Count - window + 1);
        double running = 0;
        for (int i = 0; i < stepPowers.Count; i++)
        {
            running += stepPowers[i];
            if (i >= window) running -= stepPowers[i - window];
            if (i < window - 1) continue;
            double power = running / window;
            if (power > 0 && -0.691 + 10.0 * Math.Log10(power) > -70) blocks.Add(power);
        }
        if (blocks.Count == 0) return null;
        double relativeGate = -0.691 + 10.0 * Math.Log10(blocks.Average()) - 20;
        var gated = blocks.Select(power => -0.691 + 10.0 * Math.Log10(power))
            .Where(loudness => loudness >= relativeGate).Order().ToArray();
        if (gated.Length == 0) return null;
        double Percentile(double p) => gated[(int)((gated.Length - 1) * p + 0.5)];
        return Math.Max(0, Percentile(0.95) - Percentile(0.10));
    }
}
