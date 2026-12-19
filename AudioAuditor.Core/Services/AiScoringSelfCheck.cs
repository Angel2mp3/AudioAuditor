using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

/// <summary>
/// Assert-based checks for the AI verdict combination in <see cref="AudioFileInfo"/>. This logic
/// decides whether the app accuses a file of being AI generated, so the properties that matter are
/// pinned here rather than left to be re-derived by whoever next touches the weights:
///   - evidence ordering (a verifiable watermark outranks vague markers),
///   - non-dilution (adding weak evidence can never lower a strong score),
///   - the heuristic ceiling (spectral checks alone can never reach "Yes"),
///   - exoneration (a confident "human" model result silences heuristics but not hard evidence).
/// </summary>
public static class AiScoringSelfCheck
{
    public static void Run()
    {
        // ── A single strong marker is verifiable evidence and must read "Yes" ──
        // This is the regression case: scoring used to be re-derived from the *count* of markers,
        // so one AudioSeal/SynthID/Suno hit scored 65% and displayed as merely "Possible".
        var watermark = new AudioFileInfo { IsAiGenerated = true, AiConfidence = 0.75 };
        Assert(watermark.AiVerdict == "Yes",
            $"one strong marker should be Yes, got {watermark.AiVerdict} ({watermark.AiCombinedConfidence:F0}%)");
        Assert(watermark.HasVerifiableAiEvidence, "a watermark hit is verifiable evidence");
        Assert(watermark.AiEvidenceKind == "watermark", "evidence kind should be 'watermark'");

        // ── Weak markers must rank BELOW a strong one (the ordering that was inverted) ──
        var weakMarkers = new AudioFileInfo { IsAiGenerated = true, AiConfidence = 0.4 };
        Assert(weakMarkers.AiCombinedConfidence < watermark.AiCombinedConfidence,
            "two weak markers must score below one strong marker");

        // ── Adding weak evidence must never LOWER a strong score (noisy-OR, not averaging) ──
        var both = new AudioFileInfo
        {
            IsAiGenerated = true,
            AiConfidence = 0.75,
            ExperimentalAiSuspicious = true,
            ExperimentalAiConfidence = 0.30
        };
        Assert(both.AiCombinedConfidence > watermark.AiCombinedConfidence,
            "a corroborating spectral flag must raise the score, never dilute it");
        Assert(both.AiVerdict == "Yes", "watermark + spectral must stay Yes");

        // ── Heuristics alone can reach "Possible" but never a confident "Yes" ──
        var maxSpectral = new AudioFileInfo { ExperimentalAiSuspicious = true, ExperimentalAiConfidence = 1.0 };
        Assert(maxSpectral.AiVerdict != "Yes",
            $"spectral heuristics alone must never reach Yes, got {maxSpectral.AiCombinedConfidence:F0}%");
        Assert(maxSpectral.AiEvidenceKind == "heuristic", "evidence kind should be 'heuristic'");
        Assert(!maxSpectral.HasVerifiableAiEvidence, "a spectral flag is not verifiable evidence");

        var weakSpectral = new AudioFileInfo { ExperimentalAiSuspicious = true, ExperimentalAiConfidence = 0.25 };
        Assert(weakSpectral.AiVerdict == "No", "a lone weak heuristic must not accuse a file");

        // ── A confident "human" model result silences heuristics ──
        var exonerated = new AudioFileInfo
        {
            ExperimentalAiSuspicious = true,
            ExperimentalAiConfidence = 0.8,
            AiEvidenceReport = Report(Cosmic("not_detected", 0.05))
        };
        Assert(exonerated.AiVerdict == "No",
            $"a COSMIC not-detected result must override a spectral flag, got {exonerated.AiVerdict}");

        // ── …but it must NOT erase a real watermark ──
        var exoneratedButMarked = new AudioFileInfo
        {
            IsAiGenerated = true,
            AiConfidence = 0.75,
            AiEvidenceReport = Report(Cosmic("not_detected", 0.05))
        };
        Assert(exoneratedButMarked.AiVerdict == "Yes",
            "a model opinion must not override an embedded watermark");

        // ── A high COSMIC probability registers on its own ──
        var modelOnly = new AudioFileInfo { AiEvidenceReport = Report(Cosmic("ai", 0.95)) };
        Assert(modelOnly.IsAnyAiDetected, "a 95% COSMIC AI probability must register");
        Assert(modelOnly.AiVerdict == "Yes", $"95% model probability should be Yes, got {modelOnly.AiVerdict}");
        Assert(modelOnly.AiEvidenceKind == "model", "evidence kind should be 'model'");

        // ── A clean file stays clean ──
        var clean = new AudioFileInfo();
        Assert(!clean.IsAnyAiDetected, "an unscanned file must not be flagged");
        Assert(clean.AiVerdict == "No", "an unscanned file must read No");
        Assert(clean.AiDisplay == "No", "a clean file's display is plain 'No'");

        // ── Confidence stays inside 0-100 ──
        var everything = new AudioFileInfo
        {
            IsAiGenerated = true,
            AiConfidence = 1.0,
            ExperimentalAiSuspicious = true,
            ExperimentalAiConfidence = 1.0,
            AiEvidenceReport = Report(Cosmic("ai", 1.0))
        };
        Assert(everything.AiCombinedConfidence <= 100.0 && everything.AiCombinedConfidence >= 0.0,
            $"confidence must stay in 0-100, got {everything.AiCombinedConfidence}");

        CheckByteScanWindows();
        CheckDetectorPackEvidence();
        CheckCoverageTimeline();
        CheckStatisticalEvidence();

        static void Assert(bool ok, string what)
        {
            if (!ok) throw new Exception("AiScoringSelfCheck failed: " + what);
        }
    }

