using System.Text.RegularExpressions;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    const string StartupName = "AudioAuditor";

    internal static readonly MenuEntry[] HomeEntries =
    [
        new("pick", "Scan", "Choose music to scan", Direct: true, Label: "Scan files or folders"),
        new("@report", "Results", "Open saved analysis without rescanning", Label: "Open report"),
        new("browse", "Results", "Explore current results", Direct: true, Label: "Browse results"),
        new("recent", "Navigation", "Reopen, repeat or recover previous work", Direct: true, Label: "Recent work"),
        new("settings", "Preferences", "Change everyday preferences", Direct: true, Label: "Settings"),
        new("@help", "Help", "Guides, command options and what's new", Label: "Help"),
        new("@more", "Tools", "Explore the complete command catalog", Label: "More tools"),
        new("@prompt", "Navigation", "Type commands directly", Label: "Command prompt"),
        new("exit", "Navigation", "Close AudioAuditor", Label: "Exit")
    ];
    static readonly int HomeLabelWidth = HomeEntries.Max(entry => entry.Label!.Length);

    internal static MenuEntry[] MenuChoices(string query, bool allTools) =>
        allTools || !string.IsNullOrWhiteSpace(query) ? FindMenuEntries(query) : HomeEntries;

    internal static string[] StartupHeader(int width, int height, bool showBanner, string version, bool color,
        bool trueColor)
    {
        int columns = Math.Max(0, width - 1);
        int rows = Math.Max(1, height - 4);
        string versionLabel = "v" + version;
        if (showBanner)
        {
            const int gap = 3;
            const string reset = "\x1b[0m";
            string Escape(Rgb rgb) => trueColor ? rgb.Escape : $"\x1b[{AnsiColor(NearestConsoleColor(rgb))}m";
            string logoInk = color ? Escape(_theme.Banner) : "";
            string titleInk = color ? Escape(RoleFor(_theme, ConsoleColor.Cyan)) : "";
            string PaintLogo(string line) => color
                ? logoInk + Regex.Replace(line, @"[|+]+", mark => reset + mark.Value + logoInk) + reset
                : line;
            string PaintTitle(string line) => color ? titleInk + line + reset : line;
            string Indent(int blockWidth) => new(' ', (columns - blockWidth) / 2);
            var logos = StartupArtwork.Logos.Select(art => (Art: art, Width: art.Max(line => line.Length)));

            foreach (var title in new[] { StartupArtwork.Wordmark, [StartupName] })
            {
                int textWidth = Math.Max(title.Max(line => line.Length), versionLabel.Length);
                string[] text = [..title.Select(PaintTitle), versionLabel];
                foreach (var (art, logoWidth) in logos)
                {
                    int blockWidth = logoWidth + gap + textWidth;
                    if (blockWidth <= columns && art.Length <= rows)
                    {
                        string indent = Indent(blockWidth);
                        string[] lines = art.Select(line => indent + PaintLogo(line)).ToArray();
                        int titleTop = (art.Length - text.Length) / 2;
                        for (int i = 0; i < text.Length; i++)
                            lines[titleTop + i] = TerminalFrame.Pad(lines[titleTop + i], indent.Length + logoWidth + gap) + text[i];
                        return lines;
                    }

                    if (Math.Max(logoWidth, textWidth) > columns || art.Length + 1 + text.Length > rows) continue;

                    string logoIndent = Indent(logoWidth);
                    string titleIndent = Indent(textWidth);
                    return [..art.Select(line => logoIndent + PaintLogo(line)), "",
                        ..text.Take(title.Length).Select(line => titleIndent + line),
                        Indent(versionLabel.Length) + versionLabel];
                }
            }
        }

        string caption = "CLI " + versionLabel;
        string heading = StartupName + " " + caption;
        if (heading.Length <= columns) return [heading];
        if (rows >= 2 && columns >= StartupName.Length) return [StartupName, FitStartupLabel(caption, columns)];
        return [FitStartupLabel(heading, columns)];
    }

    static string FitStartupLabel(string text, int columns) => text.Length <= columns ? text
        : columns > 1 ? text[..(columns - 1)] + "." : text[..columns];

    static void WriteInteractiveWelcome(bool live)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            Console.WriteLine($"{StartupName} CLI v{GetVersion()}");
            Console.WriteLine("Type 'help' for commands or 'exit' to quit.\n");
            return;
        }

        var (width, height) = WindowSize();
        bool color = live && !_theme.Monochrome && AnsiSupported();
        string[] header = StartupHeader(width, height, !_noBanner, GetVersion(), color, color && UseTrueColor());
        foreach (string line in header) Console.WriteLine(line);
        if (height < header.Length + 4) return;

        string? notice = live ? PrepareCliStartupNotice() : null;
        Console.WriteLine(notice ?? (live ? "Type 'help' for commands or 'menu' for actions." : "Type 'help' for commands or 'exit' to quit."));
        Console.WriteLine();
        if (notice == null) return;
        try { MarkCliGuidanceSeen(CliGuidancePath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine("Could not save guide state; this notice may appear next time.");
        }
    }

    internal static bool SubmitMenuCommand(string? command) => command?.Trim() == "exit"
        || command?.StartsWith("report ", StringComparison.Ordinal) == true && SplitInteractiveInput(command).Length > 1;

    static void RunHelpMenu()
    {
        int selected = 0;
        while (true)
        {
            selected = Choose("Help", ["User Guide", "What's new", "Command help"], initial: selected);
            if (selected < 0) return;
            if (selected == 0) RunUserGuide([]);
            else if (selected == 1) RunWhatsNew([]);
            else DispatchMenu("help");
        }
    }

    static string? PickReportCommand()
    {
        using var screen = new NavigationScreen();
        DrawScreen([" Open report", " Enter a report path; Tab completes paths. Esc cancels.", ""], WindowSize().Width - 1);
        var editor = new LineEditor(null, []) { EscapeCancels = true };
        string? path = editor.ReadLine("Report: ", 8, live: true, pathsOnly: true)?.Trim().Trim('"');
        return string.IsNullOrWhiteSpace(path) ? null : "report " + QuoteInteractiveArgument(path);
    }
}
