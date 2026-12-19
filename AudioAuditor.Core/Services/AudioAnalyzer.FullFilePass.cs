using AudioQualityChecker.Abstractions;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services.Analysis;

namespace AudioQualityChecker.Services;

public static partial class AudioAnalyzer
{
    private static void RunFullFilePass(string path, AudioFileInfo info, IAnalysisSettings settings,
        CancellationToken ct, SharedAudioSource? shared = null) =>
        FullFileAnalysis.Run(path, info, settings, ct, shared);
}
