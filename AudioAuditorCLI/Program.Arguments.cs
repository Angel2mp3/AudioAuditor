namespace AudioQualityChecker.CLI;

partial class Program
{
    private static AudioQualityChecker.Services.PlaylistAudioAccess _playlistAccess = new();
    static string? ValidateOptionValues(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
            if (OptionTakesValue(args[i]))
            {
                if (i + 1 == args.Length || IsMissingValue(args[i], args[i + 1]))
                    return $"Missing value for {args[i]}.";
                i++;
            }
        return null;
    }

    /// <summary>A filter may start with a minus sign to exclude files; every other value that does is the next option.</summary>
    static bool IsMissingValue(string option, string next) => IsFlagToken(next)
        && !(option.Equals("--filter", StringComparison.OrdinalIgnoreCase) && next.Length > 2 && next[1] != '-');

    static bool IsGlobalSwitch(string arg) => arg.ToLowerInvariant() is
        "--no-color" or "--no-colour" or "--no-tips" or "--tips" or "--no-fun" or "--no-animation" or "--animation" or "--no-banner" or "--banner" or "--eta"
        or "--no-eta" or "--no-autoscroll" or "--autoscroll" or "--theme" or "--no-config" or "--defaults" or "--no-update-check" or "--no-auto-update" or "--no-advisories" or "--offline" or "--allow-playlist-network" or "--cache" or "--no-cache";

    static bool OptionTakesValue(string arg) => arg.ToLowerInvariant() is
        "--profile" or "--view" or "--theme" or "--search" or "--defect-sensitivity" or "--allow-playlist-network" or "--truehd-track" or "--truehd-presentation" or
        "--from-report" or "--from" or "--to" or "--fields" or "--input" or "--source" or "--track-start" or
        "--name-case" or "--spaces" or "--track-padding" or "--find" or "--replace" or
        "--service" or "--region" or "--custom-url" or
        "--checkpoint" or "--resume" or "--quality" or "--bitrate" or
        "--status" or "--threads" or "-o" or "--output" or "--format" or "--cutoff-allow"
        or "--title" or "--artist" or "--album" or "--album-artist" or "--year"
        or "--track" or "--track-count" or "--disc" or "--disc-count" or "--genre"
        or "--composer" or "--conductor" or "--grouping" or "--copyright"
        or "--comment" or "--lyrics" or "--cover" or "--cpu" or "--memory" or "--width" or "--height"
        or "--style" or "--folder-mode" or "--pattern" or "--folder-pattern" or "--conflict"
        or "--by" or "--api-key" or "--discogs-token" or "--fanarttv-key" or "--streaming-link"
        or "--spotify-id" or "--spotify-secret" or "--youtube-key" or "--hole-factor"
        or "--channel" or "--window" or "--colormap" or "--floor" or "--ceiling" or "--end-seconds"
        or "--limit" or "--seed" or "--layout" or "--name"
        or "--sort" or "--filter" or "--columns" or "--fail-on" or "--display" or "--wrap";