    /// <summary>
    /// Pins the contract between the detector pack's worker and this host. The host rejects the
    /// whole response and kills the worker on any violation, so an over-strict rule here silently
    /// disables local watermark detection for everyone — including users running a pack built
    /// before a detector was added, which is why the detector set is a range and not an equality.
    /// </summary>
    private static void CheckDetectorPackEvidence()
    {
        // ── A pack predating WavMark must keep working after the host learns about WavMark ──
        Assert(LocalNeuralDetectorPackService.ValidateWorkerEvidence(
                new[] { Record("audioseal"), Record("perth") }, out _),
            "a two-detector pack response must stay valid");

        // ── …and a newer three-detector pack must be accepted ──
        Assert(LocalNeuralDetectorPackService.ValidateWorkerEvidence(
                new[] { Record("audioseal"), Record("perth"), Record("wavmark") }, out _),
            "a three-detector pack response must be valid");

        // ── Everything else stays refused ──
        AssertRejected(new[] { Record("audioseal") }, "a response missing perth");
        AssertRejected(new[] { Record("audioseal"), Record("openai") }, "an unknown detector id");
        AssertRejected(new[] { Record("audioseal"), Record("perth"), Record("audioseal") },
            "a duplicated detector id");
        AssertRejected(Array.Empty<AiEvidenceRecord>(), "an empty response");

        // ── Region limits: exceeding them is what makes the host tear the worker down ──
        AssertRejected(WithRegions(r => r.Regions = Spans(65)), "65 located regions");
        AssertRejected(WithRegions(r => r.ScannedRegions = Spans(65)), "65 scanned regions");
        Assert(LocalNeuralDetectorPackService.ValidateWorkerEvidence(
                WithRegions(r => { r.Regions = Spans(64); r.ScannedRegions = Spans(64); }), out _),
            "exactly 64 regions must still be accepted");

        AssertRejected(WithRegions(r => r.Regions = new List<AiEvidenceRegion>
        {
            new() { StartSeconds = 5, EndSeconds = 1 }
        }), "a region that ends before it starts");
        AssertRejected(WithRegions(r => r.Regions = new List<AiEvidenceRegion>
        {
            new() { StartSeconds = -1, EndSeconds = 1 }
        }), "a negative region start");
        AssertRejected(WithRegions(r => r.Regions = new List<AiEvidenceRegion>
        {
            new() { StartSeconds = 0, EndSeconds = 1, Confidence = 1.5 }
        }), "a region confidence above 1");
        AssertRejected(WithRegions(r => r.Regions = new List<AiEvidenceRegion>
        {
            new() { StartSeconds = 0, EndSeconds = double.NaN }
        }), "a non-finite region bound");
        AssertRejected(WithRegions(r => r.ScannedRegions = null!), "a null scanned-region list");

        static AiEvidenceRecord Record(string id) => new()
        {
            DetectorId = id,
            Outcome = AiEvidenceOutcome.NotDetected,
            Signal = "watermark",
            Confidence = 0.1
        };

        static List<AiEvidenceRegion> Spans(int count) =>
            Enumerable.Range(0, count)
                .Select(i => new AiEvidenceRegion { StartSeconds = i, EndSeconds = i + 0.5 })
                .ToList();

        static AiEvidenceRecord[] WithRegions(Action<AiEvidenceRecord> mutate)
        {
            var audioseal = Record("audioseal");
            mutate(audioseal);
            return new[] { audioseal, Record("perth") };
        }

        static void AssertRejected(IReadOnlyList<AiEvidenceRecord> evidence, string what) =>
            Assert(!LocalNeuralDetectorPackService.ValidateWorkerEvidence(evidence, out _),
                what + " must be rejected");

        static void Assert(bool ok, string what)
        {
            if (!ok) throw new Exception("AiScoringSelfCheck failed: " + what);
        }
    }

