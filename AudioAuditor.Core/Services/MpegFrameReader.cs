using NAudio.Wave;
using NLayer;

namespace AudioQualityChecker.Services;

// NAudio indexes the 576-sample Layer III frames in lower-rate MPEG streams correctly.
// NLayer supplies the managed PCM decoder in place of the Windows ACM decompressor.
internal sealed class MpegFrameReader(WaveFormat format) : IMp3FrameDecompressor, IMpegFrame
{
    private readonly MpegFrameDecoder _decoder = new();
    private Mp3Frame _frame = null!;
    private int _bit;

    public WaveFormat OutputFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(format.SampleRate, format.Channels);
    public int DecompressFrame(Mp3Frame frame, byte[] dest, int destOffset)
    {
        if (frame.MpegLayer is not (NAudio.Wave.MpegLayer.Layer2 or NAudio.Wave.MpegLayer.Layer3)
            || frame.SampleRate != OutputFormat.SampleRate
            || (frame.ChannelMode == NAudio.Wave.ChannelMode.Mono ? 1 : 2) != OutputFormat.Channels)
            throw new InvalidDataException("MPEG stream changed format during playback.");
        _frame = frame;
        ((IMpegFrame)this).Reset();
        return _decoder.DecodeFrame(this, dest, destOffset);
    }

    public void Reset() => _decoder.Reset();
    public void Dispose() { }
    public int SampleRate => _frame.SampleRate;
    public int SampleRateIndex => (_frame.RawData[2] >> 2) & 3;
    public int FrameLength => _frame.FrameLength;
    public int BitRate => _frame.BitRate;
    public NLayer.MpegVersion Version => _frame.MpegVersion switch
    {
        NAudio.Wave.MpegVersion.Version1 => NLayer.MpegVersion.Version1,
        NAudio.Wave.MpegVersion.Version2 => NLayer.MpegVersion.Version2,
        _ => NLayer.MpegVersion.Version25
    };
    public NLayer.MpegLayer Layer => _frame.MpegLayer == NAudio.Wave.MpegLayer.Layer2
        ? NLayer.MpegLayer.LayerII : NLayer.MpegLayer.LayerIII;
    public MpegChannelMode ChannelMode => (MpegChannelMode)_frame.ChannelMode;
    public int ChannelModeExtension => _frame.ChannelExtension;
    public int SampleCount => _frame.SampleCount;
    public int BitRateIndex => _frame.BitRateIndex;
    public bool IsCopyrighted => _frame.Copyright;
    public bool HasCrc => _frame.CrcPresent;
    public bool IsCorrupted => false;

    // Skip the four-byte MPEG header and optional 16-bit CRC.
    void IMpegFrame.Reset() => _bit = HasCrc ? 48 : 32;
    public int ReadBits(int count)
    {
        if ((uint)count > 32 || _bit + count > _frame.RawData.Length * 8)
            throw new InvalidDataException("Invalid MPEG frame.");
        int value = 0;
        while (count > 0)
        {
            int available = 8 - (_bit & 7);
            int take = Math.Min(available, count);
            int bits = _frame.RawData[_bit >> 3] >> (available - take);
            value = (value << take) | (bits & ((1 << take) - 1));
            _bit += take;
            count -= take;
        }
        return value;
    }
}
