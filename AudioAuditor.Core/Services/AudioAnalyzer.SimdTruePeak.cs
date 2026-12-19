using AudioQualityChecker.Services.Analysis;
using System.Numerics;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

public static partial class AudioAnalyzer
{
    internal static IFullFileAnalysisContributor CreateTruePeakContributor(int channels, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (DspBackend.Value?.CreateTruePeak(channels, ct) is { } contributor) return contributor;
        }
        catch (OperationCanceledException) { throw; }
        catch { /* No samples have been consumed; the CPU can start from the same boundary. */ }
        return CreateCpuTruePeak(channels);
    }

    internal static IFullFileAnalysisContributor CreateCpuTruePeak(int channels) =>
        Vector.IsHardwareAccelerated && !ReferenceDsp.Value ? new SimdTruePeakContributor(channels) : new TruePeakContributor(channels);

    internal sealed class SimdTruePeakContributor(int channels) : IFullFileAnalysisContributor
    {
        private readonly double[][] _phases = GetOversamplingPhases();
        private readonly double[][] _history = Enumerable.Range(0, channels).Select(_ => new double[TruePeakWarmupFrames]).ToArray();
        private double[] _samples = new double[4096 + TruePeakWarmupFrames];
        private long _frames;
        private double _peak;

        public void ProcessBlock(float[] buffer, float[] maxAbs, int frames, int stride)
        {
            const int history = TruePeakWarmupFrames;
            if (_samples.Length < frames + history) Array.Resize(ref _samples, frames + history);
            int width = Vector<double>.Count;
            var maximum = new Vector<double>(_peak);
            for (int ch = 0; ch < channels; ch++)
            {
                _history[ch].CopyTo(_samples, 0);
                for (int i = 0; i < frames; i++) _samples[history + i] = buffer[i * stride + ch];
                int frame = 0;
                int firstInterpolated = (int)Math.Min(frames, Math.Max(0, TruePeakWarmupFrames - _frames));
                for (; frame < firstInterpolated; frame++)
                    KeepMaximum(Math.Abs(_samples[history + frame]));
                for (; frame <= frames - width; frame += width)
                {
                    KeepMaximum(ref maximum, Vector.Abs(new Vector<double>(_samples, history + frame)));
                    var first = Vector<double>.Zero; var second = Vector<double>.Zero; var third = Vector<double>.Zero;
                    for (int tap = 0; tap < TruePeakTaps; tap++)
                    {
                        var samples = new Vector<double>(_samples, history + frame - tap);
                        first += samples * new Vector<double>(_phases[1][tap]);
                        second += samples * new Vector<double>(_phases[2][tap]);
                        third += samples * new Vector<double>(_phases[3][tap]);
                    }
                    KeepMaximum(ref maximum, Vector.Abs(first));
                    KeepMaximum(ref maximum, Vector.Abs(second));
                    KeepMaximum(ref maximum, Vector.Abs(third));
                }
                for (; frame < frames; frame++)
                {
                    KeepMaximum(Math.Abs(_samples[history + frame]));
                    double first = 0, second = 0, third = 0;
                    for (int tap = 0; tap < TruePeakTaps; tap++)
                    {
                        double sample = _samples[history + frame - tap];
                        first += sample * _phases[1][tap]; second += sample * _phases[2][tap]; third += sample * _phases[3][tap];
                    }
                    KeepMaximum(Math.Abs(first)); KeepMaximum(Math.Abs(second)); KeepMaximum(Math.Abs(third));
                }
                Array.Copy(_samples, frames, _history[ch], 0, history);
            }
            _frames += frames;
            for (int lane = 0; lane < width; lane++) KeepMaximum(maximum[lane]);
        }

        private static void KeepMaximum(ref Vector<double> current, Vector<double> candidate) =>
            current = Vector.ConditionalSelect(Vector.GreaterThan(candidate, current), candidate, current);
        private void KeepMaximum(double candidate) { if (candidate > _peak) _peak = candidate; }

        public void Complete(AudioFileInfo info)
        {
            if (_peak <= 1e-10) return;
            info.TruePeakDbTP = 20 * Math.Log10(_peak);
            info.HasTruePeak = true;
        }
    }
}