    /// <summary>
    /// The coverage track is the app's answer to "what did "not detected" actually rule out". If
    /// unchecked audio renders as checked-and-clean, the UI overstates the evidence, so the
    /// three-way split is pinned here.
    /// </summary>
    private static void CheckCoverageTimeline()
    {
        // ── A detector that sampled 20s of a 100s file must leave 80s marked "not checked" ──
        var sampled = new AiEvidenceRecord
        {
            ScannedRegions = { Span(10, 30) }
        };
        var segments = AiCoverageTimeline.Build(sampled, 100);
        Assert(segments.Count == 3, $"expected 3 segments, got {segments.Count}");
        AssertSegment(segments[0], 0, 10, AiCoverageKind.NotChecked);
        AssertSegment(segments[1], 10, 30, AiCoverageKind.CheckedClean);
        AssertSegment(segments[2], 30, 100, AiCoverageKind.NotChecked);
        Assert(segments.Where(s => s.Kind == AiCoverageKind.NotChecked)
                   .Sum(s => s.EndSeconds - s.StartSeconds) == 80,
            "80 seconds must remain unchecked");

        // ── A located watermark outranks the checked-clean span containing it ──
        var located = new AiEvidenceRecord
        {
            ScannedRegions = { Span(0, 20) },
            Regions = { Span(5, 8) }
        };
        var split = AiCoverageTimeline.Build(located, 20);
        Assert(split.Count == 3, $"expected 3 segments, got {split.Count}");
        AssertSegment(split[0], 0, 5, AiCoverageKind.CheckedClean);
        AssertSegment(split[1], 5, 8, AiCoverageKind.Watermarked);
        AssertSegment(split[2], 8, 20, AiCoverageKind.CheckedClean);

        // ── Overlapping scanned spans must not produce duplicate or zero-width segments ──
        var overlapping = new AiEvidenceRecord
        {
            ScannedRegions = { Span(0, 10), Span(5, 15), Span(15, 20) }
        };
        var flattened = AiCoverageTimeline.Build(overlapping, 30);
        Assert(flattened.Count == 2, $"overlaps should flatten to 2 segments, got {flattened.Count}");
        AssertSegment(flattened[0], 0, 20, AiCoverageKind.CheckedClean);
        AssertSegment(flattened[1], 20, 30, AiCoverageKind.NotChecked);

        // ── Regions running past the decoded duration must be clamped, not drawn off the end ──
        var overrun = new AiEvidenceRecord { ScannedRegions = { Span(0, 500) } };
        var clamped = AiCoverageTimeline.Build(overrun, 30);
        Assert(clamped.Count == 1 && clamped[0].EndSeconds == 30,
            "a span longer than the file must be clamped to the file");

        // ── An unknown duration draws nothing rather than guessing ──
        Assert(AiCoverageTimeline.Build(sampled, 0).Count == 0,
            "an unknown duration must produce no timeline");

        // ── A detector that reported no coverage must not read as "checked the whole file" ──
        var noCoverage = AiCoverageTimeline.Build(new AiEvidenceRecord(), 60);
        Assert(noCoverage.Count == 1 && noCoverage[0].Kind == AiCoverageKind.NotChecked,
            "absent coverage data must render as not checked, never as clean");

        static AiEvidenceRegion Span(double start, double end) =>
            new() { StartSeconds = start, EndSeconds = end };

        static void AssertSegment(AiCoverageSegment segment, double start, double end,
            AiCoverageKind kind)
        {
            Assert(segment.Kind == kind
                   && Math.Abs(segment.StartSeconds - start) < 1e-9
                   && Math.Abs(segment.EndSeconds - end) < 1e-9,
                $"expected {kind} {start}-{end}s, got {segment.Kind} "
                + $"{segment.StartSeconds}-{segment.EndSeconds}s");
        }

        static void Assert(bool ok, string what)
        {
            if (!ok) throw new Exception("AiScoringSelfCheck failed: " + what);
        }
    }

