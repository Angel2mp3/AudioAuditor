using System.Numerics;
using AudioQualityChecker.Models;
using NAudio.Wave;

namespace AudioQualityChecker.Services.Analysis;

/// <summary>
/// Measures how many of a lossless file's declared bits actually carry audio.
///
/// Samples arrive as floats scaled by 2^(bits-1), which every PCM path used for analysis
/// produces exactly for 16/20/24-bit integers. Multiplying back gives the original integers,
/// and their common trailing zeros are the padding. Any sample that does not land exactly on
/// the integer grid means the decode was not bit-exact, and the result is Inconclusive rather
/// than a guess.
/// </summary>
internal sealed class BitDepthContributor : IFullFileAnalysisContributor
{
    /// <summary>Below this share of samples using sub-16-bit precision the file is called LikelyPadded.</summary>
    internal const double LikelyPaddedFraction = 0.001;

    private readonly int _declaredBits;
    private readonly bool _allow32BitClassification;
    // 32-bit files (integer or float) are measured on the 24-bit grid: a float carries at most 24
    // significant bits, so that is the finest grid the decoded samples can be checked against.
    private readonly int _gridBits;
    private readonly double _scale;
    private readonly long _lowMask;
    private long _orBits;
    private long _nonZero;
    private long _lowBitSamples;
    private bool _offGrid;

    internal BitDepthContributor(int declaredBits, bool allow32BitClassification = true)
    {
        _declaredBits = declaredBits;
        _allow32BitClassification = allow32BitClassification;
        _gridBits = Math.Min(declaredBits, 24);
        _scale = 1L << (_gridBits - 1);
        _lowMask = (1L << (_gridBits - 16)) - 1;
    }

    /// <summary>Lossless PCM with more than 16 declared bits. 16-bit files have nothing to pad.</summary>
    internal static bool Applies(AudioFileInfo info)
        => info.BitsPerSample is 20 or 24 or 32 && AudioAnalyzer.IsLosslessFile(info);

    /// <summary>
    /// True when the decoder hands analysis a PCM stream narrower than the file declares — two
    /// fallback paths convert to 16-bit, which would make any 24-bit file look padded.
    /// </summary>
    internal static bool IsNarrowingReader(object? reader, int declaredBits)
        => reader is WaveStream { WaveFormat: { Encoding: WaveFormatEncoding.Pcm } format }
           && format.BitsPerSample < declaredBits;

    internal static bool CanClassify32Bit(string path) =>
        // WavPack's established 24-bit-in-32 encoding uses the same measurements as before.
        Path.GetExtension(path).Equals(".wv", StringComparison.OrdinalIgnoreCase) || IsIeeeFloat32(path);

    internal static bool IsIeeeFloat32(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".wav" or ".wave" or ".bwf" or ".rf64")) return false;
        try
        {
            using var reader = new WaveFileReader(path);
            var format = reader.WaveFormat;
            if (format.Encoding == WaveFormatEncoding.IeeeFloat) return true;
            Guid subtype = format switch
            {
                WaveFormatExtensible extensible => extensible.SubFormat,
                WaveFormatExtraData { ExtraSize: >= 22 } extra => new Guid(extra.ExtraData.AsSpan(6, 16)),
                _ => Guid.Empty
            };
            return subtype == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException
            or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    public void ProcessBlock(float[] buffer, float[] maxAbs, int frames, int channels)
    {
        if (_offGrid) return;
        int count = frames * channels;
        for (int i = 0; i < count; i++)
        {
            double v = buffer[i] * _scale;
            long iv = (long)v;
            if (iv != v)
            {
                _offGrid = true;
                return;
            }
            if (iv == 0) continue;
            _nonZero++;
            _orBits |= iv;
            if ((iv & _lowMask) != 0) _lowBitSamples++;
        }
    }

    public void Complete(AudioFileInfo info)
    {
        var evidence = info.Resolution ?? new ResolutionEvidence();
        evidence.DeclaredBits = _declaredBits;
        evidence.BitDepth = Classify(out int used, out double lowFraction);
        evidence.UsedBits = used;
        evidence.LowBitSampleFraction = lowFraction;
        info.Resolution = evidence;
    }

    internal BitDepthVerdict Classify(out int usedBits, out double lowFraction)
    {
        usedBits = 0;
        lowFraction = 0;
        // Float decoding can hide genuine low bits in 32-bit integer audio, making full-width
        // content indistinguishable from padding. Other integer formats stay inconclusive; the
        // established WavPack and IEEE-float paths retain their existing measurements.
        if (_declaredBits == 32 && !_allow32BitClassification) return BitDepthVerdict.Inconclusive;
        if (_offGrid)
        {
            // Float decoding cannot prove 32-bit integer LSB usage. Off-grid values show that the
            // source was not represented exactly on the measured grid, not that it was full-width.
            return BitDepthVerdict.Inconclusive;
        }
        if (_nonZero == 0) return BitDepthVerdict.Inconclusive;

        int gridUsed = _gridBits - BitOperations.TrailingZeroCount((ulong)_orBits);
        lowFraction = (double)_lowBitSamples / _nonZero;
        if (gridUsed < _gridBits || (_declaredBits == 32 && gridUsed <= 24))
        {
            usedBits = gridUsed;
            return BitDepthVerdict.Padded;
        }
        usedBits = _declaredBits;
        return lowFraction < LikelyPaddedFraction ? BitDepthVerdict.LikelyPadded : BitDepthVerdict.FullWidth;
    }
}
