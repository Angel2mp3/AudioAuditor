using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

public sealed class GuidanceAndCompatibilityTests
{
    [Theory]
    [InlineData(false, 0, 0, GuidanceMode.FirstRun)]
    [InlineData(true, 0, 0, GuidanceMode.Update)]
    [InlineData(true, 1, 1, GuidanceMode.Update)]
    [InlineData(true, 1, 2, GuidanceMode.None)]
    [InlineData(false, 1, 2, GuidanceMode.None)]
    public void GuidanceUsesCompletionAndContentRevision(bool complete, int tutorial, int highlights, GuidanceMode expected) =>
        Assert.Equal(expected, GuidanceState.Select(complete, tutorial, highlights));

    [Fact]
    public void UncertainTempoKeepsItsNumberFirst()
    {
        var row = new AudioFileInfo { TempoAnalysis = new(BpmDetectionStatus.Uncertain, 128.5) };
        Assert.Equal("128.5 ?", row.DetectedBpmDisplay);
        row.TempoAnalysis = new(BpmDetectionStatus.Estimated, 128.5);
        Assert.Equal("128.5", row.DetectedBpmDisplay);
    }

    [Fact]
    public void NewAnalysisFieldsSurviveReportCopies()
    {
        var row = new AudioFileInfo { Bpm = 90, ReportedBpm = 90,
            TempoAnalysis = new(BpmDetectionStatus.Uncertain, 180, 90, "Ambiguous meter"),
            Integrity = new(AudioIntegrityStatus.Incomplete, "Decode", "Checksum not available") };
        var copy = row.CreateReportCopy();
        Assert.Equal(row.TempoAnalysis, copy.TempoAnalysis);
        Assert.Equal(row.Integrity, copy.Integrity);
        Assert.Equal(90, copy.Bpm);
        Assert.Equal(90, copy.ReportedBpm);
        Assert.Contains("differs", copy.BpmDetails);
        string fingerprint = new AnalysisSettingsSnapshot().CacheFingerprint;
        Assert.NotEqual(fingerprint, new AnalysisSettingsSnapshot { EnableIntegrityVerification = true }.CacheFingerprint);
    }

    [Fact]
    public void LegacyBpmDoesNotAcquireAnInventedSource()
    {
        var row = new AudioFileInfo { Bpm = 123 };
        Assert.Null(row.ReportedBpm); Assert.Null(row.DetectedBpm);
        Assert.Contains("Legacy BPM: 123", row.BpmDetails);
        Assert.Equal("Not checked", row.IntegrityDisplay);
    }

    [Fact]
    public void ReportsAndCacheRetainIndependentTempoAndIntegrityEvidence()
    {
        string path = BpmAccuracyTests.WritePulse(120, seconds: 1), report = path + ".csv";
        try
        {
            var row = new AudioFileInfo
            {
                FilePath = path, FileName = Path.GetFileName(path), FileSizeBytes = new FileInfo(path).Length,
                ReportedBpm = 90, Bpm = 90, TempoAnalysis = new(BpmDetectionStatus.Uncertain, 180, 90, "Ambiguous meter"),
                Integrity = new(AudioIntegrityStatus.Incomplete, "Full decode", "No stored checksum")
            };
            string fingerprint = new AnalysisSettingsSnapshot().CacheFingerprint;
            ScanCacheService.Set(row, fingerprint);
            Assert.True(ScanCacheService.TryGet(path, row.FileSizeBytes, File.GetLastWriteTimeUtc(path), fingerprint, out var cached));
            Assert.Equal(row.TempoAnalysis, cached!.TempoAnalysis); Assert.Equal(row.Integrity, cached.Integrity);
            ExportService.Export(new[] { row }, report);
            var restored = Assert.Single(ReportImportService.Read(report).Rows);
            Assert.Equal(row.ReportedBpm, restored.ReportedBpm); Assert.Equal(row.TempoAnalysis, restored.TempoAnalysis);
            Assert.Equal(row.Integrity, restored.Integrity);
        }
        finally { File.Delete(path); File.Delete(report); }
    }
}