    /// <summary>
    /// Verifies the raw-byte scanner covers the whole file, not just its ends. A marker sitting in
    /// the body used to be invisible: the scanner read the first and last 64KB only, and a file
    /// between one and two window-widths had its tail skipped entirely.
    /// </summary>
    private static void CheckByteScanWindows()
    {
        string dir = Path.Combine(Path.GetTempPath(), "aa-aiscan-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            // A marker exactly halfway into a 1MB file — outside both the head and tail windows.
            Assert(DetectsMarkerAt(dir, "middle.bin", totalBytes: 1024 * 1024, markerOffset: 512 * 1024),
                "a marker in the middle of the file must be found");

            // Inside the widened 128KB head but outside the old 64KB one.
            Assert(DetectsMarkerAt(dir, "deephead.bin", totalBytes: 1024 * 1024, markerOffset: 100 * 1024),
                "a marker 100KB in must be found");

            // A file larger than the head window but smaller than two of them — the region past
            // the head must still be covered rather than being skipped as it once was.
            Assert(DetectsMarkerAt(dir, "gap.bin", totalBytes: 200 * 1024, markerOffset: 150 * 1024),
                "a marker past the head window in a 200KB file must be found");

            // The ends still work.
            Assert(DetectsMarkerAt(dir, "head.bin", totalBytes: 512 * 1024, markerOffset: 1024),
                "a marker near the start must be found");
            Assert(DetectsMarkerAt(dir, "tail.bin", totalBytes: 512 * 1024, markerOffset: 500 * 1024),
                "a marker near the end must be found");

            // A clean file must stay clean — the scan must not invent markers.
            string clean = Path.Combine(dir, "clean.bin");
            File.WriteAllBytes(clean, new byte[256 * 1024]);
            Assert(!AiWatermarkDetector.Detect(clean).IsAiDetected, "a file with no markers must not be flagged");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        static bool DetectsMarkerAt(string dir, string name, int totalBytes, int markerOffset)
        {
            var marker = Encoding.ASCII.GetBytes("audioseal");
            var buffer = new byte[totalBytes];
            Array.Copy(marker, 0, buffer, markerOffset, marker.Length);
            string path = Path.Combine(dir, name);
            File.WriteAllBytes(path, buffer);
            return AiWatermarkDetector.Detect(path).IsAiDetected;
        }

        static void Assert(bool ok, string what)
        {
            if (!ok) throw new Exception("AiScoringSelfCheck failed: " + what);
        }
    }

    /// <summary>
    /// Pins COSMIC as structured statistical evidence: what its verdicts map to, and that a model
    /// can make a file Likely but never Confirmed.
    /// </summary>
    private static void CheckStatisticalEvidence()
    {
        var likely = new AudioFileInfo { DurationSeconds = 120, AiEvidenceReport = Report(Cosmic("ai", 0.95, "suno")) };
        var record = likely.AiEvidenceReport.Evidence.Single(e => e.DetectorId == CosmicDetectionService.DetectorId);
        Assert(likely.AiAssessment == AiAssessment.Likely,
            $"a 95% COSMIC probability must read Likely, got {likely.AiAssessment}");
        Assert(record.Kind == AiEvidenceKind.StatisticalModel && !record.IsConfirmedEvidence,
            "COSMIC is statistical evidence and can never confirm a file on its own");
        Assert(record.ScannedRegions.Count == 1 && record.ScannedRegions[0].EndSeconds == 120,
            "COSMIC hears the whole file, so its scanned coverage must say so");
        Assert(record.Model == "suno", "a confident generator guess is kept");
        Assert(likely.AiAssessmentDisplay.StartsWith("Likely - COSMIC", StringComparison.Ordinal),
            $"the Likely display must name COSMIC, got {likely.AiAssessmentDisplay}");

        // A negative result for this detector only — never a claim that a person made the file.
        var quiet = new AudioFileInfo { AiEvidenceReport = Report(Cosmic("not_detected", 0.05)) };
        Assert(quiet.AiAssessment == AiAssessment.NoSupportedSignal,
            $"COSMIC not_detected must read No supported signal, got {quiet.AiAssessment}");
        Assert(quiet.AiVerdict == "No", "COSMIC not_detected must not accuse the file");

        // An "ai" verdict below 70% is an indicator, not an accusation.
        var possible = new AudioFileInfo { AiEvidenceReport = Report(Cosmic("ai", 0.55)) };
        Assert(possible.AiAssessment == AiAssessment.Possible,
            $"a mid-range COSMIC probability must read Possible, got {possible.AiAssessment}");

        // Under 20 s COSMIC refuses to judge; that must not read as checked-and-clean.
        var tooShort = new AudioFileInfo { AiEvidenceReport = Report(Cosmic("insufficient_duration", 0)) };
        Assert(tooShort.AiAssessment == AiAssessment.NotChecked,
            $"insufficient_duration must read Not checked, got {tooShort.AiAssessment}");

        // A check that could not run has to stay visible; silence reads as "found nothing".
        var failed = new AudioFileInfo();
        failed.AiEvidenceReport.Replace(
            CosmicDetectionService.Failure(AiEvidenceOutcome.Unavailable, "no credits"));
        Assert(failed.AiAssessment == AiAssessment.NotChecked,
            "an unavailable detector must not imply a clean result");
        Assert(failed.AiEvidenceReport.HasRemoteFailure, "an unavailable remote check must not be cached");

        // Re-scanning a file in one session must not leave two model rows behind.
        failed.AiEvidenceReport.Replace(Cosmic("ai", 0.8));
        Assert(failed.AiEvidenceReport.Evidence.Count(
                   e => e.DetectorId == CosmicDetectionService.DetectorId) == 1,
            "a re-scan must replace the COSMIC record, not append a second one");

        static void Assert(bool ok, string what)
        {
            if (!ok) throw new Exception("AiScoringSelfCheck failed: " + what);
        }
    }

    private static AiDetectionReport Report(AiEvidenceRecord record)
    {
        var report = new AiDetectionReport();
        report.Add(record);
        return report;
    }

    /// <summary>A COSMIC record produced by the real response mapping, from a minimal 1.1 result.</summary>
    private static AiEvidenceRecord Cosmic(string verdict, double probability, string providerGuess = "")
    {
        string p = probability.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var doc = System.Text.Json.JsonDocument.Parse(
            "{\"summary\":{\"headline\":\"test\"},\"cosmic\":{\"verdict\":\"" + verdict
            + "\",\"ai_probability\":" + p + ",\"provider_guess\":\"" + providerGuess + "\"},"
            + "\"file\":{\"sha256\":\"00\",\"decoded_duration_seconds\":120}}");
        return CosmicDetectionService.FromResult(doc.RootElement, 120);
    }
}
