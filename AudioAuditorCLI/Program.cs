using System;
using System.Collections.Concurrent;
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
    {
        // Shared with the GUI via AudioAuditor.Core so the two never drift (see SupportedFormats).
        private static readonly IReadOnlySet<string> SupportedExtensions = SupportedFormats.AudioExtensions;
        private static readonly IReadOnlySet<string> ArchiveExtensions = SupportedFormats.ArchiveExtensions;

        private static readonly List<string> _tempDirs = new();

        private static bool _noColor = false;
        private static bool _noTips = false;
        private static bool _noFun = false;
        private static bool _noEta = true;
        private static readonly string _configPath = AppPaths.AppDataPath("cli-config.txt");

        // Pulsing star frames: breathes in (· → ✦ → ✧ → ★) then back out
        private static readonly string[] StarFrames = { " ", "·", "✦", "✧", "★", "✧", "✦", "·" };

        private static readonly string[] ScanningWords =
        {
            "Analyzing", "Scrutinizing", "Inspecting", "Examining", "Evaluating",
            "Dissecting", "Probing", "Investigating", "Auditing", "Audio-ing",
            "Scanning", "Decoding", "Processing", "Measuring", "Checking",
            "Verifying", "Assessing", "Surveying", "Appraising", "Gauging",
            "Profiling", "Sifting", "Parsing", "Combing", "Cataloging",
            "Classifying", "Reviewing", "Crunching", "Deciphering", "Interrogating",
            "Detecting", "Sampling", "Cross-referencing", "Comparing", "Benchmarking",
            "Indexing", "Quantizing", "Fingerprinting", "Deconstructing",
            "Triangulating", "Calibrating"
        };

        private static readonly string[] Tips =
        {
            "Tip: Use --fast to skip local neural AI models and full-track measurements.",
            "Tip: Use --thorough for full measurements and wider local AI sampling.",
            "Tip: Use --json to pipe results into other tools.",
            "Tip: Use --status fake to filter only questionable files.",
            "Tip: You can drag & drop folders into the terminal.",
            "Tip: Use --no-bpm to speed up scans if you don't need BPM.",
            "Tip: Use --cpu low to keep system responsive during large scans.",
            "Tip: Export to PDF for shareable reports: export path -o report.pdf",
            "Tip: Use --verbose for full per-file details on large scans.",
            "Tip: Pipe file lists via stdin: find . -name '*.flac' | audioauditorcli scan",
            "Tip: Use 'config' in interactive mode to set default flags.",
            "Tip: Use --cosmic to also check files with COSMIC AI music detection (needs an API key).",
            "Tip: Use 'metadata show file.flac' to view all embedded tags.",
            "Tip: Use --experimental-ai for spectral AI detection patterns.",
            "Tip: Use 'checklog rip.log' to score an EAC/XLD/whipper CD rip log.",
            "Tip: Use --no-config to ignore saved defaults for one run.",
            "Tip: Use spectrogram command to generate visual frequency plots."
        };

        private static readonly string[] CompletionMessages =
        {
            "All done! Your ears deserve the truth.",
            "Scan complete. No audio fooled us today.",
            "Finished! Every bit has been accounted for.",
            "Analysis wrapped up. Time for a listening session?",
            "Done! Your library just got fact-checked.",
            "Complete! We left no waveform unturned.",
            "All files processed. The verdict is in.",
            "Scan finished. Your audio, fully audited.",
            "That's a wrap! Quality confirmed (or denied).",
            "Done! Now you know what's really in those files."
        };

        static async Task<int> Main(string[] args)
        {
            if (args is [UpdateInstallation.HelperSwitch, var updateJob])
                return await UpdateInstallation.RunHelperAsync(updateJob);
            try
            {
                return await RunMain(args);
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Cancelled.");
                return 130;
            }
            catch (Exception ex)
            {
                // Nothing caught here before, so any unexpected failure dumped a raw .NET stack
                // trace at the user — and on a build that carries symbols, the frames spell out the
                // build machine's source paths. Report the message; keep the trace behind a switch.
                Console.Error.WriteLine();
                Console.Error.WriteLine($"Error: {ex.Message}");
                Console.Error.WriteLine(Environment.GetEnvironmentVariable("AUDIOAUDITOR_DEBUG") == "1"
                    ? ex.ToString()
                    : "Set AUDIOAUDITOR_DEBUG=1 for the full stack trace.");
                return 1;
            }
            finally
            {
                // Archive scans extract into temp folders sized by the archive. Only one command
                // cleaned up after itself, so any other path through a .zip/.rar — and every crash —
                // left the extraction behind in %TEMP% permanently.
                CleanupTempDirsOnExit();
                await FinishCliUpdatesAsync();
            }
        }

        static async Task<int> RunMain(string[] args)
        {
            LoadSharedOfflinePreference();
            // Enable UTF-8 output so star/Unicode chars render correctly on Windows
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            EnableWindowsVirtualTerminal();
            // Captured after the encoding change, which replaces Console.Out. Machine output only
            // bypasses Console.Out (to detect a closed pipe) while it is still this writer.
            _cliStdout = Console.Out;

            // PowerShell prefixes a redirected stdin stream with a UTF-8 BOM, and the default
            // Console.In does not strip it — so the first piped line arrived as "﻿exit" and
            // every stdin entry point saw a corrupted first item: an unknown command in interactive
            // mode, an unopenable first path in `find … | audioauditorcli analyze`. Re-open stdin
            // with BOM detection once, here, instead of trimming at ~20 ReadLine call sites.
            if (Console.IsInputRedirected)
            {
                Console.SetIn(new StreamReader(
                    Console.OpenStandardInput(),
                    new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                    detectEncodingFromByteOrderMarks: true));
            }

            // Undocumented developer flag. AiScoringSelfCheck pins the AI verdict rules and the
            // detector-pack response contract, but nothing invoked it, so the assertions could rot
            // unnoticed. One entry point keeps them runnable from a build.
            if (args.Contains("--ai-selfcheck"))
            {
                try
                {
                    AiScoringSelfCheck.Run();
                    Console.WriteLine("AI self-check passed.");
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    return 1;
                }
            }

            _cliLaunchCache = FindCommandIndex(args) < 0 ? CacheSwitch(args) : null;
            using var cachePolicy = new CliCacheScope(args);
            bool noConfig = HasGlobalSwitch(args, "--no-config") || HasGlobalSwitch(args, "--resume");
            LoadUiPreferences(noConfig);
            if (!noConfig) args = PrependConfigArgs(args);
            bool skipUpdateCheck;
            try { args = ApplyGlobalSwitches(args, out skipUpdateCheck); }
            catch (ArgumentException ex) { return Error(ex.Message); }
            skipUpdateCheck |= AudioAuditorSettings.OfflineMode;
            using var trueHdOptions = args.FirstOrDefault()?.ToLowerInvariant() is "profile" or "guide" or "user-guide" ? null : ParseTrueHdOptions(ref args);
            // Remove global switches before rejoining, so switches may precede the command.
            string[] typed = args;
            args = ScanBarePath(args);
            bool barePath = !ReferenceEquals(args, typed);
            args = RejoinArgs(args);
            _cliUpdatesSuppressed |= skipUpdateCheck;
            if (args.Length > 0 && args[0] is "updates" or "update") return await RunUpdateCommand(args.Skip(1).ToArray(), args[0] == "update");
            await StartCliUpdatesAsync(args);
            bool noUserArgs = args.Length == 0;

            if (Environment.GetEnvironmentVariable("NO_COLOR") != null)
                _noColor = true;

            // A scan that was Ctrl+C'd mid-decode leaves its ffmpeg temp WAV behind, and those are
            // sized by track length. Sweeping old ones here costs one directory listing.
            _ = Task.Run(AudioQualityChecker.Services.FfmpegDecoder.CleanStaleTempFiles);

            // Non-blocking update check — starts in background, prints result if available
            var updateCheck = !skipUpdateCheck && !OperatingSystem.IsWindows()
                && UpdateCheckDue(ReadUpdateStamp(UpdateStampPath, "release"), DateTime.UtcNow, ReleaseCheckInterval)
                ? Task.Run(async () =>
                {
                    try
                    {
                        bool found = await AudioQualityChecker.Services.UpdateChecker.CheckForUpdateAsync(GetVersion());
                        WriteUpdateStamp(UpdateStampPath, "release", DateTime.UtcNow);
                        return found;
                    }
                    catch { return false; }
                })
                : Task.FromResult(false);

            if (noUserArgs)
            {
                return await RunInteractive(updateCheck, useConfig: !noConfig);
            }

            if (args[0] == "--help" || args[0] == "-h")
            {
                PrintHelp();
                return 0;
            }

            if (args[0] == "--version" || args[0] == "-V")
            {
                Console.WriteLine($"AudioAuditor CLI v{GetVersion()}");
                Console.WriteLine($"Runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
                Console.WriteLine($"OS: {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");

                // ffmpeg is the decoder of last resort — without it AAC/M4A, ALAC, WMA, APE, WavPack
                // and friends are metadata-only. Cheapest place to tell someone why.
                string? ffmpeg = AudioQualityChecker.Services.FfmpegDecoder.FfmpegPath;
                Console.WriteLine(ffmpeg != null
                    ? $"Extended decoders: ffmpeg ({ffmpeg})"
                    : "Extended decoders: ffmpeg not found — AAC/M4A, ALAC, WMA, APE and WavPack will be metadata-only");
                return 0;
            }

            int result = await RunCommandAsync(args);

            // Print update notification if the background check found one
            if (await TryAwaitUpdateCheckAsync(updateCheck, TimeSpan.FromSeconds(2)))
            {
                var ver = AudioQualityChecker.Services.UpdateChecker.LatestVersion;
                if (ver != null)
                {
                    bool jsonOutput = args.Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase) || a.Equals("--jsonl", StringComparison.OrdinalIgnoreCase));
                    var updateOutput = jsonOutput ? Console.Error : Console.Out;
                    updateOutput.WriteLine();
                    if (!_noColor && !jsonOutput) Console.ForegroundColor = ConsoleColor.Yellow;
                    WriteUpdateAnnouncement(updateOutput, ver, GetVersion(), UpdateChecker.LatestAnnouncement);
                    if (!_noColor && !jsonOutput) Console.ResetColor();
                }
            }
            if (barePath && CanUseLiveTerminal() && OwnsConsoleWindow())
            {
                Console.WriteLine();
                Console.Write("Press any key to close...");
                Console.ReadKey(intercept: true);
            }
            return result;
        }

        /// <summary>Runs one command-line command (<c>args[0]</c> is the command).</summary>
        static async Task<int> RunCommandAsync(string[] args)
        {
            if (!_runningReviewedCommand && CanUseLiveTerminal() && MissingGuidedChoices(args))
                return await RunGuide(args, explicitGuide: false);
            string command = args[0].ToLowerInvariant();

            return command switch
            {
                "cache" => RunCache(args.Skip(1).ToArray()),
                "whats-new" => RunWhatsNew(args.Skip(1).ToArray()),
                "profile" or "view" => RunProfiles(command, args.Skip(1).ToArray()),
                "recent" => await RunRecent(args.Skip(1).ToArray()),
                "guide" => await RunGuide(args.Skip(1).ToArray()),
                "user-guide" => RunUserGuide(args.Skip(1).ToArray()),
                "results" => RunResults(args.Skip(1).ToArray()),
                "browse" => RunBrowse(args.Skip(1).ToArray()),
                "menu" or "settings" or "pick" => NavigationCommand(command, args.Skip(1).ToArray()),
                "truehd" => await RunTrueHd(args.Skip(1).ToArray()),
                "ffmpeg" => await RunFfmpeg(args.Skip(1).ToArray()),
                // "scan" is the form the README, the startup tip, and interactive mode all use.
                "analyze" or "scan" => await RunAnalyze(args.Skip(1).ToArray()),
                "export" => RunExport(args.Skip(1).ToArray()),
                "report" => RunReport(args.Skip(1).ToArray()),
                "stats" => RunStats(args.Skip(1).ToArray()),
                "files" => RunFiles(args.Skip(1).ToArray()),
                "compare" => RunCompare(args.Skip(1).ToArray()),
                "lookup" => RunLookup(args.Skip(1).ToArray()),
                "favorites" => RunFavorites(args.Skip(1).ToArray()),
                "sheetmusic" => await RunSheetMusic(args.Skip(1).ToArray()),
                "metadata" => RunMetadata(args.Skip(1).ToArray()),
                "info" => await RunInfo(args.Skip(1).ToArray()),
                "spectrogram" or "spectro" => RunSpectrogram(args.Skip(1).ToArray()),
                "rename" => RunRename(args.Skip(1).ToArray()),
                "convert" => await RunAudioTool(args.Skip(1).ToArray(), convert: true),
                "replaygain" => await RunAudioTool(args.Skip(1).ToArray(), convert: false),
                "duplicates" or "dupes" or "dupe" => RunDuplicates(args.Skip(1).ToArray()),
                "baseline" => RunBaseline(args.Skip(1).ToArray()),
                "identify" or "id" => await RunIdentify(args.Skip(1).ToArray()),
                "checklog" or "riplog" => await RunCheckLog(args.Skip(1).ToArray()),
                "ai-capabilities" or "ai-caps" or "capabilities" =>
                    RunAiCapabilities(args.Skip(1).ToArray()),
                "credits" => RunCredits(args.Skip(1).ToArray()),
                "path" => RunPathCommand(args.Skip(1).ToArray()),
                "selfcheck" => RunSelfCheck(args.Skip(1).ToArray()),
                "mdct-scan" => RunMdctScan(args.Skip(1).ToArray()),
                "completion" => RunCompletion(args.Skip(1).ToArray()),
                "watch" => await RunWatch(args.Skip(1).ToArray()),
                "keys" => RunKeys(args.Skip(1).ToArray()),
                _ => Error($"Unknown command: {args[0]}.{DidYouMean(args[0], CliCommandNames)} Use --help for usage.")
            };
        }

        /// <summary>Every command <see cref="RunCommandAsync"/> accepts, canonical names before aliases.</summary>
        static readonly string[] CliCommandNames =
        {
            "profile", "view", "recent", "guide", "user-guide", "whats-new", "cache", "results", "browse",
            "scan", "info", "export", "report", "watch", "metadata", "spectrogram", "rename", "stats", "files", "compare", "menu", "settings", "pick",
            "lookup", "favorites", "sheetmusic", "convert", "replaygain", "duplicates", "baseline", "identify", "checklog",
            "ai-capabilities", "truehd", "ffmpeg", "credits", "selfcheck", "updates", "update", "mdct-scan", "path",
            "completion", "keys", "analyze", "spectro", "dupes", "dupe", "id", "riplog", "ai-caps", "capabilities",
        };

        /// <summary>The closest command to a typo, or null when nothing is close enough to be a likely intent.</summary>
        static string? SuggestCommand(string typed, IEnumerable<string> commands)
        {
            string word = typed.ToLowerInvariant();
            int limit = word.Length <= 3 ? 1 : 2;
            string? best = null;
            int bestDistance = int.MaxValue;
            foreach (string command in commands)
            {
                int distance = AudioQualityChecker.Services.MetadataEnrichmentService.Levenshtein(word, command);
                if (distance < bestDistance) { best = command; bestDistance = distance; }
            }
            return bestDistance <= limit ? best : null;
        }

        static string DidYouMean(string typed, IEnumerable<string> commands) =>
            SuggestCommand(typed, commands) is { } suggestion ? $" Did you mean '{suggestion}'?" : "";

        static async Task<bool> TryAwaitUpdateCheckAsync(Task<bool> updateCheck, TimeSpan timeout)
        {
            try
            {
                return await updateCheck.WaitAsync(timeout);
            }
            catch (TimeoutException)
            {
                return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch
            {
                return false;
            }
        }

        static string GetVersion()
        {
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            var ver = asm.GetName().Version;
            return ver != null ? UpdateMetadata.FormatVersion(ver) : "1.8.0";
        }

        // Analysis settings saved by the desktop app; the base for every scan unless --defaults.
        static IReadOnlyDictionary<string, string>? _guiOptions;
        static bool _guiAnalysisSettingsIgnored;

        static void LoadSharedOfflinePreference()
        {
            _guiOptions = SharedAnalysisPreferences.Read(AppPaths.AppDataPath("options.txt"));
            string path = AppPaths.AppDataPath("options.txt");
            if (!File.Exists(path)) return;
            foreach (string line in File.ReadLines(path))
            {
                int separator = line.IndexOf('=');
                if (separator > 0 && line[..separator] == "OfflineModeEnabled")
                    AudioAuditorSettings.OfflineMode = OptionsBool.Parse(line[(separator + 1)..], false);
            }
        }

        /// <summary>A file or folder given without a command, such as one dropped on the program, is scanned.</summary>
        internal static string[] ScanBarePath(string[] args)
        {
            string[] joined = JoinLeadingPath(args);
            return joined.Length > 0 && !IsKnownCommand(joined[0]) && (File.Exists(joined[0]) || Directory.Exists(joined[0]))
                ? ["scan", .. joined] : args;
        }

        /// <summary>True when the window was opened for this program alone, so it closes when the program ends.</summary>
        static bool OwnsConsoleWindow()
        {
            if (!OperatingSystem.IsWindows()) return false;
            return GetConsoleProcessList(new uint[2], 2) == 1;
            [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
            static extern uint GetConsoleProcessList([System.Runtime.InteropServices.Out] uint[] processes, uint count);
        }

        /// <summary>
        /// Re-joins arguments that were split by spaces but actually form a single path.
        /// e.g. ["analyze", "Cool", "Music", "Folder"] → ["analyze", "Cool Music Folder"]
        /// Keeps flags (--flag) and their values intact.
        /// </summary>
        static string[] RejoinArgs(string[] args)
        {
            // These take subcommands and key or action names, never paths, so nothing is glued together.
            if (args.Length > 0 && (args[0].Equals("updates", StringComparison.OrdinalIgnoreCase) || args[0].Equals("update", StringComparison.OrdinalIgnoreCase)
                || args[0].Equals("keys", StringComparison.OrdinalIgnoreCase)
                || args[0].Equals("profile", StringComparison.OrdinalIgnoreCase) || args[0].Equals("view", StringComparison.OrdinalIgnoreCase)
                || args[0].Equals("recent", StringComparison.OrdinalIgnoreCase) || args[0].Equals("guide", StringComparison.OrdinalIgnoreCase)
                || args[0].Equals("user-guide", StringComparison.OrdinalIgnoreCase))) return args;
            if (args.Length <= 1) return args;

            // Resource options are accepted globally, but command parsing needs the command first.
            if ((args[0].Equals("--cpu", StringComparison.OrdinalIgnoreCase)
                || args[0].Equals("--memory", StringComparison.OrdinalIgnoreCase))
                && FindCommandIndex(args) is > 0 and int commandIndex)
                args = args.Skip(commandIndex).Concat(args.Take(commandIndex)).ToArray();

            var result = new List<string>();
            // First arg is always the command
            result.Add(args[0]);

            var pathParts = new List<string>();
            Func<string, bool> exists = args[0].Equals("baseline", StringComparison.OrdinalIgnoreCase)
                ? IsBaselinePath : path => File.Exists(path) || Directory.Exists(path);
            bool expectingFlagValue = false;
            int startIndex = 1;

            if ((args[0].Equals("metadata", StringComparison.OrdinalIgnoreCase)
                 || args[0].Equals("truehd", StringComparison.OrdinalIgnoreCase)
                 || args[0].Equals("files", StringComparison.OrdinalIgnoreCase)
                 || args[0].Equals("baseline", StringComparison.OrdinalIgnoreCase)
                 || args[0].Equals("favorites", StringComparison.OrdinalIgnoreCase)
                 || args[0].Equals("meta", StringComparison.OrdinalIgnoreCase)
                 || args[0].Equals("tags", StringComparison.OrdinalIgnoreCase)
                 || (args[0].Equals("report", StringComparison.OrdinalIgnoreCase) && args.Length > 1
                     && args[1].Equals("diff", StringComparison.OrdinalIgnoreCase))) &&
                args.Length > 1 &&
                !IsFlagToken(args[1]))
            {
                result.Add(args[1]);
                startIndex = 2;
            }

            for (int i = startIndex; i < args.Length; i++)
            {
                string arg = args[i];

                if (expectingFlagValue)
                {
                    result.Add(arg);
                    expectingFlagValue = false;
                }
                else if (IsFlagToken(arg))
                {
                    // Flush any accumulated path parts
                    if (pathParts.Count > 0)
                    {
                        result.Add(string.Join(" ", pathParts));
                        pathParts.Clear();
                    }
                    result.Add(arg);
                    // Check if this flag expects a value argument
                    expectingFlagValue = OptionTakesValue(arg);
                }
                else
                {
                    // Accumulate path parts — prefer the longest valid path, but never let an
                    // incidental combined filename replace two valid, separately supplied inputs.
                    pathParts.Add(arg);
                    string joined = string.Join(" ", pathParts);
                    if (pathParts.Count > 1)
                    {
                        string prevJoined = string.Join(" ", pathParts.Take(pathParts.Count - 1));
                        if (exists(prevJoined) && (exists(arg) || !exists(joined)))
                        {
                            result.Add(prevJoined);
                            pathParts.Clear();
                            pathParts.Add(arg);
                        }
                    }
                    // Otherwise keep accumulating — the full join may become valid with more parts.
                }
            }

            // If the joined candidate does not exist but some individual arguments do, retain the
            // original boundaries rather than collapsing a missing input into its neighbour.
            if (pathParts.Count > 0)
            {
                string joined = string.Join(" ", pathParts);
                if (pathParts.Count > 1 && !exists(joined) && pathParts.Any(exists))
                    result.AddRange(pathParts);
                else
                    result.Add(joined);
            }

            return result.ToArray();
        }

        /// <summary>
        /// True for a real option token ("-v", "--json"), false for a dash that merely happens to
        /// sit inside an unquoted path.
        ///
        /// A bare "-" was being treated as a flag, which mattered because "Artist - Title.flac" is
        /// how most music is named: an unquoted path shattered into three fragments, each reported
        /// as "Path not found". A flag is a dash followed by a letter — everything else is text.
        /// </summary>
        static bool IsFlagToken(string arg) =>
            arg.Length > 1 && arg[0] == '-' && char.IsLetter(arg.TrimStart('-').FirstOrDefault());

        static string[] PrependConfigArgs(string[] args, string? configPath = null)
        {
            try
            {
                configPath ??= _configPath;
                var savedLines = File.Exists(configPath) ? File.ReadAllLines(configPath) : Array.Empty<string>();
                var effectiveLines = _sessionDefaultLines == null ? savedLines : MergeEverydayLines(savedLines, _sessionDefaultLines);
                return PrependDefaultLines(args, effectiveLines);
            }
            catch { return args; }
        }

        static string[] PrependDefaultLines(string[] args, IEnumerable<string> lines)
        {
                int commandIndex = FindCommandIndex(args);
                string command = commandIndex >= 0 ? args[commandIndex].ToLowerInvariant() : "";
                if (command == "export" && HasGlobalSwitch(args, "--from-report")) command = "report";
                var configLines = lines
                    .Select(l => l.Trim())
                    .Where(l => !string.IsNullOrEmpty(l) && !l.StartsWith('#'));
                var configArgs = new List<string>();
                bool explicitJsonFormat = HasGlobalSwitch(args, "--json") || HasGlobalSwitch(args, "--jsonl");
                bool namedScan = HasGlobalSwitch(args, "--profile") || _ui.ScanProfile != null;
                bool namedView = HasGlobalSwitch(args, "--view") || _ui.View != null;
                foreach (var line in configLines)
                {
                    var parts = SplitInteractiveInput(line);
                    for (int i = 0; i < parts.Length; i++)
                    {
                        string flag = parts[i];
                        bool keep = ConfigFlagApplies(flag, command)
                            && !(explicitJsonFormat && flag.ToLowerInvariant() is "--json" or "--jsonl")
                            && !(namedScan && command is "scan" or "analyze" or "export" && IsProfileScanOption(flag))
                            && !(namedView && flag.ToLowerInvariant() is "--sort" or "--columns");
                        if (keep) configArgs.Add(flag);
                        if (OptionTakesValue(flag) && i + 1 < parts.Length) { if (keep) configArgs.Add(parts[i + 1]); i++; }
                    }
                }
                if (configArgs.Count == 0) return args;
                // Keep the command first; defaults precede its explicit options so overrides win.
                if (commandIndex < 0) return configArgs.Concat(args).ToArray();
                return args.Take(commandIndex + 1).Concat(configArgs).Concat(args.Skip(commandIndex + 1)).ToArray();
        }

        // Interactive Mode - see Program.Interactive.cs
        // ═══════════════════════════════════════════
        //  Config
        // ═══════════════════════════════════════════

        static void RunConfigInteractive()
        {
            Console.WriteLine($"  Config file: {_configPath}");
            if (File.Exists(_configPath))
            {
                Console.WriteLine("  Current config:");
                SetColor(ConsoleColor.DarkGray);
                foreach (var line in File.ReadAllLines(_configPath))
                    Console.WriteLine($"    {line}");
                ResetColor();
            }
            else
            {
                Console.WriteLine("  No config file found.");
            }

            Console.WriteLine();
            Console.WriteLine("  Commands: [show / edit / reset / path]");
            Console.Write("  > ");
            string? action = Console.ReadLine()?.Trim().ToLowerInvariant();

            switch (action)
            {
                case "edit":
                    Console.WriteLine("  Enter flags (one per line, blank line to finish):");
                    Console.WriteLine("  Example: --threads 4");
                    Console.WriteLine("  Example: --cpu low");
                    Console.WriteLine("  Example: --memory auto");
                    Console.WriteLine("  Example: --thorough");
                    Console.WriteLine("  Example: --fast");
                    Console.WriteLine("  Example: --experimental-ai");
                    Console.WriteLine("  Example: --cosmic");
                    Console.WriteLine("  Example: --no-bpm");
                    Console.WriteLine("  Example: --no-silence");
                    Console.WriteLine("  Example: --status fake");
                    Console.WriteLine("  Example: # comment lines are ignored");
                    var lines = new List<string>();
                    while (true)
                    {
                        Console.Write("    ");
                        string? line = Console.ReadLine();
                        if (string.IsNullOrEmpty(line)) break;
                        lines.Add(line);
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
                    File.WriteAllLines(_configPath, lines);
                    Console.WriteLine($"  Saved {lines.Count} line(s) to config.");
                    break;

                case "reset":
                    if (File.Exists(_configPath))
                    {
                        File.Delete(_configPath);
                        Console.WriteLine("  Config file deleted.");
                    }
                    else Console.WriteLine("  No config file to delete.");
                    break;

                case "path":
                    Console.WriteLine($"  {_configPath}");
                    break;

                default:
                    // show — already shown above
                    break;
            }
        }

        // ═══════════════════════════════════════════
        //  Help
        // ═══════════════════════════════════════════

        internal static string Noun(int count, string singular, string? plural = null) =>
            count == 1 ? singular : plural ?? singular + "s";

        static void PrintHelp()
        {
            bool isWindows = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                System.Runtime.InteropServices.OSPlatform.Windows);
            string exe = ProgramName;
            string musicPath = isWindows ? "C:\\Music\\album" : "~/Music/album";
            string songPath = isWindows ? "C:\\Music\\song.flac" : "~/Music/song.flac";

            WriteWrapped(Console.Out, $@"
AudioAuditor CLI — Audio quality analysis from the command line

USAGE:
  {exe} <command> [options]

COMMANDS:
  SCAN AND RESULTS:
    scan         Analyze audio files or folders for quality (alias: analyze)
    info         Show detailed info for a single file
    export       Analyze and export results to a file
    report       Reopen or re-export saved reports without scanning audio
    watch        Keep running and scan audio files as they land in a folder

  AUDIO TOOLS:
    spectrogram  Generate and save spectrograms as PNG images
    convert      Convert audio formats with a preview and optional original deletion
    replaygain   Preview and write BS.1770-based track ReplayGain tags
    compare      Compare waveforms or export a paired spectrogram
    identify     Identify a track via AcoustID fingerprint
    checklog     Score an EAC/XLD/whipper CD rip log (CD Rip Checker)
    ai-capabilities  Show what AI detection this installation can actually do
    truehd       List container tracks or verify TrueHD/MLP audio
    ffmpeg       Show, install or remove optional extended-format tools
    mdct-scan    Calibrate the MDCT frame-alignment check against a folder

  METADATA AND LIBRARY:
    metadata     View, edit, or auto-enrich audio file metadata
    rename       Batch-rename files from their tags (preview-first)
    stats        Read all-time or date-filtered Wrapped statistics
    files        Preview and copy, move or save files to a playlist
    lookup       Build a track search link for a music service
    favorites    List, add, remove or reorder saved library favorites
    sheetmusic   Find IMSLP sheet music and web-search links for a track
    duplicates   Find duplicate tracks in a folder
    baseline     Save audio fingerprints and check later whether the sound changed

  GUIDES AND PREFERENCES:
    profile      Save and switch local scan settings separately from display
    view         Save and switch result layouts
    recent       Recent folders, reports, rerun and checkpoint recovery
    guide        Build an export, conversion or rename command
    user-guide   Read the guide to checks, verdicts and measurements
    whats-new    Read CLI changes and find familiar actions
    cache        status | on | off | clear: control CLI caching (default: on)
    keys         View and change the keys used in interactive mode (list | set | reset)

  MAINTENANCE:
    credits      Show credits; --list-notices lists full bundled license texts
    selfcheck    Run the built-in assertion suite against this build
    updates      Show update status or set auto on|off and advisories on|off
    update       Download and apply a signed Windows update after exit; --yes skips confirmation
    path         add | remove | status: make this copy the audioauditor command in new terminals
    completion   Print Tab completion for powershell, bash or zsh

AT THE INTERACTIVE PROMPT:
  menu         Everyday actions, with More tools for every command (F2)
  settings     Change everyday preferences; apply for this session or save defaults
  pick [dir]   Choose files/folders and stage a scan command (F4)

GLOBAL OPTIONS:
  --cpu <mode>     CPU usage mode: auto, low (2), medium (4), high (8), max (16)
  --memory <mb>    Memory threshold in MB (512-8192), or: auto, low, medium, high, max
                   Analysis requests a short cleanup at the threshold and may exceed it.
  --no-config      Ignore saved CLI config defaults for this run
  --defaults       Ignore the analysis settings saved in the desktop app for this run
  --cache          Enable scan-cache reads and writes for this command
  --no-cache       Skip scan-cache reads and writes for this command
  --allow-playlist-network SHARE
                   Allow embedded playlist paths on this share for this run; repeat for more shares
  --no-update-check Skip background update and advisory checks for this run
  --offline         Disable all network access for this run
  --no-auto-update Skip automatic installation for this run
  --no-advisories  Skip security and safety advisory checks for this run

  --no-color       Disable colored output
  --no-tips        Disable random scan tips
  --no-fun         Disable scanning annotations, tips, and completion messages
  --no-animation   Disable playful animation without disabling tips
  --animation      Enable playful animation
  --tips           Enable scan tips
  --no-banner      Hide the interactive startup artwork (--banner enables it)
  --theme <name>   Colour theme: default, midnight, ocean, solarized, high-contrast, mono
  --no-autoscroll  Keep the terminal where you scrolled it during scans (progress goes to the tab title)
  --eta            Show estimated time remaining during scan (default: off)
  --no-eta         Accepted for compatibility; ETA is off unless --eta is used
  --version, -V    Show version information
  --help, -h       Show command help

COMMON ANALYZE OPTIONS:
  --truehd-track <n> Select a TrueHD/MLP container track by stream index
  --truehd-presentation <n> Select presentation 0–3 (default: highest available)
  --verbose, -v     Show detailed per-file analysis
  --json            Output scan results as JSON
  --status <s>      Filter: real, fake, unknown, corrupt, optimized
  --filter <query>  Show only matching files, e.g. clip, ""is:ai ext:mp3"", ""-live bitrate<256""
  --sort <key>      Order files in each folder: name, cutoff, bitrate, status
  --profile <name>  Select scan settings for scan or export from audio
  --view <name>     Select a results layout for scan, report, results or browse
  --columns <list>  Pick columns, e.g. format,cutoff,lufs,dr,flags (export: any report column)
  --fail-on <list>  Exit 3 when any file matches, e.g. fake,corrupt or clip,ai
  --recursive, -r   Recurse into folders
  --no-recursive    Do not recurse into folders
  --fast            Skip local neural AI models and full-track measurements
  --thorough        Enable full measurements and wider local AI sampling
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
  --defects         Scan for suspected clicks, dropouts, stuck samples, repeats and cuts
  --no-defects      Disable audio defect scanning
  --defect-sensitivity <conservative|sensitive>  Choose the defect detection preset
  --bpm             Enable BPM detection
  --experimental-ai Enable experimental spectral AI detection
  --cosmic          Also check files with COSMIC (uploads them; needs an API key)
  --ai              Enable local AI provenance and watermark checks (off by default)
  --no-ai           Disable local AI provenance and metadata checks
  --always-full     Always run a full-file pass even when detectors are off
  --rip-log         Score the EAC/XLD/whipper log sitting next to the files (one run per folder)
  --cutoff-allow <hz> Don't flag as fake when frequency cutoff >= this Hz (default 19600)

EXAMPLES:
  {exe} scan ""{musicPath}""
  {exe} scan file.flac --verbose
  {exe} scan ""{musicPath}"" --status fake
  {exe} scan ""{musicPath}"" --lufs --filter clip --sort cutoff
  {exe} scan ""{musicPath}"" --fail-on fake,corrupt
  {exe} export ""{musicPath}"" -o results.csv
  {exe} spectrogram ""{songPath}"" -o spectrograms/
  {exe} metadata show ""{songPath}""
  {exe} info ""{songPath}""

Use <command> --help for detailed command help.
Read a license: {exe} credits --license TrueHD-LICENSE.txt
Aliases: analyze=scan, spectro=spectrogram, dupe/dupes=duplicates,
         id=identify, riplog=checklog, ai-caps/capabilities=ai-capabilities.
");
        }

        /// <summary>
        /// The command as the user types it: "audioauditor" once <c>path add</c> installed it, or
        /// ".\AudioAuditorCLI" / "./AudioAuditorCLI" for the portable download.
        /// </summary>
        static string ProgramName
        {
            get
            {
                string name = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "");
                if (name.Length == 0 || name.Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return "audioauditor";
                if (name.Equals(Path.GetFileNameWithoutExtension(CommandFileName), StringComparison.OrdinalIgnoreCase)) return name;
                return (OperatingSystem.IsWindows() ? ".\\" : "./") + name;
            }
        }

        /// <summary>Help text is written with "audioauditorcli" as a placeholder for <see cref="ProgramName"/>.</summary>
        static string WithProgramName(string text) => text.Replace("audioauditorcli", ProgramName, StringComparison.Ordinal);

        static void WriteHelp(string text) => WriteWrapped(Console.Out, WithProgramName(text), Console.IsOutputRedirected);

        // Analyze + Export + Metadata + Info commands - see Program.Commands.cs
        // Console UI helpers (progress, colors, tables, exporters) - see Program.ConsoleUI.cs
        // ═══════════════════════════════════════════
        //  Spectrogram
        // ═══════════════════════════════════════════

        static void SaveRgb24AsPng(byte[] rgb24, int width, int height, string outputPath)
        {
            using var bitmap = Rgb24Bitmap(rgb24, width, height);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write);
            data.SaveTo(fs);
        }

        static SKBitmap Rgb24Bitmap(byte[] rgb24, int width, int height)
        {
            var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
            var pixels = bitmap.GetPixels();
            unsafe
            {
                byte* dst = (byte*)pixels.ToPointer();
                for (int i = 0; i < width * height; i++)
                {
                    dst[i * 4 + 0] = rgb24[i * 3 + 0]; // R
                    dst[i * 4 + 1] = rgb24[i * 3 + 1]; // G
                    dst[i * 4 + 2] = rgb24[i * 3 + 2]; // B
                    dst[i * 4 + 3] = 255;               // A
                }
            }
            return bitmap;
        }

        // ═══════════════════════════════════════════
        //  CPU / Memory Preset Parsing
        // ═══════════════════════════════════════════

        static int ParseCpuPreset(string value)
        {
            return value.ToLowerInvariant() switch
            {
                "auto" or "balanced" => Math.Max(1, Environment.ProcessorCount / 2),
                "low" => 2,
                "medium" or "med" => 4,
                "high" => 8,
                "max" or "maximum" => 16,
                _ when int.TryParse(value, out int n) && n is >= 1 and <= 32 => n,
                _ => throw new ArgumentException($"Invalid CPU preset: {value}")
            };
        }

        static int ParseMemoryPreset(string value)
        {
            return value.ToLowerInvariant() switch
            {
                "auto" or "balanced" => 0, // no limit
                "low" => 512,
                "medium" or "med" => 1024,
                "high" => 2048,
                "very-high" or "veryhigh" => 4096,
                "max" or "maximum" => 8192,
                _ when int.TryParse(value, out int n) && n is >= 256 and <= 16384 => n,
                _ => throw new ArgumentException($"Invalid memory preset: {value}")
            };
        }

        // ═══════════════════════════════════════════
        //  Temp Directory Cleanup
        // ═══════════════════════════════════════════

        static void CleanupTempDirs() => CleanupTempDirsCore(preserveSession: true);

        static void CleanupTempDirsOnExit() => CleanupTempDirsCore(preserveSession: false);

        static void CleanupTempDirsCore(bool preserveSession)
        {
            lock (_tempDirs)
            {
                for (int i = _tempDirs.Count - 1; i >= 0; i--)
                {
                    string dir = _tempDirs[i];
                    if (preserveSession && _interactiveSession && _sessionResults != null)
                    {
                        string prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)) + Path.DirectorySeparatorChar;
                        bool inUse = _sessionResults.Any(row => new[] { CueVirtualTracks.AudioPath(row), row.CueSheetPath }
                            .Any(path => !string.IsNullOrWhiteSpace(path) && IsWithinDirectory(path!, prefix)));
                        if (inUse) continue;
                    }
                    try { Directory.Delete(dir, true); } catch { }
                    _tempDirs.RemoveAt(i);
                }
            }
        }

        static bool IsWithinDirectory(string path, string directoryPrefix)
        {
            try
            {
                return Path.GetFullPath(path).StartsWith(directoryPrefix,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
