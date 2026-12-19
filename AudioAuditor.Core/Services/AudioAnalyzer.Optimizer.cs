using AudioQualityChecker.Models;
using AudioQualityChecker.Services.Analysis;

namespace AudioQualityChecker.Services;

public static partial class AudioAnalyzer
{
    private static bool DetectOptimizer(AudioFileInfo info, SharedAudioSource? shared = null, CancellationToken ct = default) =>
        OptimizerAnalysis.Detect(info, shared, ct);
    internal static double[] ComputeOptimizerSpectrum(float[] buffer, int channels) => OptimizerAnalysis.ComputeOptimizerSpectrum(buffer, channels);
    private static bool CheckOptimizerArtifacts(double[] spectrum, int sampleRate, int cutoffFreq) =>
        OptimizerAnalysis.CheckOptimizerArtifacts(spectrum, sampleRate, cutoffFreq);
}
