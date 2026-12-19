using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

public static class AiEvidencePipeline
{
    public static AiDetectionReport Analyze(
        string filePath,
        TagLib.File? sharedTagFile = null,
        AiDetectionMode mode = AiDetectionMode.Standard,
        CancellationToken cancellationToken = default)
        => Analyze(filePath, sharedTagFile, mode, cancellationToken, deferLocalNeuralChecks: false);

    public static AiDetectionReport Analyze(string filePath, TagLib.File? sharedTagFile,
        AiDetectionMode mode, CancellationToken cancellationToken, bool deferLocalNeuralChecks)
    {
        var report = new AiDetectionReport();
        cancellationToken.ThrowIfCancellationRequested();
        report.Add(C2paProvenanceDetector.Analyze(filePath, cancellationToken));

        cancellationToken.ThrowIfCancellationRequested();
        var declared = AiWatermarkDetector.Detect(filePath, sharedTagFile);
        report.Add(new AiEvidenceRecord
        {
            DetectorId = "declared-metadata",
            DetectorVersion = "1",
            Kind = AiEvidenceKind.DeclaredMetadata,
            Outcome = declared.IsAiDetected ? AiEvidenceOutcome.Detected : AiEvidenceOutcome.NotDetected,
            Strength = AiEvidenceStrength.SelfDeclared,
            Signal = declared.IsAiDetected ? declared.Summary : "AI metadata markers",
            Confidence = declared.IsAiDetected ? declared.Confidence : null,
            CheckedAtUtc = DateTime.UtcNow,
            Details = declared.Sources.ToList()
        });

        if (mode != AiDetectionMode.Fast && LocalNeuralDetectorPackService.IsInstalled)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (deferLocalNeuralChecks)
            {
                foreach (string id in mode == AiDetectionMode.Thorough
                             ? new[] { "audioseal", "perth", "wavmark" } : new[] { "audioseal", "perth" })
                    report.Add(new AiEvidenceRecord
                    {
                        DetectorId = id, Kind = AiEvidenceKind.EmbeddedWatermark,
                        Strength = AiEvidenceStrength.Authoritative, Outcome = AiEvidenceOutcome.NotRun,
                        IsPending = true, Signal = "Local AI check pending",
                        Details = { "Local AI analysis is queued. This result is incomplete." }
                    });
                return report;
            }
            foreach (AiEvidenceRecord record in LocalNeuralDetectorPackService
                         .AnalyzeAsync(filePath, mode, cancellationToken: cancellationToken)
                         .GetAwaiter().GetResult())
                report.Add(record);
        }

        return report;
    }

    public static bool IsLocalNeuralRecord(AiEvidenceRecord record) =>
        record.DetectorId is "audioseal" or "perth" or "wavmark" or "local-neural-pack";

    /// <summary>Completes only the queued local stage, retaining provenance, heuristics and online results.</summary>
    public static void CompleteLocalNeural(AudioFileInfo file, IEnumerable<AiEvidenceRecord> evidence)
    {
        var records = file.AiEvidenceReport.Evidence;
        int insertion = records.FindIndex(IsLocalNeuralRecord);
        if (insertion < 0) insertion = records.Count;
        records.RemoveAll(IsLocalNeuralRecord);
        records.InsertRange(Math.Min(insertion, records.Count), evidence);
        var confirmed = records.FirstOrDefault(e => !e.IsRemote
            && e.Kind != AiEvidenceKind.AcousticHeuristic && e.IsConfirmedEvidence);
        file.IsAiGenerated = confirmed != null;
        file.AiSource = confirmed == null ? "" : confirmed.Provider.Length > 0
            ? $"{confirmed.Signal} ({confirmed.Provider})" : confirmed.Signal;
        file.AiSources = confirmed?.Details.ToList() ?? new();
        file.AiConfidence = confirmed == null ? 0 : confirmed.Confidence ?? 1.0;
        file.IsLocalAiPending = false;
        file.NotifyAiEvidenceChanged();
    }
}
