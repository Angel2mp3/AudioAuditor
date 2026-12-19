using System.Text.Json;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    internal const int CliGuidanceRevision = 1;
    internal sealed record CliGuidance(int RevisionSeen = 0);
    static string CliGuidancePath => AppPaths.AppDataPath("cli-guidance.json");

    internal static int ReadCliGuidanceRevision(string path)
    {
        try { return File.Exists(path) ? Math.Max(0, JsonSerializer.Deserialize<CliGuidance>(File.ReadAllText(path))?.RevisionSeen ?? 0) : 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return 0; }
    }

    internal static string? CliStartupNotice(int seen, bool established) => seen >= CliGuidanceRevision ? null
        : established ? "Type 'menu' for actions or 'whats-new' for CLI changes."
        : "Welcome! Type 'help' for commands or 'menu' for actions.";

    static string? PrepareCliStartupNotice() => CliStartupNotice(ReadCliGuidanceRevision(CliGuidancePath),
        new[] { "cli-config.txt", "cli-ui.json", "cli-history.txt", "cli-work.json" }.Any(name => File.Exists(AppPaths.AppDataPath(name))));

    internal static void MarkCliGuidanceSeen(string path)
    {
        if (ReadCliGuidanceRevision(path) < CliGuidanceRevision)
            AtomicWriteText(path, JsonSerializer.Serialize(new CliGuidance(CliGuidanceRevision)));
    }

    static int RunWhatsNew(string[] args)
    {
        if (args is ["--help"] or ["-h"])
        {
            WriteWrapped(Console.Out, "USAGE: audioauditor whats-new\nRead what changed in the CLI and where to find familiar actions. Works offline.");
            return 0;
        }
        if (args.Length != 0) return Error("Use whats-new without arguments, or whats-new --help.");
        const string text = """
What's new in the CLI

Command prompt and tools
Opening AudioAuditor without a command starts at the prompt. Press F2 or type menu
to open everyday actions, including Scan files or folders, Open report, Browse
results, Recent work and Settings. More tools holds the complete command catalog.
Type in either menu to search commands and aliases. Press Esc to go back.

Your commands still work
Scan music: Scan files or folders, or scan <path> (analyze remains an alias).
Open saved results: Open report, or report <file>.
Explore current results: Browse results, or browse, search and results.
Recover or repeat work: Recent work, or recent.
Change defaults: Settings, or settings. config still opens Settings;
config advanced edits the raw CLI configuration.
Scan profiles and result layouts: More tools > profile or view.
Conversion, metadata, renaming and other tools: More tools, or their existing commands.
Read about checks and verdicts: Help > User Guide, or user-guide.
Find command options: Help > Command help, or <command> --help.
No existing command has been removed or renamed by these menu changes.

New tools
spectrogram --show draws the image in the terminal: Kitty, iTerm2 and Sixel terminals
(Windows Terminal 1.22 and later) get the full image, others a colour block preview.
Without --output nothing is kept on disk.
spectrogram --start <sec> --duration <sec> renders part of a track.
rename --style status-bitrate, status-both or fake-bitrate adds the scan verdict and
bitrate to file names, like Quick Rename in the desktop app.
stats --png <file> saves your Wrapped summary as an image card.

Control scan caching
CLI caching defaults to on and has its own preference, separate from the GUI.
Settings > Remember previous scan results supports Apply for session or Save as default.
cache on / cache off saves the CLI default. cache status shows the effective setting.
--cache / --no-cache overrides it for one command, without changing the next command.
Off skips scan-cache reads and writes, leaving existing cached results intact.
Reports, explicit checkpoints and scan recovery remain separate and can still save results.
--changed and cache-based --scanned / --unscanned filters need caching; use --cache.

Both interfaces still use the same scan-cache file. cache clear asks before clearing
those shared results; unattended clearing requires cache clear --yes. Saved reports
and checkpoints are kept. An open GUI may still hold results in memory.

Upgrade notices
The startup notice appears once when this CLI guide changes, independently of the
application version. Run whats-new any time to read this guide again. It works offline
and does not change which guidance the GUI has shown.
""";
        if (CanUseLiveTerminal()) ShowText("What's new", text, wrap: true);
        else Console.WriteLine(text);
        return 0;
    }
}
