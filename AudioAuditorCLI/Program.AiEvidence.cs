using System;
using System.Collections.Generic;
using System.Linq;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI
{
    partial class Program
    {
        // ═══════════════════════════════════════════
        //  AI evidence reporting
        // ═══════════════════════════════════════════

        static bool HasIncompleteEvidence(AudioFileInfo row) => row.AiEvidenceReport.Evidence.Any(e =>
            e.Outcome is AiEvidenceOutcome.Error or AiEvidenceOutcome.TimedOut or AiEvidenceOutcome.Cancelled
                or AiEvidenceOutcome.Unavailable or AiEvidenceOutcome.NotRun);

        static bool HasIncompleteEvidence(IEnumerable<AudioFileInfo> rows) => rows.Any(HasIncompleteEvidence);

        /// <summary>
        /// Prints the table <see cref="AiCapabilityReport"/> was put in Core to share. Its own
        /// summary said it lives there "so the CLI can print the same table", but nothing here
        /// called it, so the CLI could not answer "what can this installation actually detect".
        /// </summary>
        static int RunAiCapabilities(string[] args)
        {
            if (args.Contains("--help"))
            {
                WriteHelp(@"
USAGE: audioauditorcli ai-capabilities

List every AI-detection method this installation supports and its live state —
whether the optional detector pack is installed and verified, whether the C2PA
verifier was found, whether an API key is present, and which providers publish
no decoder that can be integrated at all.

Providers listed under 'Not integrated' are the reason 'No supported signal'
does not mean 'not AI'.

ALIASES: ai-caps, capabilities
");
                return 0;
            }

            var rows = AiCapabilityReport.Build(AudioAuditorSettings.OfflineMode);

            Console.WriteLine();
            Console.WriteLine("  AI Detection Capabilities");
            Console.WriteLine("  ─────────────────────────");
            if (AudioAuditorSettings.OfflineMode)
            {
                SetColor(ConsoleColor.Yellow);
                Console.WriteLine("  Offline Mode is on — no audio can leave this computer.");
                ResetColor();
            }
            Console.WriteLine();

            foreach (string group in new[]
                     {
                         AiCapabilityReport.LocalGroup,
                         AiCapabilityReport.RemoteGroup,
                         AiCapabilityReport.UnintegratedGroup
                     })
            {
                var groupRows = rows.Where(r => r.Group == group).ToList();
                if (groupRows.Count == 0) continue;

                SetColor(ConsoleColor.Yellow);
                Console.WriteLine($"  {group}");
                ResetColor();
                Console.WriteLine();

                int nameWidth = groupRows.Max(r => r.Name.Length);
                foreach (var row in groupRows)
                {
                    SetColor(ConsoleColor.Cyan);
                    Console.Write($"    {row.Name.PadRight(nameWidth)}  ");
                    ResetColor();
                    SetColor(StateColor(row.State));
                    Console.Write(AiCapabilityReport.Describe(row.State).PadRight(13));
                    ResetColor();
                    SetColor(ConsoleColor.DarkGray);
                    Console.WriteLine($"  {row.Signal}");
                    ResetColor();
                    Console.WriteLine($"    {new string(' ', nameWidth)}  {row.Detail}");
                    Console.WriteLine();
                }
            }

            return 0;
        }

        static ConsoleColor StateColor(AiCapabilityState state) => state switch
        {
            AiCapabilityState.Ready => ConsoleColor.Green,
            AiCapabilityState.NeedsKey or AiCapabilityState.NotInstalled => ConsoleColor.Yellow,
            AiCapabilityState.WebOnly => ConsoleColor.Cyan,
            _ => ConsoleColor.DarkGray
        };

        /// <summary>
        /// Prints every detector's observation, including the ones that found nothing and the ones
        /// that never ran.
        ///
        /// The detail block only ever printed positives, so the CLI could not distinguish "checked
        /// this file and found nothing" from "never checked it" — the exact distinction the GUI's
        /// evidence window exists to show, and the one that decides whether "No supported signal"
        /// means anything at all.
        /// </summary>
        static void PrintAiEvidence(AiDetectionReport report, double durationSeconds)
        {
            if (report.Evidence.Count == 0) return;

            Console.WriteLine("  Evidence:");
            foreach (var record in report.Evidence.OrderBy(OutcomeRank).ThenBy(e => e.DetectorId))
            {
                string name = record.Signal.Length > 0 ? record.Signal : record.DetectorId;
                string confidence = record.Confidence is double value ? $" ({value:P0})" : "";

                Console.Write("    ");
                SetColor(OutcomeColor(record.Outcome));
                Console.Write(DescribeOutcome(record.Outcome).PadRight(14));
                ResetColor();
                Console.Write(TerminalFrame.HumanText(name));
                if (record.Provider.Length > 0) Console.Write($" — {TerminalFrame.HumanText(record.Provider)}");
                Console.WriteLine(confidence);

                string coverage = DescribeCoverage(record, durationSeconds);
                if (coverage.Length > 0)
                    Console.WriteLine($"      {coverage}");
                foreach (string detail in record.Details)
                    Console.WriteLine($"      {TerminalFrame.HumanText(detail)}");
            }

            if (report.Completeness is AiScanCompleteness.Partial or AiScanCompleteness.Failed)
            {
                SetColor(ConsoleColor.Yellow);
                Console.WriteLine("    Some detectors did not complete, so this scan is partial.");
                ResetColor();
            }

            // Without this line a reader can take a page of "not detected" rows as a clean bill of
            // health. No detector here can establish that a file was made by a person.
            SetColor(ConsoleColor.DarkGray);
            Console.WriteLine("    A negative result applies only to that detector's own signal.");
            ResetColor();
        }

        /// <summary>
        /// Describes what a detector actually looked at. Detectors sample a file rather than decode
        /// all of it, so an empty scanned-region list means the coverage is unknown — it must never
        /// be reported as "the whole file was checked".
        /// </summary>
        static string DescribeCoverage(AiEvidenceRecord record, double durationSeconds)
        {
            if (record.Regions.Count > 0)
            {
                var located = record.Regions
                    .Take(4)
                    .Select(r => $"{FormatTime(r.StartSeconds)}–{FormatTime(r.EndSeconds)}");
                string more = record.Regions.Count > 4 ? $", +{record.Regions.Count - 4} more" : "";
                return $"Found in: {string.Join(", ", located)}{more}";
            }

            if (record.ScannedRegions.Count == 0)
                return record.Outcome is AiEvidenceOutcome.Detected or AiEvidenceOutcome.NotDetected
                    ? "Coverage not reported by this detector."
                    : "";

            double scanned = record.ScannedRegions.Sum(r => Math.Max(0, r.EndSeconds - r.StartSeconds));
            string share = durationSeconds > 0
                ? $" ({Math.Clamp(scanned / durationSeconds, 0, 1):P0} of the file)"
                : "";
            return $"Checked {FormatDuration(scanned)}{share} across "
                   + $"{record.ScannedRegions.Count} region(s).";
        }

        static string FormatTime(double seconds) =>
            TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"mm\:ss\.ff");

        static string FormatDuration(double seconds) => $"{Math.Max(0, seconds):F1}s";

        static string DescribeOutcome(AiEvidenceOutcome outcome) => outcome switch
        {
            AiEvidenceOutcome.Detected => "DETECTED",
            AiEvidenceOutcome.NotDetected => "not detected",
            AiEvidenceOutcome.Unverified => "unverified",
            AiEvidenceOutcome.Invalid => "INVALID",
            AiEvidenceOutcome.Unsupported => "unsupported",
            AiEvidenceOutcome.Unavailable => "unavailable",
            AiEvidenceOutcome.Error => "error",
            AiEvidenceOutcome.NotRun => "not run",
            AiEvidenceOutcome.TimedOut => "timed out",
            AiEvidenceOutcome.Cancelled => "cancelled",
            _ => outcome.ToString().ToLowerInvariant()
        };

        static ConsoleColor OutcomeColor(AiEvidenceOutcome outcome) => outcome switch
        {
            AiEvidenceOutcome.Detected => ConsoleColor.Red,
            AiEvidenceOutcome.Invalid => ConsoleColor.Red,
            AiEvidenceOutcome.Unverified => ConsoleColor.Yellow,
            AiEvidenceOutcome.Error or AiEvidenceOutcome.TimedOut => ConsoleColor.Yellow,
            AiEvidenceOutcome.NotDetected => ConsoleColor.Green,
            _ => ConsoleColor.DarkGray
        };

        // Positives first, then clean results, then everything that did not produce one.
        static int OutcomeRank(AiEvidenceRecord record) => record.Outcome switch
        {
            AiEvidenceOutcome.Detected => 0,
            AiEvidenceOutcome.Invalid => 1,
            AiEvidenceOutcome.Unverified => 2,
            AiEvidenceOutcome.NotDetected => 3,
            _ => 4
        };
    }
}
