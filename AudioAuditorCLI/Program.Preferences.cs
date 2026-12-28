using System.Globalization;
using System.Text.Json;

namespace AudioQualityChecker.CLI;

partial class Program
{
    static bool _settingsPreview;
    internal static Rgb? ParsePreferenceColor(string? value)
    {
        if (value == null) return null;
        if (value.Length != 7 || value[0] != '#' || !int.TryParse(value.AsSpan(1), NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out int rgb)) throw new InvalidDataException("Use a color in #RRGGBB format.");
        return Rgb.Hex(rgb);
    }

    static void ValidateExtendedPreferences(UiPreferences ui)
    {
        if (ui.Listing is not { Valid: true })
            throw new InvalidDataException("Invalid result display, wrapping mode or adaptive limits.");
        foreach (string? color in new[] { ui.Accent, ui.Success, ui.Warning, ui.Error }) _ = ParsePreferenceColor(color);
        if (ui.Spacing is not ("compact" or "comfortable") || ui.Symbols is not ("ascii" or "unicode")
            || ui.Progress is not ("minimal" or "normal" or "detailed")
            || ui.ScanProfile != null && !ValidProfileName(ui.ScanProfile) || ui.View != null && !ValidProfileName(ui.View))
            throw new InvalidDataException("The CLI preferences contain unsupported appearance or profile values.");
    }

    static CliTheme CustomizedTheme(CliTheme theme) => theme with
    {
        Accent = ParsePreferenceColor(_ui.Accent) ?? theme.Accent,
        Ok = ParsePreferenceColor(_ui.Success) ?? theme.Ok,
        Warn = ParsePreferenceColor(_ui.Warning) ?? theme.Warn,
        Bad = ParsePreferenceColor(_ui.Error) ?? theme.Bad
    };

    internal static string UiSymbols(string text, bool ascii) => !ascii ? text : text
        .Replace("↑↓", "Up/Down").Replace("←→", "Left/Right").Replace("✓", "+").Replace("✗", "x")
        .Replace("✦", "*").Replace("✧", "*").Replace("★", "*").Replace("●", "*").Replace("○", "o").Replace("✕", "x").Replace("⚠", "!").Replace("↳", ">")
        .Replace("▏", "|").Replace("▸", ">").Replace("▾", "v").Replace("▶", ">").Replace("▼", "v")
        .Replace("▎", "|").Replace("▍", "|").Replace("▌", "|").Replace("▋", "|").Replace("▊", "|").Replace("▉", "|")
        .Replace("↑", "Up").Replace("↓", "Down").Replace("←", "Left").Replace("→", "Right")
        .Replace("─", "-").Replace("═", "=").Replace("━", "=").Replace("│", "|").Replace("┌", "+").Replace("┐", "+")
        .Replace("└", "+").Replace("┘", "+").Replace("█", "#").Replace("░", "-").Replace("▒", "-")
        .Replace("…", "...").Replace("—", "-").Replace("–", "-").Replace("·", "|");

    internal static bool AsciiSymbols => _ui.Symbols == "ascii";
    internal static string Symbols(string text) => UiSymbols(text, AsciiSymbols);

    static IEnumerable<string> SettingsPreviewLines()
    {
        yield return Paint(ConsoleColor.Cyan, " Preview: ") + Paint(ConsoleColor.Green, "✓ real ")
            + Paint(ConsoleColor.Yellow, "! review ") + Paint(ConsoleColor.Red, "✗ error");
        yield return " Results: " + _ui.Sort + (_ui.Descending ? " descending" : " ascending")
            + (_ui.GroupFolders ? " · grouped" : " · flat") + " · " + string.Join(", ", _ui.Columns ?? DefaultTableColumns);
        yield return " Progress: " + (_ui.Progress == "minimal" ? "5/10 50%" : _ui.Progress == "normal"
            ? "[#####-----] 5/10 50% · 2 files/s" : "[#####-----] 5/10 50% · 2 files/s · decoding track.flac");
        yield return " Command: " + (_ui.Highlighting ? Paint(ConsoleColor.Cyan, "scan") + " Music " + Paint(ConsoleColor.Yellow, "--fast") : "scan Music --fast")
            + (_ui.Suggestions ? Paint(ConsoleColor.DarkGray, " --no-ai") : "");
        if (_ui.Spacing == "comfortable") yield return "";
    }

    static UiPreferences EditMorePreferences(UiPreferences draft, string category)
    {
        string? Pick(string title, string[] choices) { int i = Choose(title, choices); return i < 0 ? null : choices[i]; }
        if (category == "Appearance")
        {
            int option = Choose("Appearance — fonts and transparency are configured in your terminal", ["Accent color", "Success color", "Warning color", "Error color", "Spacing: " + draft.Spacing, "Symbols: " + draft.Symbols]);
            if (option is >= 0 and <= 3)
            {
                string? color = ReadScreenInput("Custom color", "#RRGGBB, or leave empty to use the theme color");
                if (color == null) return draft;
                color = color.Trim(); if (color.Length == 0) color = null;
                try { _ = ParsePreferenceColor(color); }
                catch (InvalidDataException e) { ShowText("Invalid color", e.Message); return draft; }
                return option switch { 0 => draft with { Accent = color }, 1 => draft with { Success = color },
                    2 => draft with { Warning = color }, _ => draft with { Error = color } };
            }
            if (option == 4 && Pick("Spacing", ["compact", "comfortable"]) is { } spacing) return draft with { Spacing = spacing };
            if (option == 5 && Pick("Symbols", ["unicode", "ascii"]) is { } symbols) return draft with { Symbols = symbols };
        }
        if (category == "Interaction")
        {
            int option = Choose("Interaction", ["Suggestions: " + OnOff(draft.Suggestions), "Syntax highlighting: " + OnOff(draft.Highlighting)]);
            if (option == 0) return draft with { Suggestions = !draft.Suggestions };
            if (option == 1) return draft with { Highlighting = !draft.Highlighting };
        }
        if (category == "Progress" && Pick("Progress detail", ["minimal", "normal", "detailed"]) is { } detail)
            return draft with { Progress = detail };
        if (category is "profile" or "view")
        {
            var names = new[] { "None (use regular defaults)" }.Concat(category == "profile"
                ? new[] { "standard", "thorough" }.Concat(ReadNamedStore<ScanProfile>(ProfilePath).Keys)
                : ReadNamedStore<ResultView>(ViewPath).Keys).ToArray();
            int option = Choose("Default " + category, names);
            if (option >= 0)
            {
                string? name = option == 0 ? null : names[option];
                if (category == "profile") return draft with { ScanProfile = name };
                if (name != null) draft = ApplyResultView(draft, ReadNamedStore<ResultView>(ViewPath)[name]);
                return draft with { View = name };
            }
        }
        return draft;
    }

    static void SaveSettingsAndKeys(EverydaySettings draft)
    {
        string[] paths = [_configPath, UiPath, KeyBindings.FilePath];
        var before = paths.Select(p => File.Exists(p) ? File.ReadAllText(p) : null).ToArray();
        try
        {
            SaveEverydaySettings(_configPath, UiPath, EverydayLines(draft), draft.Ui);
            if (KeyBindings.PersistDraft() is { } error) throw new IOException(error);
        }
        catch
        {
            for (int i = 0; i < paths.Length; i++)
                if (before[i] is { } text) AtomicWriteText(paths[i], text); else if (File.Exists(paths[i])) File.Delete(paths[i]);
            throw;
        }
    }
}