    static bool HasGlobalSwitch(string[] args, string flag)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase)) return true;
            if (OptionTakesValue(args[i])) i++;
        }
        return false;
    }

    static string[] ApplyGlobalSwitches(string[] args, out bool skipUpdateCheck)
    {
        skipUpdateCheck = false;
        _guiAnalysisSettingsIgnored = false;
        var allowedPlaylistShares = new List<string>();
        var remaining = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--no-color" or "--no-colour": _noColor = true; break;
                case "--no-tips": _noTips = true; break;
                case "--tips": _noTips = false; break;
                case "--no-animation": _noAnimation = true; break;
                case "--animation": _noAnimation = false; _noFun = false; break;
                case "--no-banner": _noBanner = true; break;
                case "--banner": _noBanner = false; break;
                case "--no-fun": _noFun = _noTips = true; break;
                case "--eta": _noEta = false; break;
                case "--no-eta": _noEta = true; break;
                case "--no-autoscroll": _noAutoScroll = true; break;
                case "--autoscroll": _noAutoScroll = false; break;
                case "--theme":
                    if (i + 1 >= args.Length || IsFlagToken(args[i + 1])) throw new ArgumentException("Missing value for --theme.");
                    _theme = FindTheme(args[++i]) ?? throw new ArgumentException($"Unknown theme '{args[i]}'. Available: {string.Join(", ", Themes.Select(t => t.Name))}.");
                    break;
                case "--no-update-check": skipUpdateCheck = true; break;
                case "--no-auto-update": _cliNoAuto = true; break;
                case "--no-advisories": _cliNoAdvisories = true; break;
                case "--no-config": break;
                case "--defaults": _guiAnalysisSettingsIgnored = true; break;
                case "--cache" or "--no-cache": break; // Resolved from explicit arguments before config defaults are prepended.
                case "--offline": AudioAuditorSettings.OfflineMode = true; skipUpdateCheck = true; break;
                case "--allow-playlist-network":
                    if (i + 1 >= args.Length || IsFlagToken(args[i + 1])) throw new ArgumentException("Missing value for --allow-playlist-network.");
                    allowedPlaylistShares.Add(args[++i]);
                    break;
                default:
                    remaining.Add(args[i]);
                    if (OptionTakesValue(args[i]) && i + 1 < args.Length)
                        remaining.Add(args[++i]);
                    break;
            }
        }
        _playlistAccess = new(allowedShares: allowedPlaylistShares);
        return remaining.ToArray();
    }

    static bool IsAnalysisOption(string arg) => arg.ToLowerInvariant() is
        "--ai" or "--experimental-ai" or "--cosmic" or "--shlabs" or "--silence" or "--dynamic-range"
        or "--true-peak" or "--lufs" or "--bpm" or "--thorough" or "--fast" or "--no-clipping"
        or "--no-mqa" or "--hdcd" or "--no-hdcd" or "--8d" or "--no-8d" or "--resolution" or "--no-resolution" or "--no-silence" or "--no-fake-stereo" or "--no-dynamic-range"
        or "--no-true-peak" or "--no-lufs" or "--no-bpm" or "--no-ai" or "--always-full"
        or "--flag-hi-res-upsample" or "--no-flag-hi-res-upsample"
        or "--cutoff-allow" or "--no-cutoff-allow" or "--integrity" or "--no-integrity"
        or "--defects" or "--no-defects" or "--defect-sensitivity";

    static bool ConfigFlagApplies(string arg, string command)
    {
        if (arg.Equals("--allow-playlist-network", StringComparison.OrdinalIgnoreCase)) return false;
        if (IsGlobalSwitch(arg)) return true;
        string option = arg.ToLowerInvariant();
        if (command is "analyze" or "scan" or "export")
            return IsAnalysisOption(option) && (command != "export" || option is not ("--cosmic" or "--shlabs"))
                || option is "--threads" or "--cpu" or "--memory"
                or "--status" or "--recursive" or "-r" or "--no-recursive" or "--rip-log" or "--riplog" or "--strict"
                or "--sort" or "--filter" or "--columns" or "--fail-on"
                || command != "export" && (option is "--json" or "--jsonl" or "--verbose" or "-v");
        if (command == "info") return IsAnalysisOption(option);
        if (option is "--recursive" or "-r" or "--no-recursive")
            return command is "spectrogram" or "spectro" or "rename" or "duplicates" or "dupes" or "dupe" or "mdct-scan";
        return command switch
        {
            "spectrogram" or "spectro" => option is "--width" or "--height" or "--linear" or "--difference"
                or "--channel" or "--window" or "--colormap" or "--floor" or "--ceiling" or "--hifi" or "--raw"
                or "--layout" or "--name" or "--threads" or "--cpu" or "--memory" or "--strict",
            "rename" => option is "--style" or "--folder-mode" or "--pattern" or "--folder-pattern"
                or "--conflict" or "--no-track-numbers" or "--rename-clean" or "--include-review"
                or "--name-case" or "--spaces" or "--strip-featuring" or "--track-padding" or "--find" or "--replace",
            "duplicates" or "dupes" or "dupe" => option == "--by",
            "mdct-scan" => option == "--hole-factor",
            _ => false
        };
    }

    static int FindCommandIndex(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--cpu", StringComparison.OrdinalIgnoreCase)
                || args[i].Equals("--memory", StringComparison.OrdinalIgnoreCase)) { i++; continue; }
            if (!IsGlobalSwitch(args[i])) return i;
            if (OptionTakesValue(args[i])) i++;
        }
        return -1;
    }
}
