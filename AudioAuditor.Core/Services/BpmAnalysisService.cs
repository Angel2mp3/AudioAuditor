using AudioQualityChecker.Models;
using AudioQualityChecker.Services.Analysis;

namespace AudioQualityChecker.Services;

public static class BpmAnalysisService
{
    public static BpmAnalysisResult Analyze(string path, double durationSeconds = 0, CancellationToken cancellationToken = default)
    {
        try
        {
            using var lease = AudioLease.Open(path, null, cancellationToken);
            return BpmEstimator.Analyze(lease.Samples, durationSeconds, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        { return new(BpmDetectionStatus.Error, Details: "Tempo analysis could not complete: " + ex.Message); }
    }
}
