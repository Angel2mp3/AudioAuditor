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
    {        // ═══════════════════════════════════════════
        //  Interactive Mode
        // ═══════════════════════════════════════════

        static async Task<int> RunInteractive(Task<bool> updateCheck, bool useConfig = true)
        {
            bool liveStartup = CanUseLiveTerminal();
            bool isWindows = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                System.Runtime.InteropServices.OSPlatform.Windows);

            if (liveStartup) Console.Title = "AudioAuditorCLI";
            WriteInteractiveWelcome(liveStartup);

            // Show update notification if available
            if (await TryAwaitUpdateCheckAsync(updateCheck, TimeSpan.FromSeconds(2)))
            {
                var ver = AudioQualityChecker.Services.UpdateChecker.LatestVersion;
                if (ver != null)
                {
                    SetColor(ConsoleColor.Yellow);
                    WriteUpdateAnnouncement(Console.Out, ver, GetVersion(), UpdateChecker.LatestAnnouncement);
                    ResetColor();
                    Console.WriteLine();
                }
            }

            // Windows starts elevated and some shell-launched programs in System32, where Tab, ls and the file picker are no use.
            if (isWindows && string.Equals(Directory.GetCurrentDirectory(), Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase)
                && Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } home && Directory.Exists(home))
                Directory.SetCurrentDirectory(home);
            string lastPath = Directory.GetCurrentDirectory();
            _interactiveSession = true;
            _lineEditor = new LineEditor(AppPaths.AppDataPath("cli-history.txt"), InteractiveCommands);
            ConfigureLineEditor(_lineEditor);
            _lineEditor.Navigate = (action, text, cursor) =>
            {
                if (action == "prompt.menu")
                {
                    string? staged = DispatchMenu(RunMenu());
                    _lineEditor.SubmitNavigation = SubmitMenuCommand(staged);
                    return staged == null ? null : (staged, staged.Length);
                }
                var targets = PickTargets(null);
                return targets == null ? null : StageTargets(text, cursor, targets);
            };
            foreach (string warning in KeyBindings.Warnings)
                ColorWriteLine(ConsoleColor.Yellow, "  " + warning + " (ignored; defaults kept)");

            string? pendingInput = null;
            while (true)
            {
                PrintCliUpdateNotices(); // background checks finish while the session is open
                bool live = CanUseLiveTerminal();
                string? input = pendingInput ?? (live
                    ? _lineEditor.ReadLine($"{PromptStart()}audioauditor\x1b[0m> ", "audioauditor> ".Length, live: true)
                    : ReadPlainPrompt());
                pendingInput = null;
                if (input == null) break; // Ctrl+C / EOF
                input = input.Trim();
                if (string.IsNullOrEmpty(input)) continue;
                if (live) _lineEditor.Remember(input); // scripted input is not the user's history

                // "/words" searches the session; an existing absolute path (Linux/macOS) still scans.
                if (input.StartsWith('/') && !File.Exists(input) && !Directory.Exists(input))
                {
                    RunSearch(ParseQuery(input[1..]));
                    Console.WriteLine();
                    continue;
                }

                // Parse the interactive input into command + args
                var parts = SplitInteractiveInput(input);
                if (parts.Length == 0) continue;

                // The argv entry point rejoins unquoted paths containing spaces (RejoinArgs);
                // interactive mode handed them on as fragments, so `scan D:\My Music\album` came
                // back as three "Path not found" warnings while the quoted form worked. Only
                // rejoin when nothing was quoted — quoting is how you pass two separate paths,
                // and merging those into one would be a worse bug than the one being fixed.
                if (!input.Contains('"'))
                    parts = RejoinArgs(JoinLeadingPath(parts));

                using var cachePolicy = new CliCacheScope(parts, useConfig);
                using var uiDefaults = new CommandUiDefaults(!useConfig || HasGlobalSwitch(parts, "--no-config") || HasGlobalSwitch(parts, "--resume"));
                if (useConfig && !HasGlobalSwitch(parts, "--no-config") && !HasGlobalSwitch(parts, "--resume"))
                    parts = PrependConfigArgs(parts);
                else if (_sessionDefaultLines != null && !HasGlobalSwitch(parts, "--resume"))
                    parts = PrependDefaultLines(parts, _sessionDefaultLines);
                try { parts = ApplyGlobalSwitches(parts, out _); }
                catch (ArgumentException error) { Error(error.Message); continue; }
                if (parts.Length == 0) continue;

                IDisposable? trueHdSelection;
                try { trueHdSelection = parts.FirstOrDefault()?.ToLowerInvariant() is "profile" or "guide" or "user-guide" ? null : ParseTrueHdOptions(ref parts); }
                catch (ArgumentException error) { Error(error.Message); continue; }
                using var selectionScope = trueHdSelection;
                if (parts.Length == 0) continue;

                string cmd = parts[0].ToLowerInvariant();
                using var interruptGuard = new PromptInterruptGuard();
                try
                {
                if (!_runningReviewedCommand && CanUseLiveTerminal() && MissingGuidedChoices(parts)
                    && !(cmd == "export" && _sessionResults != null && IsSessionExport(parts.Skip(1).ToArray())))
                {
                    await RunGuide(parts, explicitGuide: false);
                    continue;
                }

                switch (cmd)
                {
                    case "cache": RunCache(parts.Skip(1).ToArray()); break;
                    case "whats-new": RunWhatsNew(parts.Skip(1).ToArray()); break;
                    case "profile": case "view": RunProfiles(cmd, parts.Skip(1).ToArray()); break;
                    case "recent": await RunRecent(parts.Skip(1).ToArray()); break;
                    case "guide": await RunGuide(parts.Skip(1).ToArray()); break;
                    case "user-guide": RunUserGuide(parts.Skip(1).ToArray()); break;
                    case "menu":
                        if (parts.Contains("--help") || parts.Contains("-h")) { NavigationCommand(cmd, parts); break; }
                        var staged = DispatchMenu(RunMenu());
                        if (SubmitMenuCommand(staged)) pendingInput = staged;
                        else _lineEditor.InitialText = staged;
                        break;
                    case "settings":
                        if (parts.Contains("--help") || parts.Contains("-h")) { NavigationCommand(cmd, parts); break; }
                        RunSettings();
                        break;
                    case "pick":
                        if (parts.Contains("--help") || parts.Contains("-h")) { NavigationCommand(cmd, parts); break; }
                        var picked = PickTargets(parts.Length > 1 ? parts[1] : null);
                        if (picked != null) _lineEditor.InitialText = StageTargets("", 0, picked).Text;
                        break;
                    case "exit" or "quit" or "q":
                        Console.WriteLine("Goodbye!");
                        return 0;

                    case "help" or "?":
                        PrintInteractiveHelp();
                        break;

                    case "search" or "find" or "/":
                        RunSearch(parts.Skip(1).ToArray());
                        break;
                    case "results": RunResults(parts.Skip(1).ToArray()); break;
                    case "browse": RunBrowse(parts.Skip(1).ToArray()); break;
                    case "keys": RunKeys(parts.Skip(1).ToArray()); break;
                    case "open": RunOpen(parts.Skip(1).ToArray()); break;
                    case "path": RunPathCommand(parts.Skip(1).ToArray()); break;
                    case "history":
                        if (parts.Length > 1 && parts[1].Equals("clear", StringComparison.OrdinalIgnoreCase))
                        {
                            _lineEditor.ClearHistory();
                            Console.WriteLine("  Command history cleared.");
                        }
                        else
                        {
                            var entries = _lineEditor.History;
                            for (int i = Math.Max(0, entries.Count - 50); i < entries.Count; i++)
                                Console.WriteLine($"  {i + 1,4}  {entries[i]}");
                            if (entries.Count == 0) Console.WriteLine("  No command history yet.");
                        }
                        break;

                    case "scan" or "analyze":
                        if (parts.Length < 2)
                        {
                            if (CanUseLiveTerminal())
                            {
                                var targets = PickTargets(null);
                                if (targets != null) _lineEditor.InitialText = StageTargets("", 0, targets).Text;
                                break;
                            }
                            string? scanPath = PromptLine("Path to scan: ")?.Trim().Trim('"');
                            if (string.IsNullOrEmpty(scanPath)) { Console.WriteLine("No path provided."); break; }
                            parts = new[] { cmd, scanPath };
                        }
                        // Remember last scanned path for convenience
                        lastPath = parts[1].Trim('"');
                        await RunAnalyze(parts.Skip(1).ToArray());
                        break;

                    case "info":
                    case "convert":
                    case "replaygain":
                        if (cmd is "convert" or "replaygain")
                        {
                            await RunAudioTool(parts.Skip(1).ToArray(), convert: cmd == "convert");
                            break;
                        }
                        if (parts.Length < 2)
                        {
                            string? infoPath = PromptLine("File path: ")?.Trim().Trim('"');
                            if (string.IsNullOrEmpty(infoPath)) { Console.WriteLine("No path provided."); break; }
                            parts = new[] { cmd, infoPath };
                        }
                        await RunInfo(parts.Skip(1).ToArray());
                        break;

                    case "export" when _sessionResults != null && IsSessionExport(parts.Skip(1).ToArray()):
                        try { ExportSession(parts.Skip(1).ToArray()); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                        { Error(error.Message); }
                        break;

                    case "export":
                        if (parts.Length < 2)
                        {
                            string? exportSrc = PromptLine("Path to scan: ")?.Trim().Trim('"');
                            if (string.IsNullOrEmpty(exportSrc)) { Console.WriteLine("No path provided."); break; }
                            string? exportDst = PromptLine("Output file (e.g. results.csv): ")?.Trim().Trim('"');
                            if (string.IsNullOrEmpty(exportDst)) { Console.WriteLine("No output specified."); break; }
                            parts = new[] { cmd, exportSrc, "-o", exportDst };
                        }
                        RunExport(parts.Skip(1).ToArray());
                        break;

                    case "report": RunReport(parts.Skip(1).ToArray()); break;
                    case "stats": RunStats(parts.Skip(1).ToArray()); break;
                    case "files": RunFiles(parts.Skip(1).ToArray()); break;
                    case "compare": RunCompare(parts.Skip(1).ToArray()); break;
                    case "lookup": RunLookup(parts.Skip(1).ToArray()); break;
                    case "favorites": RunFavorites(parts.Skip(1).ToArray()); break;
                    case "sheetmusic": await RunSheetMusic(parts.Skip(1).ToArray()); break;
                    case "truehd": await RunTrueHd(parts.Skip(1).ToArray()); break;
                    case "ffmpeg": await RunFfmpeg(parts.Skip(1).ToArray()); break;
                    case "ai-capabilities" or "ai-caps" or "capabilities": RunAiCapabilities(parts.Skip(1).ToArray()); break;
                    case "selfcheck": RunSelfCheck(parts.Skip(1).ToArray()); break;
                    case "mdct-scan": RunMdctScan(parts.Skip(1).ToArray()); break;
                    case "watch": await RunWatch(parts.Skip(1).ToArray()); break;
                    case "completion": RunCompletion(parts.Skip(1).ToArray()); break;

                    case "metadata" or "meta" or "tags":
                        if (parts.Length < 2)
                        {
                            string? action = PromptLine("Action (show/set/strip): ")?.Trim();
                            if (string.IsNullOrEmpty(action)) { Console.WriteLine("No action specified."); break; }
                            string? metaFile = PromptLine("File path: ")?.Trim().Trim('"');
                            if (string.IsNullOrEmpty(metaFile)) { Console.WriteLine("No path provided."); break; }
                            parts = new[] { cmd, action, metaFile };
                        }
                        RunMetadata(parts.Skip(1).ToArray());
                        break;

                    case "spectrogram" or "spectro":
                        if (parts.Length < 2)
                        {
                            string? spectroPath = PromptLine("File/folder path: ")?.Trim().Trim('"');
                            if (string.IsNullOrEmpty(spectroPath)) { Console.WriteLine("No path provided."); break; }
                            parts = new[] { cmd, spectroPath };
                        }
                        RunSpectrogram(parts.Skip(1).ToArray());
                        break;

                    case "rename":
                        if (parts.Length < 2)
                        {
                            string? rnPath = PromptLine("Path to rename: ")?.Trim().Trim('"');
                            if (string.IsNullOrEmpty(rnPath)) { Console.WriteLine("No path provided."); break; }
                            parts = new[] { cmd, rnPath };
                        }
                        RunRename(parts.Skip(1).ToArray());
                        break;

                    case "duplicates" or "dupes" or "dupe":
                        if (parts.Length < 2)
                        {
                            string? dpPath = PromptLine("Folder to scan: ")?.Trim().Trim('"');
                            if (string.IsNullOrEmpty(dpPath)) { Console.WriteLine("No path provided."); break; }
                            parts = new[] { cmd, dpPath };
                        }
                        RunDuplicates(parts.Skip(1).ToArray());
                        break;

                    case "baseline":
                        RunBaseline(parts.Skip(1).ToArray());
                        break;

                    case "identify" or "id":
                        if (parts.Length < 2)
                        {
                            string? idPath = PromptLine("File to identify: ")?.Trim().Trim('"');
                            if (string.IsNullOrEmpty(idPath)) { Console.WriteLine("No path provided."); break; }
                            parts = new[] { cmd, idPath };
                        }
                        await RunIdentify(parts.Skip(1).ToArray());
                        break;

                    case "cd":
                        if (parts.Length >= 2)
                        {
                            string dir = parts[1].Trim('"');
                            if (Directory.Exists(dir))
                            {
                                Directory.SetCurrentDirectory(dir);
                                Console.WriteLine($"  Changed to: {Directory.GetCurrentDirectory()}");
                            }
                            else Console.WriteLine($"  Directory not found: {dir}");
                        }
                        else Console.WriteLine($"  Current: {Directory.GetCurrentDirectory()}");
                        break;

                    case "ls" or "dir":
                    {
                        string targetDir = parts.Length >= 2 ? parts[1].Trim('"') : Directory.GetCurrentDirectory();
                        if (!Directory.Exists(targetDir)) { Console.WriteLine($"  Not found: {targetDir}"); break; }
                        var dirs = Directory.GetDirectories(targetDir);
                        var dirFiles = Directory.GetFiles(targetDir);
                        SetColor(ConsoleColor.Cyan);
                        foreach (var d in dirs) Console.WriteLine($"  [DIR] {TerminalFrame.HumanText(Path.GetFileName(d))}");
                        ResetColor();
                        int audioCount = 0;
                        foreach (var f in dirFiles)
                        {
                            bool isAudio = SupportedExtensions.Contains(Path.GetExtension(f));
                            bool isArchive = ArchiveExtensions.Contains(Path.GetExtension(f));
                            if (isAudio) { SetColor(ConsoleColor.Green); audioCount++; }
                            else if (isArchive) SetColor(ConsoleColor.Yellow);
                            Console.WriteLine($"  {TerminalFrame.HumanText(Path.GetFileName(f))}");
                            ResetColor();
                        }
                        Console.WriteLine($"\n  {dirs.Length:N0} {Noun(dirs.Length, "folder")}, {dirFiles.Length:N0} {Noun(dirFiles.Length, "file")} ({audioCount:N0} audio)");
                        break;
                    }

                    case "version":
                        Console.WriteLine($"AudioAuditor CLI v{GetVersion()}");
                        Console.WriteLine($"Runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
                        Console.WriteLine($"OS: {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
                        break;

                    case "checklog" or "riplog":
                        await RunCheckLog(parts.Skip(1).ToArray());
                        break;

                    case "credits":
                        RunCredits(parts.Skip(1).ToArray());
                        break;

                    case "clear" or "cls":
                        // Console.Clear() throws "The handle is invalid" whenever output is
                        // redirected (a piped or scripted session), which killed the whole process.
                        try { Console.Clear(); } catch { /* nothing to clear without a console */ }
                        break;

                    case "updates":
                    case "update":
                        await RunUpdateCommand(parts.Skip(1).ToArray(), cmd == "update");
                        break;
                    case "config":
                        if (parts.Length > 1 && parts[1] == "advanced") RunConfigInteractive();
                        else RunSettings();
                        break;
                    case "theme":
                        RunThemeCommand(parts.Skip(1).ToArray());
                        break;
                    case "autoscroll":
                        RunAutoScrollCommand(parts.Skip(1).ToArray());
                        break;

                    default:
                        // If the input looks like a path, auto-scan it
                        string possiblePath = parts[0].Trim('"');
                        if (File.Exists(possiblePath) || Directory.Exists(possiblePath))
                        {
                            Console.WriteLine($"  Scanning: {possiblePath}");
                            lastPath = possiblePath;
                            await RunAnalyze(parts);
                        }
                        else
                        {
                            ColorWriteLine(ConsoleColor.Yellow, $"  Unknown command: {TerminalFrame.HumanText(parts[0])}.{DidYouMean(cmd, InteractiveCommands)} Type 'help' for available commands.");
                        }
                        break;
                }

                }
                catch (OperationCanceledException) { Console.WriteLine("  Cancelled."); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
                { Error(error.Message); }
                Console.WriteLine();
            }

            return 0;
        }

        static LineEditor _lineEditor = new(null, Array.Empty<string>());

        static readonly string[] InteractiveCommands =
        {
            "profile", "view", "recent", "guide", "user-guide", "cache", "whats-new",
            "scan", "analyze", "info", "export", "report", "stats", "files", "compare", "lookup", "favorites",
            "sheetmusic", "truehd", "ffmpeg", "metadata", "spectrogram", "rename", "convert", "replaygain",
            "duplicates", "baseline", "identify", "checklog", "search", "results", "browse", "open", "history", "path", "cd", "ls",
            "clear", "version", "credits", "ai-capabilities", "selfcheck", "mdct-scan", "config", "theme", "autoscroll", "updates", "watch", "completion",
            "keys", "menu", "settings", "pick", "help", "exit"
        };

        static string? ReadPlainPrompt()
        {
            if (Console.IsOutputRedirected) Console.Write("audioauditor");
            else ColorWrite(ConsoleColor.Green, "audioauditor");
            Console.Write("> ");
            return Console.ReadLine();
        }

        /// <summary>A follow-up question ("Path to scan:") with path completion when the terminal allows it.</summary>
        static string? PromptLine(string label) =>
            _lineEditor.ReadLine(label, label.Length, CanUseLiveTerminal(), pathsOnly: true);

        static void PrintInteractiveHelp()
        {
            WriteWrapped(Console.Out, @"
  COMMANDS:
    scan <path>          Scan files or folders for quality (alias: analyze)
    scan <path> -v       Scan with verbose output
    scan <path> --json   Scan and output as JSON
    scan <path> --fast   Skip local neural AI models and full-track measurements
    scan <path> --thorough Enable full measurements and wider local AI sampling
    scan <path> --changed  Rescan only new or changed files and summarize what is new
    info <file>          Detailed analysis of a single file
    export <path> -o f   Analyze and export to file (csv, txt, pdf, xlsx, docx)
    report <file>        Read or re-export saved results without scanning
    report diff <a> <b>  Show which files changed verdict between two saved reports
    stats                Read saved Wrapped statistics (--from/--to)
    files <action>       Copy, move or save a playlist (preview-first)
    compare <a> <b>      Compare waveforms or export paired spectrograms
    lookup <file>        Build a music-service search link
    favorites <action>   List or update saved library favorites
    sheetmusic <file>     Find IMSLP sheet-music links
    truehd <action>      Inspect managed TrueHD streams and verification
    ffmpeg <action>      Check, install or remove managed extended formats
    metadata show <file> View file metadata/tags
    metadata set <file>  Edit metadata (add --title, --artist, etc.)
    metadata enrich <p>  Auto-fill missing tags from online sources (--dry-run)
    metadata <action>    clean, import, copy, transfer, write-analysis or batch
    spectrogram <path>   Generate spectrogram PNG(s) (alias: spectro)
    rename <path>        Batch-rename files from tags (preview-first, --dry-run)
    convert <path>       Convert formats with a preview; originals are kept by default
    replaygain <path>    Preview and write track loudness tags
    duplicates <path>    Find duplicate tracks in a folder
    baseline <cmd> <path>  Save, check, accept or forget audio fingerprints
    identify <file>      Identify a track via AcoustID fingerprint
    checklog <path>      Score an EAC/XLD/whipper CD rip log (alias: riplog)

  PROFILES, RECOVERY AND GUIDES:
    whats-new            Read CLI changes and find familiar actions
    cache status|on|off   Inspect or save the CLI cache preference (default: on)
    cache clear          Clear results shared with the GUI; confirmation required
    profile              Save and switch local scan settings
    view                 Save and switch display layouts
    recent               Recent targets, reports, rerun and scan checkpoints
    guide <command>      Build an export, conversion or rename command
    user-guide [topic]   Read the guide to checks, verdicts and measurements
    settings             Preview preferences; apply for session or save defaults

  RESULTS FROM THIS SESSION:
    browse [filter]      Full-screen results browser: move, filter, sort, open details,
                         f flagged only, o open · r reveal · c copy path · s spectrogram
    search               Open the search bar: type to filter, ↑↓ choose, Enter details
                         Tab, then o open · r reveal · c copy path · s spectrogram · t sort
    search <words>       List matching files (alias: /words). Filters: status:fake
                         folder:<name> ext:flac artist:<name> is:ai is:clip bitrate<256
                         A minus sign excludes: search remix -is:clip
    results [-v]         Show the last scan or report. Use results --help for display options
    results --sort <key> Sort within each folder: cutoff, bitrate, status or name
    results --browse     Open the last results in the full-screen browser
    open <n|name>        Full details for row n of the last listing, or a file name
    export -o <file>     Export the last results without rescanning

  NAVIGATION:
    menu                 Search commands and actions (F2)
    pick [directory]     Select files/folders and stage a scan command (F4)
    cd <dir>             Change working directory
    ls / dir             List files in current directory
    clear / cls          Clear screen

  OTHER:
    version              Show version info
    credits              Show credits; --list-notices lists bundled license texts
    ai-capabilities      Show installed AI detection capabilities (alias: ai-caps)
    selfcheck            Run this build's built-in assertion suite
    mdct-scan <folder>    Calibrate the MDCT frame-alignment check
    watch <folder>       Scan audio files as they land in a folder (/ search · q stop)
    completion <shell>   Print Tab completion for powershell, bash or zsh
    settings / config    Change everyday settings; apply for session or save defaults
    config advanced      Edit raw CLI configuration
    theme [name]         List or switch colour themes (add --save to keep)
    autoscroll on|off    Follow scan progress at the bottom of the terminal (add --save to keep)
    keys                 View and change every key binding (keys list · keys set · keys reset)
    history [clear]      Show or clear saved command history
    path add|remove      Make this copy the audioauditor command in new terminals
    help / ?             Show this help
    exit / quit / q      Exit AudioAuditor

  TIPS:
    • Drag a file or folder into this window to paste its path
    • Just type/paste a path to auto-scan it
    • Tab completes commands, flags and paths; press Tab twice on a flag to see what each one does
    • ↑↓ recall earlier commands, Ctrl+R searches them, and → accepts the grey suggestion
      (commands containing keys, tokens or secrets are never saved)
    • Ctrl+←/→ move by word, Ctrl+W deletes a word, Ctrl+K deletes to the end of the line
    • The keys named here are the defaults; keys shows and changes yours
    • Common flags work here too: --verbose, --status fake, --cpu low, --memory auto
    • --cache and --no-cache override caching for one command; the GUI preference is separate
    • Use --no-config, --no-update-check, --no-tips, or --no-fun for quieter runs
");
        }

        /// <summary>
        /// Splits interactive input respecting quoted strings.
        /// e.g. scan "C:\My Music\album" -v → ["scan", "C:\My Music\album", "-v"]
        /// </summary>
        /// <summary>A path typed on its own is scanned; this keeps one with unquoted spaces in one piece.</summary>
        internal static string[] JoinLeadingPath(string[] parts)
        {
            string[] words = parts.TakeWhile(part => !IsFlagToken(part)).ToArray();
            string path = string.Join(' ', words);
            return words.Length > 1 && !IsKnownCommand(words[0]) && (File.Exists(path) || Directory.Exists(path))
                ? [path, .. parts.Skip(words.Length)] : parts;
        }

        internal static string[] SplitInteractiveInput(string input)
        {
            var parts = new List<string>();
            bool inQuotes = false;
            bool tokenStarted = false;
            var current = new System.Text.StringBuilder();

            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    tokenStarted = true;
                }
                else if (char.IsWhiteSpace(c) && !inQuotes)
                {
                    if (tokenStarted)
                    {
                        parts.Add(current.ToString());
                        current.Clear();
                        tokenStarted = false;
                    }
                }
                else
                {
                    current.Append(c);
                    tokenStarted = true;
                }
            }

            if (tokenStarted)
                parts.Add(current.ToString());

            return parts.ToArray();
        }

    }
}
