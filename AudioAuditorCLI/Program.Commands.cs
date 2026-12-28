using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using SharpCompress.Archives;
using SharpCompress.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI
{
    partial class Program
    {        // ═══════════════════════════════════════════
        //  Credits
        // ═══════════════════════════════════════════

        /// <summary>
        /// Runs the Core self-checks — smoke-tests the tag/rename/junk/AI-scoring logic against the
        /// build in hand. Listed in --help because the changelog tells users to run it to confirm a
        /// portable download isn't corrupt.
        /// </summary>
        /// <summary>
        /// Guards <see cref="RejoinArgs"/>, which reassembles an unquoted path the shell already
        /// split on spaces. Two ways it has broken: a "-" inside "Artist - Title.flac" read as a
        /// flag, and a real flag swallowed into the path. Both fail silently as "Path not found",
        /// so the check uses real temp files — the rejoin logic probes the filesystem.
        /// </summary>
        static void ArgParsingSelfCheck()
        {
            string dir = Path.Combine(Path.GetTempPath(), "aa-argcheck-" + Guid.NewGuid().ToString("N"));
            string nested = Path.Combine(dir, "My Music");
            Directory.CreateDirectory(nested);
            string file = Path.Combine(nested, "Some Artist - A Title.flac");
            File.WriteAllBytes(file, Array.Empty<byte>());

            try
            {
                // How the shell hands over `analyze <dir>\My Music\Some Artist - A Title.flac -v`.
                var rejoined = RejoinArgs(new[]
                {
                    "analyze", Path.Combine(dir, "My"), Path.Combine("Music", "Some"), "Artist", "-", "A", "Title.flac", "-v"
                });

                if (rejoined.Length != 3)
                    throw new Exception($"expected command + path + flag, got [{string.Join("] [", rejoined)}]");
                if (rejoined[1] != file)
                    throw new Exception($"path not reassembled: '{rejoined[1]}' != '{file}'");
                if (rejoined[2] != "-v")
                    throw new Exception($"flag lost: '{rejoined[2]}'");

                if (!IsFlagToken("--json") || !IsFlagToken("-o"))
                    throw new Exception("real flags must be recognised");
                if (IsFlagToken("-") || IsFlagToken("--"))
                    throw new Exception("a bare dash is path text, not a flag");
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* temp cleanup is best-effort */ }
            }
        }

        static int RunSelfCheck(string[] args)
        {
            if (args.Contains("--help"))
            {
                WriteHelp("USAGE: audioauditorcli selfcheck\n\nRun built-in assertions for this build. Exit 0 on success, 1 on failure.");
                return 0;
            }
            if (args.Length > 0) return Error($"Unknown selfcheck option: {args[0]}");
            var failures = new List<string>(AudioQualityChecker.Services.SelfChecks.RunAll());
            try { ArgParsingSelfCheck(); }
            catch (Exception ex) { failures.Add($"ArgParsing: {ex.Message}"); }

            if (failures.Count == 0)
            {
                SetColor(ConsoleColor.Green);
                Console.WriteLine("  All self-checks passed.");
                ResetColor();
                return 0;
            }

            SetColor(ConsoleColor.Red);
            Console.WriteLine($"  {failures.Count} self-check failure(s):");
            ResetColor();
            foreach (var failure in failures)
                Console.WriteLine($"    {failure}");
            return 1;
        }

        /// <summary>
        /// Calibration harness for the MDCT frame-alignment check.
        ///
        /// The firing threshold in <c>AudioAnalyzer.Quality.cs</c> is borrowed from an independent
        /// implementation whose hole-density definition is not identical to ours, so it does not
        /// transfer for free. This prints the raw ratio for every file in a folder so the bar can be
        /// set above what genuine audio actually measures HERE, rather than trusted on faith.
        ///
        /// Point it at known-genuine music to find the false-positive ceiling, then at deliberate
        /// transcodes of the same files to confirm there is daylight between them. Both halves are
        /// needed: a corpus that only ever scores 1.2 proves nothing on its own — a detector that
        /// always returns 1.2 would look identical.
        /// </summary>
        static int RunMdctScan(string[] args)
        {
            if (args.Length == 0 || args.Contains("--help"))
            {
                WriteHelp(@"
USAGE: audioauditorcli mdct-scan <folder-or-file> [--no-recursive]
                                 [--hole-factor <n>]

Measures the MDCT frame-alignment peak ratio for every file and reports the
distribution. Genuine lossless has no preferred alignment and sits near 1.

Files that fail the full-band gate are skipped: the spectral-cutoff rules
already judge those, so they are not what this threshold is calibrated on.

Run it twice — once on known-genuine files, once on transcodes of the same
files — and set the firing bar in the gap between the two.

  --hole-factor <n>  Sensitivity of the hole test (default 2.0). Higher counts
                     more coefficients as holes, which raises the transcode
                     readings AND the genuine baseline. Tune for the widest gap
                     between the two corpora, not the biggest single number.");
                return args.Length == 0 ? 1 : 0;
            }

            bool recursive = true;
            var paths = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--no-recursive":
                        recursive = false;
                        break;

                    // Calibration knob. Higher counts more bins as holes: more sensitive, but it
                    // lifts the genuine baseline too, so the value worth having is the one that
                    // maximises the GAP between genuine and transcoded, not either number alone.
                    case "--hole-factor" when i + 1 < args.Length:
                        if (double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture,
                                out double factor) && factor > 0)
                        {
                            MdctAlignmentDetector.HoleThresholdFactor = factor;
                            Console.WriteLine(
                                $"Hole threshold factor: {factor.ToString("F2", CultureInfo.InvariantCulture)} " +
                                $"(default {MdctAlignmentDetector.DefaultHoleThresholdFactor.ToString("F2", CultureInfo.InvariantCulture)})");
                        }
                        else
                        {
                            return Error($"Invalid --hole-factor value: {args[i + 1]}");
                        }
                        i++;
                        break;

                    default:
                        if (!args[i].StartsWith("--")) paths.Add(args[i]);
                        else return Error($"Unknown or incomplete option: {args[i]}");
                        break;
                }
            }

            var files = CollectFiles(paths, recursive);
            if (files.Count == 0)
                return Error("No supported audio files found.");

            var settings = CreateAnalysisSettingsSnapshot() with { EnableMdctAlignmentCheck = true };

            Console.WriteLine($"Measuring {files.Count:N0} {Noun(files.Count, "file")}...");
            Console.WriteLine();

            var measured = new List<double>();
            int skipped = 0;

            foreach (string file in files)
            {
                var info = AnalyzeFileWithTimeout(file, settings, CancellationToken.None, out bool completed);
                string name = Path.GetFileName(file);

                if (!completed || info.MdctPeakRatio <= 0)
                {
                    skipped++;
                    Console.WriteLine($"  {"-",8}  {name}  (not measured)");
                    continue;
                }

                measured.Add(info.MdctPeakRatio);
                Console.WriteLine(
                    $"  {info.MdctPeakRatio,8:F3}  {info.Status,-7}  {name}  [{info.MdctHypothesis} @ {info.MdctBestOffset}]");
            }

            Console.WriteLine();
            if (measured.Count == 0)
            {
                Console.WriteLine($"  Nothing measured ({skipped} skipped).");
                return 0;
            }

            measured.Sort();
            double median = measured[measured.Count / 2];
            Console.WriteLine($"  measured : {measured.Count}   skipped: {skipped}");
            Console.WriteLine($"  median   : {median:F3}");
            Console.WriteLine($"  max      : {measured[^1]:F3}");
            Console.WriteLine($"  min      : {measured[0]:F3}");
            return 0;
        }

        static int RunCredits(string[] args)
        {
            if (args.Contains("--help"))
            {
                WriteHelp(@"
USAGE: audioauditorcli credits [--list-notices | --license <filename>]

Show the open-source components and optional tools AudioAuditor uses, with their
authors, licenses, and project links. Covers the whole project, so some entries
(WPF, Discord Rich Presence) belong to the Windows GUI rather than the CLI.

  --list-notices        List bundled license and notice filenames
  --license <filename>  Print a bundled license or notice in full

EXAMPLE: audioauditorcli credits --license TrueHD-LICENSE.txt
");
                return 0;
            }

            var assembly = typeof(Program).Assembly;
            var notices = assembly.GetManifestResourceNames()
                .Where(name => name.StartsWith("Notices.", StringComparison.Ordinal))
                .Select(name => name["Notices.".Length..])
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
            if (args.SequenceEqual(new[] { "--list-notices" }))
            {
                foreach (string notice in notices) Console.WriteLine(notice);
                return 0;
            }
            if (args.Length == 2 && args[0] == "--license")
            {
                string? filename = notices.FirstOrDefault(name => string.Equals(name, args[1], StringComparison.OrdinalIgnoreCase));
                if (filename == null) return Error("Unknown bundled notice. Use credits --list-notices for filenames.");
                using var stream = assembly.GetManifestResourceStream("Notices." + filename)!;
                using var reader = new StreamReader(stream);
                Console.Write(reader.ReadToEnd());
                return 0;
            }
            if (args.Length != 0) return Error("Usage: credits [--list-notices | --license <filename>]");

            Console.WriteLine();
            Console.WriteLine("  Open-Source Credits & Licenses");
            Console.WriteLine("  ───────────────────────────────");
            Console.WriteLine("  AudioAuditor is free software under GPL-3.0-only and comes without warranty.");
            Console.WriteLine("  Run credits --license GPL-3.0.txt for the terms of use and redistribution.");
            Console.WriteLine("  Bundled components and supported optional tools across the project.");
            Console.WriteLine("  Read full license text: credits --list-notices, then credits --license <filename>.");
            Console.WriteLine();

            var groups = new[]
            {
                (OpenSourceCreditCategory.BundledComponent, "Bundled components"),
                (OpenSourceCreditCategory.OptionalDetectorPack, "Optional AI detector pack"),
                (OpenSourceCreditCategory.OptionalExternalTool, "Optional external tools")
            };

            foreach (var group in groups)
            {
                SetColor(ConsoleColor.Yellow);
                Console.WriteLine($"  {group.Item2}");
                ResetColor();
                Console.WriteLine();

                foreach (var credit in OpenSourceCredit.All)
                {
                    if (credit.Category != group.Item1)
                        continue;

                    SetColor(ConsoleColor.Cyan);
                    Console.Write($"  {credit.Name}");
                    ResetColor();
                    SetColor(ConsoleColor.DarkGray);
                    Console.WriteLine($"  [{credit.License}]");
                    ResetColor();
                    Console.WriteLine($"    by {credit.By}");
                    Console.WriteLine($"    {credit.Usage}");
                    SetColor(ConsoleColor.DarkCyan);
                    Console.WriteLine($"    {credit.Url}");
                    Console.WriteLine($"    Notice: {credit.NoticeFile}");
                    ResetColor();
                    Console.WriteLine();
                }
            }

            return 0;
        }

        // ═══════════════════════════════════════════
        //  CD Rip Checker (checklog)
        // ═══════════════════════════════════════════

        static async Task<int> RunCheckLog(string[] args)
        {
            foreach (string arg in args)
                if (arg.StartsWith("-") && arg is not ("--json" or "--help"))
                    return Error($"Unknown option: {arg}");
            var paths = args.Where(a => !a.StartsWith("-")).ToArray();
            if (paths.Length == 0 || args.Contains("--help"))
            {
                WriteHelp(@"
USAGE: audioauditorcli checklog <log-or-folder> [options]

Score a CD ripping log (EAC / XLD / whipper) using an installed cambia checker.
Pass a .log file, or a folder to check the first rip log found inside it.

OPTIONS:
  --json            Output one JSON array with a result for each input
  --help            Show this help

ALIASES: riplog
");
                return 0;
            }

            if (!RipLogCheckService.IsAvailable)
                return Error("cambia was not found. It ships with the Windows build under third-party/cambia/.");

            bool json = args.Contains("--json");
            var jsonResults = json ? new List<RipLogResult>(paths.Length) : null;
            int worst = 0;

            foreach (var path in paths)
            {
                RipLogResult? result;
                if (Directory.Exists(path))
                    result = await RipLogCheckService.CheckFolderAsync(path);
                else
                    result = await RipLogCheckService.CheckLogAsync(path);

                if (jsonResults != null)
                {
                    jsonResults.Add(result ?? RipLogResult.Unsupported(path, "No rip log found."));
                    continue;
                }

                if (result == null)
                {
                    SetColor(ConsoleColor.DarkGray);
                    Console.WriteLine($"  {TerminalFrame.HumanText(path)}: no rip log found");
                    ResetColor();
                    continue;
                }

                Console.WriteLine();
                Console.WriteLine($"  {TerminalFrame.HumanText(Path.GetFileName(result.SourceFile))}");
                if (!result.IsParsed)
                {
                    SetColor(ConsoleColor.Yellow);
                    Console.WriteLine($"    {TerminalFrame.HumanText(result.Error)}");
                    ResetColor();
                    worst = Math.Max(worst, 1);
                    continue;
                }

                var verdictColor = result.Verdict switch
                {
                    "Perfect" or "Good" => ConsoleColor.Green,
                    "Suspect" => ConsoleColor.Yellow,
                    _ => ConsoleColor.Red
                };
                SetColor(verdictColor);
                Console.WriteLine($"    Score: {result.Score}/100  ({result.Verdict})");
                ResetColor();
                if (!string.IsNullOrEmpty(result.Ripper))
                    Console.WriteLine(TerminalFrame.HumanText($"    Ripper: {result.Ripper} {result.RipperVersion}".TrimEnd()));
                if (!string.IsNullOrEmpty(result.Drive))
                    Console.WriteLine($"    Drive: {TerminalFrame.HumanText(result.Drive)}");

                if (result.Deductions.Count > 0)
                {
                    Console.WriteLine("    Findings:");
                    foreach (var d in result.Deductions)
                    {
                        var c = d.Class switch
                        {
                            "Critical" or "Bad" => ConsoleColor.Red,
                            "Neutral" => ConsoleColor.DarkGray,
                            _ => ConsoleColor.Green
                        };
                        SetColor(c);
                        Console.WriteLine($"      [{d.Score}] {TerminalFrame.HumanText(d.Message)}");
                        ResetColor();
                    }
                }

                if (result.Verdict == "Bad") worst = Math.Max(worst, 1);
            }

            if (jsonResults != null)
                WriteMachineOutput(writer => writer.WriteLine(JsonSerializer.Serialize(jsonResults, new JsonSerializerOptions { WriteIndented = true })));
            return worst;
        }

        // ═══════════════════════════════════════════
        //  Analyze
        // ═══════════════════════════════════════════

        static async Task<int> RunAnalyze(string[] args)
        {
            using var namedOptions = UseNamedOptions("scan", ref args);
            if (!_cliCacheEnabled && args.Contains("--changed") && !args.Contains("--help"))
                return Error("--changed needs the scan cache. Add --cache for this command.");
            if (!args.Contains("--help") && args.Any(a => a.Equals("--jsonl", StringComparison.OrdinalIgnoreCase)
                || a.Equals("--checkpoint", StringComparison.OrdinalIgnoreCase) || a.Equals("--resume", StringComparison.OrdinalIgnoreCase)
                || a.Equals("--openai", StringComparison.OrdinalIgnoreCase) || a.Equals("--resemble", StringComparison.OrdinalIgnoreCase)))
                return await RunStreamingAnalyze(args);
            // `find . -name '*.flac' | audioauditorcli analyze` — a documented startup tip — passes
            // no arguments at all; the paths arrive on stdin and are read further down. Printing
            // help for an empty argv made that unreachable and left the stdin reader as dead code.
            if ((args.Length == 0 && !Console.IsInputRedirected) || args.Contains("--help"))
            {
                WriteHelp(@"
USAGE: audioauditorcli scan <path> [options]

Analyze audio files for quality (fake lossless, clipping, MQA, AI detection).

OPTIONS:
  --profile <name>  Use a saved scan profile; explicit scan options override it
  --view <name>     Use a saved display view
  --truehd-track <n>         Select a TrueHD/MLP container track by stream index
  --truehd-presentation <n>  Select presentation 0–3 (default: highest available)
  --verbose, -v     Show detailed per-file analysis
  --display <mode>  adaptive (default), classic, compact or detailed
  --wrap <mode>     smart (default), middle or none for printed results
  --no-truncate     Let the terminal wrap long rows (same as --wrap none)
                    Adaptive defaults to detailed through 5 matches, classic through 25,
                    then a table. Above 200 it lists only flagged or failed files.
                    Adjust limits in settings. Explicit columns select the table.
  --status <s>      Filter output by status: real, fake, unknown, corrupt, optimized
  --filter <query>  Show only matching files. Words match the name, artist, title, album
                    or folder; also status:fake, ext:mp3, folder:live, name:, artist:,
                    title:, album:, is:clip and the flags ai, clip, stereo, silence, error,
                    mqa, hdcd, cue, flagged. A minus sign excludes: -is:clip -remix
                    Compare bitrate, rate, bits, duration, cutoff, lufs and dr with :, <, >,
                    <= or >=, e.g. ""bitrate<256 duration>3:30"" (quote < and >)
  --sort <key>      Order files in each folder: name (default), cutoff, bitrate, status
  --columns <list>  Pick the listing's columns: format, bitrate, cutoff, lufs, lra, plr, tp,
                    dr, bpm, rg, defects, integrity, riplog, flags. Measured values get a column
                    automatically when this is not given
  --fail-on <list>  Exit 3 when any scanned file matches: fake, corrupt, unknown,
                    optimized, real, or a flag such as clip, ai, flagged. Checked before
                    --status and --filter, so hiding rows never hides a failure
  --threads <n>     Max parallel threads (default: auto)
  --cpu <mode>      CPU preset: auto, low (2), medium (4), high (8), max (16)
  --memory <mb>     Memory threshold in MB (512-8192), or preset: auto, low, medium, high, max
                    Analysis requests a short cleanup at the threshold and may exceed it.
  --recursive, -r   Recurse into subdirectories (default for folders)
  --no-recursive    Do not recurse into subdirectories
  --json            Output results as JSON
  --jsonl           Stream one completed result per line, then a summary (diagnostics on stderr)
  --checkpoint <p>  Create a resumable scan journal without overwriting an existing file
  --resume <p>      Resume a journal and output the full report, reusing unchanged results
  --strict          Exit 2 if any input is skipped or fails analysis (default: exit 0)
  --changed         Rescan only files that are new, modified or checked under older rules,
                    list just those, and summarize what changed since your last scan
  --rip-log         Score the EAC/XLD/whipper log next to the files and show a Rip Log
                    column. One cambia run per folder; silently skipped if cambia
                    isn't bundled with this build.

  UTILITY:
  --no-config       Ignore saved CLI config defaults for this run
  --defaults        Ignore the analysis settings saved in the desktop app for this run
  --no-update-check Skip background update check
  --no-tips         Disable random scan tips
  --no-fun          Disable scan annotations, tips, and completion messages
  --eta             Show estimated time remaining during scan
  --no-eta          Accepted for compatibility; ETA is off unless --eta is used

  ANALYSIS TOGGLES:
  Fast scan is the default. Full-track detectors are opt-in.
  --thorough        Enable silence, DR, true peak, LUFS, and BPM analysis
                    and check up to 12 regions with the local AI detector pack
  --silence         Enable silence detection
  --dynamic-range   Enable dynamic range measurement
  --true-peak       Enable true peak measurement
  --lufs            Enable integrated LUFS measurement
  --hdcd            Detect HDCD in 16-bit CD-format files (needs FFmpeg)
  --8d              Detect 8D mixes (a stereo image circling the listener)
  --no-resolution   Skip the bit-depth and hi-res evidence check
  --flag-hi-res-upsample
                    Flag likely 44.1/48 kHz upsampling as FAKE (default)
  --no-flag-hi-res-upsample
                    Keep likely hi-res upsampling separate from FAKE
  --bpm             Enable BPM detection
  --integrity       Verify the complete audio stream (slower; format-dependent checks)
  --defects         Scan for suspected audio defects (separate from corruption checks)
  --no-defects      Disable audio defect scanning
  --defect-sensitivity <conservative|sensitive>  Detection preset (default: conservative)
  --no-integrity    Disable deep integrity verification
  --experimental-ai Enable experimental spectral AI detection (off by default)
  --cosmic          Also check each file with COSMIC (cosmic.audio). Uploads the
                    audio; needs a COSMIC API key in COSMIC_API_KEY or saved in
                    the app. Each new recording uses a check or credit.
  --ai              Enable local AI provenance and watermark checks (off by default)
  --no-ai           Disable local AI provenance and metadata checks
  --always-full     Always run a full-file pass even when detectors are off
  --cutoff-allow <hz> Don't flag as fake when frequency cutoff >= this Hz (default 19600)
  --no-cutoff-allow Turn off the frequency-cutoff allowance
  --no-clipping     Disable clipping detection
  --no-mqa          Disable MQA detection
  --no-silence      Disable silence detection
  --no-fake-stereo  Disable fake stereo detection
  --no-dynamic-range Disable dynamic range measurement
  --no-true-peak    Disable true peak measurement
  --no-lufs         Disable integrated LUFS measurement
  --no-bpm          Disable BPM detection
  --fast            Disable full-track measurements and skip local neural AI models

REMOTE VERIFICATION (explicitly authorize uploads for this run):
  --openai          Upload supported audio segments to OpenAI for provenance checks
                    (OPENAI_API_KEY or saved key; not eligible for zero retention)
  --resemble        Upload full recordings directly to Resemble Detect + Watermark
                    (RESEMBLE_API_KEY or saved key; requests zero retention;
                    both checks may be billed; cancellation may not stop charges)
Provider flags must be repeated on resume and are never enabled by saved CLI defaults.

EXIT CODES:
  0 finished   1 no input or no audio found   2 incomplete with --strict
  3 a file matched --fail-on   130 cancelled
");
                return 0;
            }

            bool verbose = false, changedOnly = false;
            var cf = CommonFlags.Default();
            bool json = false;
            var analysisSettings = CreateAnalysisSettingsSnapshot();
            bool cosmic = false;

            for (int i = 0; i < args.Length; i++)
            {
                if (TryListingOption(args, ref i, ref cf.Listing, out var outputError) ||
                    TryParseOutputFlag(args, ref i, ref cf, out outputError) || TryParseCommonFlag(args, ref i, ref cf, out outputError))
                {
                    if (outputError != null) return Error(outputError);
                    continue;
                }
                if (TryParseDefectSensitivity(args, ref i, ref analysisSettings, out var defectError))
                {
                    if (defectError != null) return Error(defectError);
                    continue;
                }
                if (TryApplyAnalysisToggle(args[i], ref analysisSettings, out bool enableCosmic))
                {
                    cosmic |= enableCosmic;
                    continue;
                }
                switch (args[i].ToLowerInvariant())
                {
                    case "--verbose" or "-v": verbose = true; break;
                    case "--json": json = true; break;
                    case "--changed": changedOnly = true; break;
                    case "--cutoff-allow" when i + 1 < args.Length:
                        if (int.TryParse(args[++i], out int caHz))
                            analysisSettings = analysisSettings with { FrequencyCutoffAllowEnabled = true, FrequencyCutoffAllowHz = caHz };
                        else return Error($"Invalid value for --cutoff-allow: {args[i]}");
                        break;
                    default: return Error($"Unknown or incomplete option: {args[i]}");
                }
            }

            if (cf.Paths.Count == 0 && Console.IsInputRedirected)
            {
                if (!ReadStdinPaths(cf.Paths)) return Error("Too many input paths on stdin (maximum 50000).");
            }

            if (cf.Paths.Count == 0)
                return Error("No input path specified.");
            if (cf.Listing.Validate(verbose, json) is { } displayError) return Error(displayError);
            if (ApplyListingOptions(cf) is { } listingError) return Error(listingError);

            var files = CollectFiles(cf.Paths, cf.Recursive, out bool discoveryIncomplete, out _, allowCue: true);
            if (files.Count == 0)
            {
                if (cf.Strict && discoveryIncomplete)
                {
                    if (json) PrintJson(new List<AudioFileInfo>());
                    return 2;
                }
                return Error("No supported audio files found.");
            }

            if (!json)
            {
                int shownThreads = Math.Min(cf.Threads, Math.Max(1, files.Count));
                Console.WriteLine($"Analyzing {files.Count:N0} {Noun(files.Count, "file")} with {shownThreads:N0} {Noun(shownThreads, "thread")}...");
                if (cf.MemoryLimitMb > 0)
                    Console.WriteLine($"Memory threshold: {cf.MemoryLimitMb} MB");
                Console.WriteLine();
            }

            LoadCliCache();
            // Taken before the scan: a lookup evicts a modified file's entry, and with it the old verdict.
            var before = changedOnly ? ClassifyAgainstCache(files, analysisSettings.CacheFingerprint) : null;
            var scanHeader = ScanHeader(cf, analysisSettings, cosmic);
            if (!json) RememberScan(scanHeader, cf);
            using var recovery = !json && files.Count > 0 && AutomaticRecovery(args) ? AutomaticCheckpoint.Create(scanHeader) : null;
            using var cancellation = new CommandCancellation();
            using var providerCache = cosmic && _cliCacheEnabled ? new ScanProviderEvidenceCache() : null;
            string providerFingerprint = analysisSettings.CacheFingerprint;
            var checkpointStats = new ConcurrentDictionary<string, (long Length, DateTime Written)>(PathComparer);
            var results = AnalyzeFiles(files, analysisSettings, cf.Threads, !json, cf.MemoryLimitMb, out bool userStopped,
                recovery == null && !cosmic ? null : (row, size, written) =>
                { checkpointStats[row.FilePath] = (size, written); recovery?.AppendLocal(row, size, written); },
                cancellation.Token);

            int StopScan()
            {
                // Completed work stays reusable even when the result can no longer be delivered.
                SaveCliCache();
                if (json) PrintJson(results);
                else PrintScanListing(results, verbose, cf);
                Console.Error.WriteLine("Cancelled.");
                return 130;
            }

            if (userStopped || cancellation.Token.IsCancellationRequested) return StopScan();
            try
            {
                if (cosmic) await RunCosmicAsync(results, json, cancellation.Token, row =>
                    new(checkpointStats.TryGetValue(row.FilePath, out var stat) && stat.Length >= 0
                        ? new AudioFileStamp(row.FilePath, stat.Length, stat.Written) : null, providerFingerprint, providerCache));
                await BackfillRipLogsAsync(results, cf.RipLog, json, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (cancellation.Token.IsCancellationRequested) { return StopScan(); }

            if (recovery != null)
            {
                foreach (var row in results)
                {
                    if (checkpointStats.TryGetValue(row.FilePath, out var stat)) recovery.Append(row, stat.Length, stat.Written);
                }
                recovery.Finish(!discoveryIncomplete && !RequestedDefectsIncomplete(analysisSettings, results)
                    && !HasIncompleteEvidence(results) && results.All(r => string.IsNullOrEmpty(r.ErrorMessage)));
            }
            int exitCode = ScanExitCode(cf.Strict, discoveryIncomplete || RequestedDefectsIncomplete(analysisSettings, results), results, cf.FailOn);
            if (before != null)
                return ReportChanges(results, before, cf, verbose, json, exitCode);
            results = results.SelectMany(ExpandCliCueRows).ToList();
            results = ApplyResultFilters(results, cf, ResultRoots(cf.Paths, results));

            if (json)
            {
                // A failed write must reach the error exit, but the analysis itself is still reusable.
                try { PrintJson(results); }
                catch (IOException) { SaveCliCache(); CleanupTempDirs(); throw; }
            }
            else if (results.Count == 0 && (cf.Filter != null || cf.StatusFilter != null))
            {
                RememberSession(results, ResultRoots(cf.Paths, results), new List<AudioFileInfo>());
                Console.WriteLine();
                ColorWriteLine(ConsoleColor.DarkGray, "  No files matched --status or --filter.");
            }
            else
            {
                PrintScanListing(results, verbose, cf);
                if (!userStopped) PrintCompletionMessage();
                if (_interactiveSession && CanUseLiveTerminal() && results.Count > 0)
                    ColorWriteLine(ConsoleColor.DarkGray, "  Type browse to explore these results full-screen.");
            }

            SaveCliCache();
            CleanupTempDirs();
            if (!json && _ui.BrowseAfterScan && CanUseLiveTerminal() && results.Count > 0) RunBrowseCurrent([]);
            return exitCode;
        }

        /// <summary>
        /// Stamps the CD rip-log verdict onto every scanned row, mirroring the GUI's post-scan
        /// backfill (Windows/Refresh.cs BackfillRipLogsAsync). cambia is run once per distinct
        /// folder, not once per file. No-op when the flag is off or the binary isn't bundled.
        /// </summary>
        static async Task BackfillRipLogsAsync(IReadOnlyList<AudioFileInfo> results, bool enabled, bool quiet, CancellationToken ct = default)
        {
            if (!enabled || results.Count == 0) return;
            if (!RipLogCheckService.IsAvailable)
            {
                if (!quiet) Console.WriteLine("Rip log: cambia not found — skipping (--rip-log).");
                return;
            }

            var folders = results.Select(r => r.FolderPath)
                                 .Where(s => !string.IsNullOrEmpty(s))
                                 .Distinct(PathComparer)
                                 .ToList();
            if (folders.Count == 0) return;

            Dictionary<string, RipLogResult> map;
            try { map = await RipLogCheckService.CheckFoldersAsync(folders, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return; }

            foreach (var r in results)
                if (!string.IsNullOrEmpty(r.FolderPath) && map.TryGetValue(r.FolderPath, out var res))
                    r.SetRipLog(res.Score, res.Verdict);
        }

        // ═══════════════════════════════════════════
        //  Export
        // ═══════════════════════════════════════════

        static int RunExport(string[] args)
        {
            using var cancellation = new CommandCancellation();
            return RunExport(args, cancellation.Token);
        }

        /// <param name="beforeExport">Runs after analysis, immediately before the report is written;
        /// lets tests cancel deterministically between those stages.</param>
        static int RunExport(string[] args, CancellationToken cancellationToken, Action? beforeExport = null)
        {
            using var namedOptions = UseNamedOptions("export", ref args);
            if (!args.Contains("--help") && args.Any(a => a.Equals("--from-report", StringComparison.OrdinalIgnoreCase)))
                return RunReport(args);
            if (args.Length == 0 || args.Contains("--help"))
            {
                WriteHelp(@"
USAGE: audioauditorcli export <path> -o <output> [options]

Analyze and export results to a file.

OPTIONS:
  -o, --output <file>   Output file path (required)
  --format <fmt>        Export format: csv, txt, pdf, xlsx, docx (auto-detected from extension)
  --from-report <file>  Re-export saved results without scanning source audio
  --status <s>          Filter results: real, fake, unknown, corrupt, optimized
  --filter <query>      Export only matching files (same terms as scan --filter)
  --sort <key>          Row order: name, cutoff, bitrate, status (default: scan order)
  --columns <list>      Main report columns, in order, by header (""File Name"", ""LUFS"") or
                        short name (name, path, bitrate, cutoff, tp, dr, rg, defects, riplog,
                        ai). Other results still follow as detail fields
  --fail-on <list>      Exit 3 when any scanned file matches (same terms as scan --fail-on)
  --threads <n>         Max parallel threads (default: auto)
  --cpu <mode>          CPU preset: auto, low (2), medium (4), high (8), max (16)
  --memory <mb>         Memory threshold in MB (512-8192), or preset: auto, low, medium, high, max
                        Analysis requests a short cleanup at the threshold and may exceed it.
  --recursive, -r       Recurse into subdirectories (default)
  --no-recursive        Do not recurse
  --strict              Exit 2 if any input is skipped or fails analysis (default: exit 0)
  --rip-log             Fill the Rip Log Score column from the EAC/XLD/whipper log
                        next to the files (one cambia run per folder)

Every scan analysis toggle also works here (--thorough, --lufs, --bpm, --dynamic-range,
--true-peak, --defects and the rest; see scan --help). COSMIC and remote checks do not.
");
                return 0;
            }

            string? output = null;
            string? format = null;
            var cf = CommonFlags.Default();
            var analysisSettings = CreateAnalysisSettingsSnapshot();

            for (int i = 0; i < args.Length; i++)
            {
                if (TryParseOutputFlag(args, ref i, ref cf, out var outputError) || TryParseCommonFlag(args, ref i, ref cf, out outputError))
                {
                    if (outputError != null) return Error(outputError);
                    continue;
                }
                if (TryParseDefectSensitivity(args, ref i, ref analysisSettings, out var defectError))
                {
                    if (defectError != null) return Error(defectError);
                    continue;
                }
                if (TryApplyAnalysisToggle(args[i], ref analysisSettings, out bool remoteRequested))
                {
                    if (remoteRequested) return Error("Use analyze or info for COSMIC verification.");
                    continue;
                }
                switch (args[i].ToLowerInvariant())
                {
                    case "-o" or "--output" when i + 1 < args.Length: output = args[++i]; break;
                    case "--format" when i + 1 < args.Length: format = args[++i].ToLowerInvariant(); break;
                    case "--cutoff-allow" when i + 1 < args.Length:
                        if (int.TryParse(args[++i], out int hz))
                            analysisSettings = analysisSettings with { FrequencyCutoffAllowEnabled = true, FrequencyCutoffAllowHz = hz };
                        else return Error($"Invalid value for --cutoff-allow: {args[i]}");
                        break;
                    default: return Error($"Unknown or incomplete option: {args[i]}");
                }
            }

            if (cf.Paths.Count == 0 && Console.IsInputRedirected)
            {
                if (!ReadStdinPaths(cf.Paths)) return Error("Too many input paths on stdin (maximum 50000).");
            }

            if (cf.Paths.Count == 0)
                return Error("No input path specified.");
            if (string.IsNullOrEmpty(output))
                return Error("No output file specified. Use -o <file>.");
            if (format != null && format is not ("csv" or "txt" or "pdf" or "xlsx" or "docx"))
                return Error($"Unknown export format: {format}. Use csv, txt, pdf, xlsx or docx.");

            // Auto-detect format from extension if not specified
            if (format == null)
            {
                format = Path.GetExtension(output).TrimStart('.').ToLowerInvariant();
                if (string.IsNullOrEmpty(format))
                    format = (_guiAnalysisSettingsIgnored || _guiOptions == null ? null : SharedAnalysisPreferences.ExportFormat(_guiOptions)) ?? "csv";
            }
            if (format is not ("csv" or "txt" or "pdf" or "xlsx" or "docx"))
                return Error($"Unknown export format: {format}. Use csv, txt, pdf, xlsx or docx.");
            var exportColumns = ResolveExportColumns(cf.Columns, out string? columnError);
            if (columnError != null) return Error(columnError);

            var files = CollectFiles(cf.Paths, cf.Recursive, out bool discoveryIncomplete, out var inputFiles, allowCue: true);
            try
            {
                // Protect archives and every discovered input, including rows later filtered out.
                ExportService.ValidateDestination(output, files.Concat(inputFiles).Concat(cf.Paths.Where(File.Exists)));
            }
            catch (Exception ex) { return Error(ex.Message); }
            if (files.Count == 0)
                return cf.Strict && discoveryIncomplete ? 2 : Error("No supported audio files found.");

            Console.WriteLine($"Analyzing {files.Count:N0} {Noun(files.Count, "file")}...");
            LoadCliCache();
            var results = AnalyzeFiles(files, analysisSettings, cf.Threads, true, cf.MemoryLimitMb, out bool userStopped,
                cancellationToken: cancellationToken);

            // Completed analysis stays reusable, and the existing report is left untouched.
            int CancelExport()
            {
                SaveCliCache();
                CleanupTempDirs();
                Console.Error.WriteLine("Cancelled. Completed analysis was kept; the existing report was not changed.");
                return 130;
            }
            if (userStopped || cancellationToken.IsCancellationRequested) return CancelExport();

            int exitCode;
            string outputPath = Path.GetFullPath(output);
            try
            {
                BackfillRipLogsAsync(results, cf.RipLog, quiet: false, cancellationToken).GetAwaiter().GetResult();
                exitCode = ScanExitCode(cf.Strict, discoveryIncomplete || RequestedDefectsIncomplete(analysisSettings, results), results, cf.FailOn);
                results = results.SelectMany(ExpandCliCueRows).ToList();
                results = ApplyResultFilters(results, cf, ResultRoots(cf.Paths, results));
                Console.WriteLine($"Exporting to {outputPath} ({format})...");
                beforeExport?.Invoke();
                ExportService.Export(results, outputPath, columns: exportColumns, format: format, cancellationToken);
                RememberReport(outputPath);
                Console.WriteLine($"Exported {results.Count} results to {outputPath}");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return CancelExport();
            }
            catch (Exception ex)
            {
                return Error($"Export failed: {ex.Message}");
            }

            SaveCliCache();
            CleanupTempDirs();
            return exitCode;
        }

        // ═══════════════════════════════════════════
        //  Metadata
        // ═══════════════════════════════════════════

        static int RunMetadata(string[] args)
        {
            if (args.Length > 0 && args[0].Equals("save-cover", StringComparison.OrdinalIgnoreCase)) return RunSaveCover(args.Skip(1).ToArray());
            if (args.Length > 0 && args[0].Equals("strip", StringComparison.OrdinalIgnoreCase) && (args.Length > 2 || args.Contains("--help")))
                return RunMetadataWorkflow("strip", args.Skip(1).ToArray()).GetAwaiter().GetResult();
            if (args.Length > 0 && args[0].ToLowerInvariant() is "clean" or "import" or "copy" or "transfer" or "write-analysis" or "batch")
                return RunMetadataWorkflow(args[0].ToLowerInvariant(), args.Skip(1).ToArray()).GetAwaiter().GetResult();
            if (args.Length == 0 || args.Contains("--help"))
            {
                WriteHelp(@"
USAGE: audioauditorcli metadata <action> <file> [options]

View or edit audio file metadata.

ACTIONS:
  show <file>              Display all metadata tags
  set <file> [options]     Set metadata fields
  enrich <path> [options]  Auto-fill missing tags from online sources (MusicBrainz, Cover Art)
  remove-cover <file>      Remove embedded album cover
  save-cover <file> -o <image> Save embedded cover bytes without changing the audio
  strip <file>             Remove ALL metadata tags
  backups <path>           List the .audioauditor-backup-* copies taken before past edits
  restore <path> [options] Put a file back from its backup copy
  clean <path> [options]   Preview/remove source and sponsor junk from tags
  import <path> [options]  Apply a tracklist, CSV/TSV or Field: value text file
  copy <path> [options]    Copy shared tags and optional cover from a master file
  transfer <path> [options] Match/copy tags from another folder
  write-analysis <path> [options] Write selected measured fields as tags
  batch <path> [options]  Manual batch edit, track numbering and cover actions

Use metadata <action> --help for these preview-first workflows.

RESTORE OPTIONS:
  --newest                 Restore the most recent backup (default: the oldest, i.e. the original)
  --dry-run                Show what would be restored without writing
  -y, --yes                Restore without the confirmation prompt
  --no-recursive           Do not recurse into subfolders

ENRICH OPTIONS:
  --all                    Overwrite existing tags too (default: missing only)
  --acoustid               Also match by AcoustID fingerprint (needs --api-key/ACOUSTID_API_KEY)
  --api-key <key>          AcoustID API key
  --dry-run                Preview proposed changes without writing
  -y, --yes                Apply without the confirmation prompt
  --include-uncertain      Also write matches that need review (default: high-confidence only)
  --backup                 Copy each file to a .audioauditor-backup-* sibling before writing
  --no-recursive           Do not recurse into subfolders

  Extra metadata sources (MusicBrainz + iTunes + Cover Art Archive are always on):
  --deezer                 Also search Deezer (no key needed)
  --theaudiodb             Also search TheAudioDB (no key needed)
  --discogs-token <t>      Enable Discogs with this token (env: DISCOGS_TOKEN)
  --fanarttv-key <k>       Enable fanart.tv with this key (env: FANARTTV_API_KEY)

  Streaming link -> Comment field (opt-in, appended without clobbering an existing comment):
  --streaming-link <p>     Platform: deezer, apple, spotify, or youtube
  --spotify-id <id>        Spotify Client ID     (env: SPOTIFY_CLIENT_ID)
  --spotify-secret <s>     Spotify Client Secret (env: SPOTIFY_CLIENT_SECRET)
  --youtube-key <k>        YouTube Data API key  (env: YOUTUBE_API_KEY)

SET OPTIONS:
  --title <text>           Set title
  --artist <text>          Set artist
  --album <text>           Set album
  --album-artist <text>    Set album artist
  --year <year>            Set year
  --track <n>              Set track number
  --track-count <n>        Set total tracks
  --disc <n>               Set disc number
  --disc-count <n>         Set total discs
  --genre <text>           Set genre
  --bpm <n>                Set BPM (beats per minute)
  --composer <text>        Set composer
  --conductor <text>       Set conductor
  --grouping <text>        Set grouping
  --copyright <text>       Set copyright
  --comment <text>         Set comment
  --lyrics <text>          Set lyrics
  --cover <image-path>     Set album cover from image file

SET/ENRICH EXIT CODES: 0 complete, 1 invalid input, 2 incomplete, 130 cancelled.
");
                return 0;
            }

            // A bare file reads as "show", like info <file>.
            if (args.Length == 1 && File.Exists(args[0]))
                args = new[] { "show", args[0] };
            string action = args[0].ToLowerInvariant();
            if (action is not ("show" or "set" or "enrich" or "remove-cover" or "strip" or "backups" or "restore"))
                return Error($"Unknown metadata action: {args[0]}. Use metadata --help.");
            if (args.Length < 2)
                return Error($"File path required: metadata {action} <file>.");

            string filePath = Path.GetFullPath(args[1]);

            // 'enrich' supports a file or a folder and runs online lookups (async).
            if (action == "enrich")
                return RunMetadataEnrich(filePath, args.Skip(2).ToArray());

            // 'backups' and 'restore' take a file or a folder: a bad batch edit is the case that
            // needs undoing, and that is never one file.
            if (action is "backups" or "restore")
                return RunMetadataRestore(filePath, action == "backups", args.Skip(2).ToArray());

            if (action is "show" or "remove-cover" or "strip" && args.Length > 2)
                return Error($"Unknown metadata option: {args[2]}");

            if (action is "set" or "remove-cover" or "strip"
                && (IsExtractedScanPath(filePath) || File.Exists(filePath) && ArchiveExtensions.Contains(Path.GetExtension(filePath))))
                return Error("Use original audio files for metadata changes.");

            // For 'set' action, support directories for batch editing
            if (action == "set" && Directory.Exists(filePath))
            {
                bool recursive = true;
                bool dryRun = false;
                var metaArgs = new List<string>();
                for (int i = 2; i < args.Length; i++)
                {
                    switch (args[i].ToLowerInvariant())
                    {
                        case "--no-recursive": recursive = false; break;
                        case "--recursive" or "-r": recursive = true; break;
                        case "--dry-run": dryRun = true; break;
                        default: metaArgs.Add(args[i]); break;
                    }
                }
                var editArgs = metaArgs.ToArray();
                if (ParseMetadataSetOptions(editArgs, out var edits) != 0) return 1;
                var paths = new List<string> { filePath };
                var files = CollectFiles(paths, recursive, out bool incomplete, out _, allowArchives: false);
                if (files.Count == 0) return NoWritableAudio(paths, incomplete);
                using var cancellation = new CommandCancellation();
                Console.WriteLine($"{(dryRun ? "[DRY RUN] " : "")}Batch metadata set for {files.Count:N0} {Noun(files.Count, "file")}...");
                int success = 0;
                for (int i = 0; i < files.Count; i++)
                {
                    if (cancellation.Token.IsCancellationRequested) break;
                    WriteProgress($"  [{i + 1}/{files.Count}] {TerminalFrame.HumanText(Path.GetFileName(files[i]))}");
                    if (dryRun)
                    {
                        Console.WriteLine();
                        PrintDryRunChanges(files[i], editArgs);
                        success++;
                    }
                    else
                    {
                        int r = MetadataSet(files[i], edits, cancellation.Token);
                        if (r == 0) success++;
                    }
                }
                Console.WriteLine($"\n  {success}/{files.Count} {Noun(files.Count, "file")} {(dryRun ? "previewed" : "updated")}.");
                if (cancellation.Token.IsCancellationRequested)
                {
                    Console.Error.WriteLine("Cancelled. Completed metadata writes were kept.");
                    return 130;
                }
                return incomplete || success < files.Count ? 2 : 0;
            }

            if (!File.Exists(filePath))
                return Error($"File not found: {filePath}");

            // Single-file dry-run for set
            if (action == "set")
            {
                var editArgs = args.Skip(2).Where(a => !a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase)).ToArray();
                bool dryRun = editArgs.Length != args.Length - 2;
                if (ParseMetadataSetOptions(editArgs, out var edits) != 0) return 1;
                if (dryRun)
                {
                    PrintDryRunChanges(filePath, editArgs);
                    return 0;
                }
                using var cancellation = new CommandCancellation();
                int result = MetadataSet(filePath, edits, cancellation.Token);
                if (cancellation.Token.IsCancellationRequested)
                {
                    Console.Error.WriteLine("Cancelled.");
                    return 130;
                }
                return result;
            }

            return action switch
            {
                "show" => MetadataShow(filePath),
                "remove-cover" => MetadataRemoveCover(filePath),
                "strip" => MetadataStrip(filePath),
                _ => Error($"Unknown metadata action: {action}")
            };
        }

        static string OrNone(string value) => value.Length > 0 ? value : "(none)";

        static string NumberOf(uint number, uint count) =>
            number == 0 && count == 0 ? "(none)" : count == 0 ? $"{number}" : $"{(number > 0 ? number : "?")} of {count}";

        static int MetadataShow(string filePath)
        {
            try
            {
                using var tagFile = TagLib.File.Create(filePath);
                var tag = TagFields.Of(tagFile);
                var info = AudioAnalyzer.ReadProperties(filePath);

                Console.WriteLine($"File:          {TerminalFrame.HumanText(Path.GetFileName(filePath))}");
                Console.WriteLine($"Title:         {TerminalFrame.HumanText(tag.Title ?? "(none)")}");
                Console.WriteLine($"Artist:        {TerminalFrame.HumanText(OrNone(TagFields.Artist(tag)))}");
                Console.WriteLine($"Album:         {TerminalFrame.HumanText(tag.Album ?? "(none)")}");
                Console.WriteLine($"Album Artist:  {TerminalFrame.HumanText(OrNone(TagFields.AlbumArtist(tag)))}");
                Console.WriteLine($"Year:          {(tag.Year > 0 ? tag.Year.ToString() : "(none)")}");
                Console.WriteLine($"Track:         {NumberOf(tag.Track, tag.TrackCount)}");
                Console.WriteLine($"Disc:          {NumberOf(tag.Disc, tag.DiscCount)}");
                Console.WriteLine($"Genre:         {TerminalFrame.HumanText(OrNone(TagFields.Genre(tag)))}");
                Console.WriteLine($"Composer:      {TerminalFrame.HumanText(OrNone(TagFields.Composer(tag)))}");
                Console.WriteLine($"Comment:       {TerminalFrame.HumanText(tag.Comment ?? "(none)")}");
                Console.WriteLine($"Conductor:     {TerminalFrame.HumanText(tag.Conductor ?? "(none)")}");
                Console.WriteLine($"Grouping:      {TerminalFrame.HumanText(tag.Grouping ?? "(none)")}");
                Console.WriteLine($"Copyright:     {TerminalFrame.HumanText(tag.Copyright ?? "(none)")}");
                Console.WriteLine($"BPM:           {(tag.BeatsPerMinute > 0 ? tag.BeatsPerMinute.ToString() : "(none)")}");
                Console.WriteLine($"Album Cover:   {(tag.Pictures?.Length > 0 ? $"Yes ({tag.Pictures[0].Data.Count:N0} bytes)" : "No")}");
                Console.WriteLine($"Lyrics:        {(string.IsNullOrEmpty(tag.Lyrics) ? "(none)" : Ellipsize(tag.Lyrics, 80))}");
                Console.WriteLine();
                Console.WriteLine($"Sample Rate:   {info.SampleRate:N0} Hz");
                if (info.BitsPerSample > 0) Console.WriteLine($"Bit Depth:     {info.BitsPerSample}-bit");
                Console.WriteLine($"Channels:      {info.Channels}");
                Console.WriteLine($"Bitrate:       {(info.ReportedBitrate > 0 ? $"{info.ReportedBitrate} kbps" : "(unknown)")}");
                var length = TimeSpan.FromSeconds(Math.Round(info.DurationSeconds));
                Console.WriteLine($"Duration:      {(int)length.TotalHours:00}:{length:mm\\:ss}");
            }
            catch (Exception ex)
            {
                return Error($"Cannot read metadata: {TerminalFrame.HumanText(ex.Message)}");
            }

            return 0;
        }

        static int ParseMetadataSetOptions(string[] args, out List<Action<TagLib.Tag>> edits)
        {
            edits = new();
            try
            {
                for (int i = 0; i < args.Length; i += 2)
                {
                    if (i + 1 >= args.Length) return Error($"Missing value for {args[i]}.");
                    string value = args[i + 1];

                    switch (args[i].ToLowerInvariant())
                    {
                        case "--title": edits.Add(tag => tag.Title = value); break;
                        case "--artist": edits.Add(tag => tag.Performers = new[] { value }); break;
                        case "--album": edits.Add(tag => tag.Album = value); break;
                        case "--album-artist": edits.Add(tag => tag.AlbumArtists = new[] { value }); break;
                        case "--year" when uint.TryParse(value, out uint y) && y <= 9999: edits.Add(tag => tag.Year = y); break;
                        case "--track" when uint.TryParse(value, out uint t): edits.Add(tag => tag.Track = t); break;
                        case "--disc" when uint.TryParse(value, out uint d): edits.Add(tag => tag.Disc = d); break;
                        case "--track-count" when uint.TryParse(value, out uint tc): edits.Add(tag => tag.TrackCount = tc); break;
                        case "--disc-count" when uint.TryParse(value, out uint dc): edits.Add(tag => tag.DiscCount = dc); break;
                        case "--genre": edits.Add(tag => tag.Genres = new[] { value }); break;
                        case "--bpm" when uint.TryParse(value, out uint bpm): edits.Add(tag => tag.BeatsPerMinute = bpm); break;
                        case "--composer": edits.Add(tag => tag.Composers = new[] { value }); break;
                        case "--conductor": edits.Add(tag => tag.Conductor = value); break;
                        case "--grouping": edits.Add(tag => tag.Grouping = value); break;
                        case "--copyright": edits.Add(tag => tag.Copyright = value); break;
                        case "--comment": edits.Add(tag => tag.Comment = value); break;
                        case "--lyrics": edits.Add(tag => tag.Lyrics = value); break;
                        case "--cover":
                            string coverPath = Path.GetFullPath(value);
                            if (!File.Exists(coverPath))
                            {
                                return Error($"Cover image not found: {coverPath}");
                            }
                            var coverData = File.ReadAllBytes(coverPath);
                            string ext = Path.GetExtension(coverPath).ToLowerInvariant();
                            string mime = ext switch { ".png" => "image/png", ".bmp" => "image/bmp", ".gif" => "image/gif", _ => "image/jpeg" };
                            edits.Add(tag => tag.Pictures = new TagLib.IPicture[]
                            {
                                new TagLib.Picture(new TagLib.ByteVector(coverData)) { Type = TagLib.PictureType.FrontCover, MimeType = mime }
                            });
                            break;
                        case "--year" or "--track" or "--disc" or "--track-count" or "--disc-count" or "--bpm":
                            return Error($"Invalid value for {args[i]}: {value}" + (args[i].Equals("--year", StringComparison.OrdinalIgnoreCase) ? ". Use a year from 1 to 9999." : ""));
                        default: return Error($"Unknown metadata option: {args[i]}");
                    }
                }
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return Error(ex.Message);
            }
        }

        static int MetadataSet(string filePath, IReadOnlyList<Action<TagLib.Tag>> edits, CancellationToken ct)
        {
            try
            {
                if (ct.IsCancellationRequested) return 130;
                if (edits.Count > 0)
                {
                    MetadataWriteTransaction.Edit(filePath, false, file =>
                    {
                        foreach (var edit in edits) edit(TagFields.Of(file));
                    }, ct);
                    Console.WriteLine("Metadata updated successfully.");
                }
                else
                {
                    Console.WriteLine("No changes specified.");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return 130; }
            catch (Exception ex)
            {
                Error($"Failed to set metadata for {TerminalFrame.HumanText(filePath)}: {TerminalFrame.HumanText(ex.Message)}");
                return 2;
            }

            return 0;
        }

        static int MetadataRemoveCover(string filePath)
        {
            try
            {
                MetadataWriteTransaction.Edit(filePath, false, file => file.Tag.Pictures = Array.Empty<TagLib.IPicture>());
                Console.WriteLine("Album cover removed.");
            }
            catch (Exception ex)
            {
                return Error($"Failed to remove cover: {ex.Message}");
            }
            return 0;
        }

        static int MetadataStrip(string filePath)
        {
            try
            {
                MetadataEditService.StripAll(filePath, createBackup: false);
                Console.WriteLine("All metadata stripped.");
            }
            catch (Exception ex)
            {
                return Error($"Failed to strip metadata: {ex.Message}");
            }
            return 0;
        }

        static void PrintDryRunChanges(string filePath, string[] args)
        {
            SetColor(ConsoleColor.DarkGray);
            Console.Write("  [DRY RUN] ");
            ResetColor();
            Console.Write(TerminalFrame.HumanText(Path.GetFileName(filePath)) + ": ");
            var changes = new List<string>();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i].StartsWith("--"))
                {
                    string field = args[i][2..];
                    changes.Add($"{field} → \"{args[i + 1]}\"");
                    i++;
                }
            }
            Console.WriteLine(changes.Count > 0 ? TerminalFrame.HumanText(string.Join(", ", changes)) : "(no changes)");
        }

        // ═══════════════════════════════════════════
        //  Info (single file detailed)
        // ═══════════════════════════════════════════

        static async Task<int> RunInfo(string[] args)
        {
            if (args.Length == 0 || args.Contains("--help"))
            {
                WriteHelp(@"
USAGE: audioauditorcli info <file> [options]

Show detailed analysis for a single audio file.

OPTIONS:
  --thorough         Enable silence, DR, true peak, LUFS, and BPM analysis,
                     plus up to 12 local neural AI regions
  --silence          Enable silence detection
  --dynamic-range    Enable dynamic range measurement
  --true-peak        Enable true peak measurement
  --lufs             Enable LUFS measurement
  --hdcd             Detect HDCD in 16-bit CD-format files (needs FFmpeg)
  --8d               Detect 8D mixes (a stereo image circling the listener)
  --no-resolution    Skip the bit-depth and hi-res evidence check
  --flag-hi-res-upsample
                     Flag likely 44.1/48 kHz upsampling as FAKE (default)
  --no-flag-hi-res-upsample
                     Keep likely hi-res upsampling separate from FAKE
  --defects          Scan for suspected audio defects
  --no-defects       Disable audio defect scanning
  --defect-sensitivity <conservative|sensitive>  Choose the defect detection preset
  --bpm              Enable BPM detection
  --experimental-ai  Enable experimental spectral AI detection
  --cosmic           Also check the file with COSMIC (uploads it; needs a
                     COSMIC API key in COSMIC_API_KEY or saved in the app)
  --ai               Enable local AI provenance and watermark checks (off by default)
  --no-ai            Disable local AI provenance and metadata checks
  --always-full      Always run a full-file pass even when detectors are off
  --cutoff-allow <hz> Don't flag as fake when frequency cutoff >= this Hz (default 19600)
  --no-cutoff-allow  Turn off the frequency-cutoff allowance
  --no-clipping      Disable clipping detection
  --no-mqa           Disable MQA detection
  --no-silence       Disable silence detection
  --no-fake-stereo   Disable fake stereo detection
  --no-dynamic-range Disable dynamic range measurement
  --no-true-peak     Disable true peak measurement
  --no-lufs          Disable LUFS measurement
  --no-bpm           Disable BPM detection
  --fast             Disable full-track measurements and skip local neural AI models

REMOTE VERIFICATION (explicitly authorize uploads for this run):
  --openai           Authorize OpenAI segment uploads (OPENAI_API_KEY or saved key;
                     not eligible for zero retention)
  --resemble         Authorize full-file Resemble Detect + Watermark uploads
                     (RESEMBLE_API_KEY or saved key; requests zero retention;
                     both checks may be billed; cancellation may not stop charges)
");
                return 0;
            }

            var analysisSettings = CreateAnalysisSettingsSnapshot();
            bool cosmic = false;
            bool openAi = false, resemble = false;
            string? fileArg = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Equals("--openai", StringComparison.OrdinalIgnoreCase)) { openAi = true; continue; }
                if (args[i].Equals("--resemble", StringComparison.OrdinalIgnoreCase)) { resemble = true; continue; }
                if (TryParseDefectSensitivity(args, ref i, ref analysisSettings, out var defectError))
                {
                    if (defectError != null) return Error(defectError);
                    continue;
                }
                if (TryApplyAnalysisToggle(args[i], ref analysisSettings, out bool enableCosmic))
                {
                    cosmic |= enableCosmic;
                    continue;
                }
                if (args[i].Equals("--cutoff-allow", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int caHz))
                        analysisSettings = analysisSettings with { FrequencyCutoffAllowEnabled = true, FrequencyCutoffAllowHz = caHz };
                    else return Error($"Invalid value for --cutoff-allow: {args[i]}");
                    continue;
                }
                if (!args[i].StartsWith("-") && fileArg == null)
                    fileArg = args[i];
                else return Error($"Unknown or incomplete option: {args[i]}");
            }

            if (fileArg == null)
                return Error("No file specified. Usage: info <file> [options]");
            string filePath = Path.GetFullPath(fileArg);
            if (!File.Exists(filePath))
                return Error($"File not found: {filePath}");

            if (!TryCreateRemoteVerifiers(openAi, resemble, out var verifiers, out string providerError)) return Error(providerError);
            using var cancellation = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
            Console.CancelKeyPress += cancel;
            try
            {

            Console.WriteLine($"Analyzing: {TerminalFrame.HumanText(Path.GetFileName(filePath))}...\n");

            var result = AnalyzeFileWithTimeout(filePath, analysisSettings, cancellation.Token, out _);
            await VerifyRequestedProvidersAsync(result, verifiers, cancellation.Token);

            if (cosmic)
            {
                await RunCosmicAsync(new List<AudioFileInfo> { result }, json: false, cancellation.Token);
                Console.WriteLine();
            }

            PrintDetailedInfo(result);
            return 0;
            }
            finally { Console.CancelKeyPress -= cancel; }
        }

        /// <summary>
        /// Checks <paramref name="results"/> with COSMIC, three at a time (the most analyses a paid
        /// account may have waiting). Typing --cosmic is the consent to upload; the key comes from
        /// COSMIC_API_KEY or, failing that, the one saved in the app.
        /// </summary>
        static async Task RunCosmicAsync(List<AudioFileInfo> results, bool json, CancellationToken cancellationToken = default,
            Func<AudioFileInfo, ScanProviderContext>? scanContext = null)
        {
            bool offline = AudioAuditorSettings.OfflineMode;
            if (offline) Console.Error.WriteLine("COSMIC verification is disabled in Offline Mode.");
            string key = "";
            if (!offline)
            {
                key = Environment.GetEnvironmentVariable("COSMIC_API_KEY") ?? "";
                if (string.IsNullOrWhiteSpace(key))
                    key = CredentialStore.Load().GetValueOrDefault(CosmicDetectionService.CredentialKey, "");
            }
            bool missingKey = string.IsNullOrWhiteSpace(key);
            if (!offline && missingKey)
                Console.Error.WriteLine("COSMIC: no API key. Set COSMIC_API_KEY, or save a key in the app's Settings > Analysis > AI Detection. Get one at cosmic.audio.");

            var targets = results.Where(r => CosmicDetectionService.AcceptsExtension(r.FilePath)
                && (scanContext == null || !TryReuseScanProvider(r, scanContext(r), CosmicDetectionService.DetectorId))).ToList();
            if (targets.Count == 0) return;
            bool unavailable = offline || missingKey;
            if (!json && !unavailable)
                Console.WriteLine($"\nChecking {targets.Count:N0} {Noun(targets.Count, "file")} with COSMIC (uploading to cosmic.audio)...");

            // The service returns a typed unavailable result for either early-exit condition. Running
            // that no-network path keeps strict status, JSON evidence, and checkpoints truthful.
            var service = new CosmicDetectionService(() => key);
            int done = 0;
            await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = cancellationToken }, async (r, token) =>
            {
                if (scanContext != null)
                    await CheckScanProviderAsync(r, scanContext(r), CosmicDetectionService.DetectorId,
                        ct => service.AnalyzeAsync(r.FilePath, r.DurationSeconds, ct), token);
                else
                    r.AiEvidenceReport.Replace(await service.AnalyzeAsync(r.FilePath, r.DurationSeconds, token));
                int n = Interlocked.Increment(ref done);
                if (!json && !unavailable) WriteProgress($"  [{n}/{targets.Count}] {n * 100 / targets.Count}%");
            });
            if (!json && !unavailable) Console.WriteLine();
        }

        static bool TryApplyAnalysisToggle(string arg, ref AnalysisSettingsSnapshot settings, out bool enableCosmic)
        {
            enableCosmic = false;
            switch (arg.ToLowerInvariant())
            {
                case "--defects":
                    settings = settings with { EnableAudioDefects = true };
                    return true;
                case "--no-defects":
                    settings = settings with { EnableAudioDefects = false };
                    return true;
                case "--integrity":
                    settings = settings with { EnableIntegrityVerification = true };
                    return true;
                case "--no-integrity":
                    settings = settings with { EnableIntegrityVerification = false };
                    return true;
                case "--ai":
                    settings = settings with { EnableDefaultAiDetection = true };
                    return true;
                case "--experimental-ai":
                    settings = settings with { EnableExperimentalAi = true };
                    return true;
                case "--cosmic":
                    enableCosmic = true;
                    return true;
                case "--shlabs":
                    // Accepted so existing scripts don't break, but it does nothing now.
                    Console.Error.WriteLine("--shlabs is no longer supported. Use --cosmic (needs a COSMIC API key).");
                    return true;
                case "--silence":
                    settings = settings with { EnableSilenceDetection = true };
                    return true;
                case "--dynamic-range":
                    settings = settings with { EnableDynamicRange = true };
                    return true;
                case "--true-peak":
                    settings = settings with { EnableTruePeak = true };
                    return true;
                case "--lufs":
                    settings = settings with { EnableLufs = true };
                    return true;
                case "--bpm":
                    settings = settings with { EnableBpmDetection = true };
                    return true;
                case "--thorough":
                    settings = settings with
                    {
                        EnableDefaultAiDetection = true,
                        AiDetectionMode = AiDetectionMode.Thorough,
                        EnableSilenceDetection = true,
                        EnableDynamicRange = true,
                        EnableTruePeak = true,
                        EnableLufs = true,
                        EnableBpmDetection = true
                    };
                    return true;
                case "--no-clipping":
                    settings = settings with { EnableClippingDetection = false };
                    return true;
                case "--no-mqa":
                    settings = settings with { EnableMqaDetection = false };
                    return true;
                case "--hdcd":
                    settings = settings with { EnableHdcdDetection = true };
                    return true;
                case "--no-hdcd":
                    settings = settings with { EnableHdcdDetection = false };
                    return true;
                case "--8d":
                    settings = settings with { Enable8DDetection = true };
                    return true;
                case "--no-8d":
                    settings = settings with { Enable8DDetection = false };
                    return true;
                case "--resolution":
                    settings = settings with { EnableBitDepthAnalysis = true };
                    return true;
                case "--no-resolution":
                    settings = settings with { EnableBitDepthAnalysis = false };
                    return true;
                case "--flag-hi-res-upsample":
                    settings = settings with { FlagHiResUpsamplingAsFake = true };
                    return true;
                case "--no-flag-hi-res-upsample":
                    settings = settings with { FlagHiResUpsamplingAsFake = false };
                    return true;
                case "--no-silence":
                    settings = settings with { EnableSilenceDetection = false };
                    return true;
                case "--no-fake-stereo":
                    settings = settings with { EnableFakeStereoDetection = false };
                    return true;
                case "--no-dynamic-range":
                    settings = settings with { EnableDynamicRange = false };
                    return true;
                case "--no-true-peak":
                    settings = settings with { EnableTruePeak = false };
                    return true;
                case "--no-lufs":
                    settings = settings with { EnableLufs = false };
                    return true;
                case "--no-bpm":
                    settings = settings with { EnableBpmDetection = false };
                    return true;
                case "--no-ai":
                    settings = settings with { EnableDefaultAiDetection = false };
                    return true;
                case "--always-full":
                    settings = settings with { AlwaysFullAnalysis = true };
                    return true;
                case "--no-cutoff-allow":
                    settings = settings with { FrequencyCutoffAllowEnabled = false };
                    return true;
                case "--fast":
                    settings = settings with
                    {
                        AiDetectionMode = AiDetectionMode.Fast,
                        EnableAudioDefects = false,
                        EnableDynamicRange = false,
                        EnableTruePeak = false,
                        EnableLufs = false,
                        EnableSilenceDetection = false,
                        EnableBpmDetection = false,
                        EnableBitDepthAnalysis = false,
                        EnableHdcdDetection = false,
                        Enable8DDetection = false
                    };
                    return true;
                default:
                    return false;
            }
        }

    }
}
