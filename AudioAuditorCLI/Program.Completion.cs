using System.Text;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    // ═══════════════════════════════════════════
    //  Shell completion scripts
    // ═══════════════════════════════════════════

    const string AnalysisToggleOptions =
        "--8d --ai --always-full --bpm --cosmic --cutoff-allow --defect-sensitivity --defects --dynamic-range --experimental-ai --fast --flag-hi-res-upsample --hdcd "
        + "--lufs --no-ai --no-bpm --no-clipping --no-cutoff-allow --no-defects --no-dynamic-range --no-fake-stereo --no-flag-hi-res-upsample --no-lufs --no-mqa "
        + "--no-resolution --no-silence --no-true-peak --openai --resemble --silence --thorough --true-peak";

    const string GlobalOptions =
        "--help --version --no-config --defaults --no-update-check --no-color --no-fun --no-tips --tips --no-animation --animation --no-banner --banner --no-autoscroll --theme --no-advisories --no-auto-update --allow-playlist-network --offline --cache --no-cache";

    /// <summary>
    /// Every command with its subcommands and options: the single source for the completion
    /// scripts. A test compares each command's options against its --help text, so a new option
    /// added to a help screen without being added here fails the build's tests.
    /// </summary>
    static readonly (string Command, string Subcommands, string Options)[] CompletionTable =
    {
        ("profile", "list show save use delete", AnalysisToggleOptions.Replace(" --cosmic", "").Replace(" --openai --resemble", "") + " --cpu --memory --threads --no-recursive --recursive --rip-log --truehd-track --truehd-presentation --profile"),
        ("view", "list show save use delete", "--view"),
        ("recent", "list rerun", "--cosmic --openai --resemble"),
        ("user-guide", string.Join(' ', UserGuideCatalog.Topics.Select(topic => topic.Id)), "--list --search --all"),
        ("whats-new", "", ""),
        ("cache", "status on off clear", "--yes"),
        ("guide", "export convert rename", AnalysisToggleOptions.Replace(" --cosmic", "").Replace(" --openai --resemble", "")
            + " --profile --view --cpu --memory --threads --format --from-report --output --columns --sort --filter --status --strict --fail-on --rip-log"
            + " --bitrate --quality --overwrite --no-metadata --decode-hdcd --delete-original --dry-run --yes --recursive --no-recursive"
            + " --style --pattern --folder-mode --folder-pattern --conflict --no-track-numbers --rename-clean --name-case --spaces --strip-featuring --track-padding --find --replace --include-review"),
        ("results", "", "--view --sort --columns --browse --verbose --display --wrap --no-truncate"),
        ("browse", "", "--view"),
        ("scan", "", AnalysisToggleOptions + " --checkpoint --cpu --eta --integrity --json --jsonl --memory --no-eta --no-integrity --no-recursive "
            + "--recursive --resume --rip-log --status --strict --threads --truehd-presentation --truehd-track --verbose --changed --no-tips --no-fun --no-config --defaults --no-update-check "
            + "--sort --filter --columns --fail-on --profile --view --display --wrap --no-truncate"),
        ("export", "", AnalysisToggleOptions.Replace(" --cosmic", "").Replace(" --openai --resemble", "") + " --cpu --format --from-report --memory --no-recursive --output --recursive --rip-log --status --strict --threads --sort --filter --columns --fail-on --profile --view"),
        ("report", "diff", "--allow-report-network --format --from-report --json --output --status --strict --sort --filter --columns --fail-on --view"),
        ("stats", "", "--from --json --overwrite --png --to"),
        ("files", "copy move playlist", "--dry-run --json --no-recursive --output --overwrite --yes"),
        ("compare", "", "--difference --exact --height --json --linear --output --spectrogram --width"),
        ("lookup", "", "--custom-url --json --region --region-aware --service"),
        ("favorites", "list add remove up down", "--json"),
        ("sheetmusic", "", "--json"),
        ("metadata", "show set enrich remove-cover save-cover strip backups restore clean import copy transfer write-analysis batch",
            "--acoustid --album --album-artist --all --api-key --artist --backup --bpm --comment --composer --conductor --copyright --cover "
            + "--deezer --disc --disc-count --discogs-token --dry-run --fanarttv-key --genre --grouping --include-uncertain --input --lyrics --match --newest "
            + "--no-recursive --spotify-id --spotify-secret --streaming-link --theaudiodb --title --track --track-count --year --yes --youtube-key"),
        ("info", "", AnalysisToggleOptions),
        ("spectrogram", "", "--allow-report-network --ceiling --channel --colormap --cpu --cue-tracks --cutoff --difference --dry-run --end "
            + "--end-seconds --floor --from-report --height --hifi --layout --limit --linear --memory --name --no-recursive --output --overwrite "
            + "--random --raw --recursive --scanned --seed --show --start --duration --status --strict --threads --unscanned --width --window"),
        ("rename", "", "--conflict --dry-run --find --folder-mode --folder-pattern --include-review --name-case --no-recursive --no-track-numbers "
            + "--pattern --rename-clean --replace --spaces --strip-featuring --style --track-padding --yes"),
        ("convert", "", "--bitrate --decode-hdcd --delete-original --dry-run --format --json --no-metadata --no-recursive --output --overwrite --quality --threads --yes"),
        ("replaygain", "", "--album-gain --dry-run --json --no-backup --no-recursive --threads --yes"),
        ("duplicates", "", "--by --json --no-recursive"),
        ("baseline", "save check accept forget", "--json --no-recursive"),
        ("identify", "", "--api-key --apply"),
        ("checklog", "", "--json"),
        ("ai-capabilities", "", ""),
        ("credits", "", "--license --list-notices"),
        ("path", "add remove status", ""),
        ("selfcheck", "", ""),
        ("mdct-scan", "", "--hole-factor --no-recursive"),
        ("truehd", "tracks verify", "--truehd-presentation --truehd-track"),
        ("ffmpeg", "status install remove", ""),
        // No --cosmic/--openai/--resemble: watch never uploads.
        ("watch", "", AnalysisToggleOptions.Replace(" --cosmic", "").Replace(" --openai --resemble", "") + " --no-recursive --recursive --threads"),
        ("completion", "powershell bash zsh", ""),
        ("updates", "status auto advisories", ""),
        ("update", "", "--yes"),
        ("keys", "list set reset", "--force --json"),
        ("menu", "", ""),
        ("settings", "", ""),
        ("pick", "", ""),
    };

    static readonly string[] CompletionCommandNames = { "audioauditor", "AudioAuditorCLI" };

    // ── Prompt support: what the interactive line editor colours and completes ──

    static readonly Dictionary<string, string> CommandAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["analyze"] = "scan", ["spectro"] = "spectrogram", ["dupes"] = "duplicates", ["dupe"] = "duplicates",
        ["id"] = "identify", ["riplog"] = "checklog", ["ai-caps"] = "ai-capabilities", ["capabilities"] = "ai-capabilities",
        ["meta"] = "metadata", ["tags"] = "metadata",
    };

    static readonly HashSet<string> InteractiveAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "find", "/", "quit", "q", "?", "dir", "cls", "update",
    };

    static bool IsKnownCommand(string word) =>
        InteractiveCommands.Contains(word, StringComparer.OrdinalIgnoreCase)
        || CommandAliases.ContainsKey(word) || InteractiveAliases.Contains(word);

    static string CanonicalCommand(string word) =>
        CommandAliases.TryGetValue(word, out var real) ? real : word.ToLowerInvariant();

    /// <summary>Flags a command accepts plus the global ones; null for commands without an option table.</summary>
    static IReadOnlyCollection<string>? OptionsForCommand(string word)
    {
        string name = CanonicalCommand(word);
        foreach (var (command, _, options) in CompletionTable)
            if (command == name)
                return options.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Concat(GlobalOptions.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    .Distinct(StringComparer.Ordinal).ToList();
        return null;
    }

    static readonly Dictionary<string, Dictionary<string, string>> _flagHelp = new(StringComparer.Ordinal);

    /// <summary>
    /// What a flag does, from the command's own help screen (lines like <c>  --threads &lt;n&gt;   Max parallel threads</c>).
    /// The help text is captured once per command, the first time it is needed.
    /// </summary>
    static string? FlagDescription(string word, string flag)
    {
        string name = CanonicalCommand(word);
        if (!_flagHelp.TryGetValue(name, out var map))
        {
            _flagHelp[name] = map = ParseFlagHelp(CaptureHelp(name));
            if (map.Count == 0 || GlobalOptions.Contains(flag))
                foreach (var (k, v) in ParseFlagHelp(CaptureHelp(null))) map.TryAdd(k, v);
        }
        return map.TryGetValue(flag, out var text) ? text : null;
    }

    static string CaptureHelp(string? command)
    {
        var previous = Console.Out;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            if (command == null) PrintHelp();
            else if (CompletionTable.Any(c => c.Command == command))
                RunCommandAsync(new[] { command, "--help" }).GetAwaiter().GetResult();
        }
        catch (Exception) { /* a help screen that fails just gives no descriptions */ }
        finally { Console.SetOut(previous); }
        return output.ToString();
    }

    internal static Dictionary<string, string> ParseFlagHelp(string help)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string raw in help.Split('\n'))
        {
            string line = System.Text.RegularExpressions.Regex.Replace(raw.TrimEnd('\r'), @"\x1b\[[0-9;]*[A-Za-z]", "");
            var m = System.Text.RegularExpressions.Regex.Match(line, @"^\s+(?:-[A-Za-z],\s*)?(--[a-z0-9][a-z0-9-]*)(.*)$");
            if (!m.Success) continue;
            string rest = m.Groups[2].Value;
            int gap = rest.IndexOf("  ", StringComparison.Ordinal);
            if (gap < 0) continue;
            string description = rest[gap..].Trim();
            if (description.Length > 0) map.TryAdd(m.Groups[1].Value, description);
        }
        return map;
    }

    /// <summary>Colours for the prompt's words, from the current theme; nothing under --no-color or the mono theme.</summary>
    static string PromptColor(TokenKind kind) => kind switch
    {
        TokenKind.Command => ColorEscape(ConsoleColor.Cyan),
        TokenKind.UnknownCommand => ColorEscape(ConsoleColor.Red),
        TokenKind.Flag => ColorEscape(ConsoleColor.Blue),
        TokenKind.UnknownFlag => ColorEscape(ConsoleColor.Yellow),
        TokenKind.MissingPath => ColorEscape(ConsoleColor.Red) is { Length: > 0 } red ? red + "\x1b[4m" : "",
        TokenKind.Ghost or TokenKind.Label => ColorEscape(ConsoleColor.DarkGray),
        _ => "",
    };

    static void ConfigureLineEditor(LineEditor editor)
    {
        editor.IsCommand = IsKnownCommand;
        editor.OptionsFor = OptionsForCommand;
        editor.FlagHelp = FlagDescription;
        editor.Colorize = kind => _ui.Highlighting ? PromptColor(kind) : "";
        editor.Suggestions = _ui.Suggestions;
        editor.Help = () => ShowContextHelp(KeyBindings.Prompt, "Enter: run the command\nTab: complete commands, flags and paths");
    }

    static int RunCompletion(string[] args)
    {
        string shell = args.Length == 1 ? args[0].ToLowerInvariant() : "";
        string? script = shell switch
        {
            "powershell" or "pwsh" => PowerShellCompletion(),
            "bash" => BashCompletion(),
            "zsh" => ZshCompletion(),
            _ => null
        };
        if (script == null)
        {
            Console.WriteLine("""
USAGE: audioauditor completion powershell|bash|zsh
Print a script that adds Tab completion of commands and options to your shell.

  PowerShell:  audioauditor completion powershell | Out-String | Invoke-Expression
               (add that line to $PROFILE to keep it)
  bash:        source <(audioauditor completion bash)      (add to ~/.bashrc)
  zsh:         source <(audioauditor completion zsh)       (add to ~/.zshrc)
""");
            return args.Length == 0 || args.Contains("--help") ? 0 : 1;
        }
        Console.Out.Write(script);
        return 0;
    }

    static IEnumerable<string> Words(string list) => list.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    static string CommandWords() => string.Join(' ', CompletionTable.Select(c => c.Command));

    static string PowerShellCompletion()
    {
        static string Array(string list) => "@(" + string.Join(",", Words(list).Select(w => "'" + w + "'")) + ")";
        var sb = new StringBuilder();
        sb.AppendLine("Register-ArgumentCompleter -Native -CommandName " + string.Join(",", CompletionCommandNames
            .SelectMany(n => new[] { n, n + ".exe" }).Select(n => "'" + n + "'")) + " -ScriptBlock {");
        sb.AppendLine("    param($wordToComplete, $commandAst, $cursorPosition)");
        sb.AppendLine("    $options = @{");
        foreach (var c in CompletionTable) sb.AppendLine($"        '{c.Command}' = {Array(c.Options)}");
        sb.AppendLine("    }");
        sb.AppendLine("    $subcommands = @{");
        foreach (var c in CompletionTable.Where(c => c.Subcommands.Length > 0)) sb.AppendLine($"        '{c.Command}' = {Array(c.Subcommands)}");
        sb.AppendLine("    }");
        sb.AppendLine($"    $commands = {Array(CommandWords())}");
        sb.AppendLine($"    $global = {Array(GlobalOptions)}");
        sb.AppendLine("""
    $words = @($commandAst.CommandElements | Select-Object -Skip 1 | ForEach-Object { $_.ToString() })
    if ($wordToComplete) { $words = @($words | Select-Object -SkipLast 1) }
    $command = $null; $positional = 0
    foreach ($w in $words) {
        if ($w.StartsWith('-')) { continue }
        if ($null -eq $command) { $command = $w.ToLowerInvariant() } else { $positional++ }
    }
    if ($command -eq 'analyze') { $command = 'scan' }
    $candidates = @()
    if ($null -eq $command) {
        $candidates = if ($wordToComplete.StartsWith('-')) { $global } else { $commands }
    } elseif ($wordToComplete.StartsWith('-')) {
        $candidates = @($options[$command]) + $global
    } elseif ($positional -eq 0 -and $subcommands.ContainsKey($command)) {
        $candidates = $subcommands[$command]
    }
    # Nothing returned: PowerShell falls back to completing file and folder paths.
    $candidates | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
        [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)
    }
}
""");
        return sb.ToString();
    }

    static string ShellCase(string indent, Func<(string Command, string Subcommands, string Options), string> pick, bool withAnalyze)
    {
        var sb = new StringBuilder();
        foreach (var c in CompletionTable)
        {
            string words = pick(c);
            if (words.Length == 0) continue;
            string pattern = withAnalyze && c.Command == "scan" ? "scan|analyze" : c.Command;
            sb.Append(indent).Append(pattern).Append(") list=\"").Append(words).AppendLine("\" ;;");
        }
        return sb.ToString();
    }

    static string BashCompletion()
    {
        return $$"""
_audioauditor() {
    local cur="${COMP_WORDS[COMP_CWORD]}" cmd="" positional=0 list="" i w
    for (( i = 1; i < COMP_CWORD; i++ )); do
        w="${COMP_WORDS[i]}"
        [[ $w == -* ]] && continue
        if [[ -z $cmd ]]; then cmd="$w"; else (( positional++ )); fi
    done
    if [[ -z $cmd ]]; then
        if [[ $cur == -* ]]; then list="{{GlobalOptions}}"; else list="{{CommandWords()}}"; fi
    elif [[ $cur == -* ]]; then
        case "$cmd" in
{{ShellCase("            ", c => c.Options, true)}}        esac
        list="$list {{GlobalOptions}}"
    elif (( positional == 0 )); then
        case "$cmd" in
{{ShellCase("            ", c => c.Subcommands, false)}}        esac
    fi
    # An empty reply falls back to file and folder names (complete -o default).
    [[ -n $list ]] && COMPREPLY=( $(compgen -W "$list" -- "$cur") )
    return 0
}
complete -o default -F _audioauditor {{string.Join(' ', CompletionCommandNames)}}

""";
    }

    static string ZshCompletion()
    {
        return $$"""
#compdef {{string.Join(' ', CompletionCommandNames)}}
_audioauditor() {
    local cmd="" positional=0 list="" w
    for w in "${(@)words[2,CURRENT-1]}"; do
        [[ $w == -* ]] && continue
        if [[ -z $cmd ]]; then cmd="$w"; else (( positional++ )); fi
    done
    if [[ -z $cmd ]]; then
        if [[ $PREFIX == -* ]]; then list="{{GlobalOptions}}"; else list="{{CommandWords()}}"; fi
    elif [[ $PREFIX == -* ]]; then
        case "$cmd" in
{{ShellCase("            ", c => c.Options, true)}}        esac
        list="$list {{GlobalOptions}}"
    elif (( positional == 0 )); then
        case "$cmd" in
{{ShellCase("            ", c => c.Subcommands, false)}}        esac
    fi
    if [[ -n $list ]]; then compadd -- ${=list}; else _files; fi
}
if (( ! $+functions[compdef] )); then autoload -Uz compinit && compinit; fi
compdef _audioauditor {{string.Join(' ', CompletionCommandNames)}}

""";
    }
}
