using NAudio.Wave;

namespace AudioQualityChecker.Services;

internal sealed class TrueHdStereoSampleProvider : ISampleProvider
{
    private readonly ISampleProvider source;
    private readonly float[] buffer;
    private readonly double[] left, right;
    private readonly double headroom;
    internal TrueHdStereoSampleProvider(ISampleProvider source, IReadOnlyList<string> labels)
    {
        this.source = source;
        int channels = source.WaveFormat.Channels;
        if (labels.Count != channels) throw new NotSupportedException("This multichannel MLP presentation has no supported stereo channel map.");
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
        buffer = new float[4096 * channels]; left = new double[channels]; right = new double[channels];
        for (int i = 0; i < channels; i++)
        {
            string label = labels[i];
            if (label is "LFE" or "LFE2") continue;
            if (label == "L") left[i] = 1;
            else if (label == "R") right[i] = 1;
            else if (label is "C" or "Cb" or "Tc" or "Tfc" or "Tbc") left[i] = right[i] = Math.Sqrt(0.5);
            else if (label.StartsWith('L') || label is "Tfl" or "Tsl" or "Tbl") left[i] = Math.Sqrt(0.5);
            else if (label.StartsWith('R') || label is "Tfr" or "Tsr" or "Tbr") right[i] = Math.Sqrt(0.5);
            else throw new NotSupportedException("The multichannel presentation has an unknown stereo channel map.");
        }
        headroom = Math.Max(1, Math.Max(left.Sum(), right.Sum()));
    }
    public WaveFormat WaveFormat { get; }
    public int Read(float[] destination, int offset, int count)
    {
        int channels = source.WaveFormat.Channels;
        int frames = Math.Min(count / 2, buffer.Length / channels);
        int read = source.Read(buffer, 0, frames * channels);
        if (read % channels != 0) throw new InvalidDataException("Incomplete multichannel PCM frame.");
        for (int frame = 0; frame < read / channels; frame++)
        {
            double l = 0, r = 0;
            for (int ch = 0; ch < channels; ch++) { l += buffer[frame * channels + ch] * left[ch]; r += buffer[frame * channels + ch] * right[ch]; }
            destination[offset + frame * 2] = (float)(l / headroom); destination[offset + frame * 2 + 1] = (float)(r / headroom);
        }
        return read / channels * 2;
    }
}
