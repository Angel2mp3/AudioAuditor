using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services.Analysis;

internal interface IFullFileAnalysisContributor
{
    /// <param name = "buffer">Interleaved samples for the block.</param>
    /// <param name = "maxAbs">Per-frame maximum absolute sample across channels.</param>
    /// <param name = "frames">Number of valid frames in the block.</param>
    /// <param name = "channels">Channel count (the interleave stride).</param>
    void ProcessBlock(float[] buffer, float[] maxAbs, int frames, int channels);
    void Complete(AudioFileInfo info);
}
