namespace AudioQualityChecker.CLI;

partial class Program
{
    internal readonly record struct Rgb(byte R, byte G, byte B)
    {
        public static Rgb Hex(int rgb) => new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        public string Escape => $"\x1B[38;2;{R};{G};{B}m";
    }

    /// <summary>Colour roles the CLI draws with. Banner is the startup ASCII art.</summary>
    internal sealed record CliTheme(string Name, string Description, Rgb Banner, Rgb Accent, Rgb Prompt, Rgb Ok,
        Rgb Warn, Rgb Bad, Rgb Dim, Rgb Info, Rgb Text, bool Monochrome = false);

    internal static readonly CliTheme[] Themes =
    {
        new("default", "Indigo banner, classic status colours", Rgb.Hex(0x4F50C6), Rgb.Hex(0x3DC5D6), Rgb.Hex(0x4EC470),
            Rgb.Hex(0x4EC470), Rgb.Hex(0xE5C04A), Rgb.Hex(0xE5534B), Rgb.Hex(0x7D8590), Rgb.Hex(0x6C9BEA), Rgb.Hex(0xC9D1D9)),
        new("midnight", "Deep blues and violets", Rgb.Hex(0x7C83FF), Rgb.Hex(0x8AB4FF), Rgb.Hex(0xB59CFF),
            Rgb.Hex(0x6FDDA8), Rgb.Hex(0xF2C879), Rgb.Hex(0xFF7A90), Rgb.Hex(0x6B7394), Rgb.Hex(0x7CA7FF), Rgb.Hex(0xD4D8F0)),
        new("ocean", "Teal and sea-green", Rgb.Hex(0x1FA7A8), Rgb.Hex(0x4FD1D9), Rgb.Hex(0x5EE2B0),
            Rgb.Hex(0x5EE2B0), Rgb.Hex(0xF4D35E), Rgb.Hex(0xF2706B), Rgb.Hex(0x6E8C94), Rgb.Hex(0x6BB6FF), Rgb.Hex(0xD3E6EA)),
        new("solarized", "Solarized dark accents", Rgb.Hex(0x268BD2), Rgb.Hex(0x2AA198), Rgb.Hex(0x859900),
            Rgb.Hex(0x859900), Rgb.Hex(0xB58900), Rgb.Hex(0xDC322F), Rgb.Hex(0x657B83), Rgb.Hex(0x6C71C4), Rgb.Hex(0x93A1A1)),
        new("high-contrast", "Bright, saturated colours", Rgb.Hex(0x8C8DFF), Rgb.Hex(0x00FFFF), Rgb.Hex(0x00FF7F),
            Rgb.Hex(0x00FF00), Rgb.Hex(0xFFFF00), Rgb.Hex(0xFF3B3B), Rgb.Hex(0xA0A0A0), Rgb.Hex(0x5CA8FF), Rgb.Hex(0xFFFFFF)),
        new("mono", "No colours at all", default, default, default, default, default, default, default, default,
            default, Monochrome: true),
    };

    static CliTheme _theme = Themes[0];
    static bool _noAutoScroll;

    internal static CliTheme? FindTheme(string name) =>
        Themes.FirstOrDefault(t => t.Name.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>24-bit colour needs a terminal that is known to render it; everything else keeps the 16-colour path.</summary>
    internal static bool TrueColorSupported(Func<string, string?> env, bool windows, int windowsBuild) =>
        env("COLORTERM") is "truecolor" or "24bit"
        || env("WT_SESSION") != null
        || env("TERM_PROGRAM") is "iTerm.app" or "WezTerm" or "ghostty" or "vscode"
        || windows && windowsBuild >= 15063;

    static bool UseTrueColor() =>
        !_noColor && AnsiSupported()
        && TrueColorSupported(Environment.GetEnvironmentVariable, _windowsVirtualTerminal,
            Environment.OSVersion.Version.Build);

    /// <summary>
    /// True once this process's Windows console accepts escape sequences. A classic console window
    /// (cmd or Windows PowerShell outside Windows Terminal) prints them as literal text unless the
    /// program turns on virtual terminal processing itself, so the Windows version alone proves
    /// nothing. When it cannot be turned on, colour falls back to the console colour API.
    /// </summary>
    static bool _windowsVirtualTerminal;

    const uint EnableVirtualTerminalProcessing = 0x0004;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GetStdHandle(int handle);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetConsoleMode(IntPtr handle, out uint mode);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetConsoleMode(IntPtr handle, uint mode);

    static bool TryEnableVirtualTerminal(int stdHandle)
    {
        IntPtr handle = GetStdHandle(stdHandle);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1) || !GetConsoleMode(handle, out uint mode))
            return false; // redirected or no console
        return (mode & EnableVirtualTerminalProcessing) != 0
            || SetConsoleMode(handle, mode | EnableVirtualTerminalProcessing);
    }

    static void EnableWindowsVirtualTerminal()
    {
        if (!OperatingSystem.IsWindows()) return;
        TryEnableVirtualTerminal(-12); // STD_ERROR_HANDLE: errors are coloured too
        _windowsVirtualTerminal = TryEnableVirtualTerminal(-11); // STD_OUTPUT_HANDLE
    }

    /// <summary>Maps the legacy ConsoleColor call sites onto theme roles so none of them had to change.</summary>
    static Rgb RoleFor(CliTheme t, ConsoleColor c) => c switch
    {
        ConsoleColor.Green or ConsoleColor.DarkGreen => ParsePreferenceColor(_ui.Success) ?? t.Ok,
        ConsoleColor.Red or ConsoleColor.DarkRed => ParsePreferenceColor(_ui.Error) ?? t.Bad,
        ConsoleColor.Yellow or ConsoleColor.DarkYellow => ParsePreferenceColor(_ui.Warning) ?? t.Warn,
        ConsoleColor.Cyan or ConsoleColor.DarkCyan => ParsePreferenceColor(_ui.Accent) ?? t.Accent,
        ConsoleColor.Blue or ConsoleColor.DarkBlue => t.Info,
        ConsoleColor.Magenta or ConsoleColor.DarkMagenta => t.Prompt,
        ConsoleColor.DarkGray => t.Dim,
        _ => t.Text,
    };

    /// <summary>Opening escape for the interactive prompt; plain green on terminals without 24-bit colour.</summary>
    static string PromptStart() =>
        _noColor || _theme.Monochrome ? ""
        : UseTrueColor() ? _theme.Prompt.Escape
        : "\x1B[32m";

    /// <summary>
    /// Nearest 16-colour entry by hue. Straight RGB distance sends muted colours like indigo to grey,
    /// which would turn the banner grey on terminals without 24-bit colour.
    /// </summary>
    internal static ConsoleColor NearestConsoleColor(Rgb c)
    {
        int max = Math.Max(c.R, Math.Max(c.G, c.B)), min = Math.Min(c.R, Math.Min(c.G, c.B));
        if (max - min < 40)
        {
            return max < 48 ? ConsoleColor.Black : max < 150 ? ConsoleColor.DarkGray
                 : max < 230 ? ConsoleColor.Gray : ConsoleColor.White;
        }
        double d = max - min;
        double hue = max == c.R ? 60 * (((c.G - c.B) / d + 6) % 6)
                   : max == c.G ? 60 * ((c.B - c.R) / d + 2)
                   : 60 * ((c.R - c.G) / d + 4);
        bool bright = max >= 160;
        int slot = (int)Math.Round(hue / 60) % 6;
        return slot switch
        {
            0 => bright ? ConsoleColor.Red : ConsoleColor.DarkRed,
            1 => bright ? ConsoleColor.Yellow : ConsoleColor.DarkYellow,
            2 => bright ? ConsoleColor.Green : ConsoleColor.DarkGreen,
            3 => bright ? ConsoleColor.Cyan : ConsoleColor.DarkCyan,
            4 => bright ? ConsoleColor.Blue : ConsoleColor.DarkBlue,
            _ => bright ? ConsoleColor.Magenta : ConsoleColor.DarkMagenta,
        };
    }

    /// <summary>Applies a role colour: 24-bit where supported, nearest 16-colour otherwise, nothing under --no-color.</summary>
    static void SetRole(Func<CliTheme, Rgb> role)
    {
        if (_noColor) return;
        var rgb = role(CustomizedTheme(_theme));
        if (_theme.Monochrome) return;
        if (UseTrueColor()) Console.Write(rgb.Escape);
        else Console.ForegroundColor = NearestConsoleColor(rgb);
    }

    /// <summary>Opening escape for a colour on the current theme; "" when colour is off or the theme is mono.</summary>
    static string ColorEscape(ConsoleColor color) =>
        _noColor || _theme.Monochrome || !AnsiSupported() ? ""
        : UseTrueColor() ? RoleFor(_theme, color).Escape
        : $"\x1B[{AnsiColor(NearestConsoleColor(RoleFor(_theme, color)))}m";

    /// <summary><paramref name="text"/> wrapped in a theme colour, for screens built as one string.</summary>
    static string Paint(ConsoleColor color, string text)
    {
        string escape = ColorEscape(color);
        return escape.Length == 0 || text.Length == 0 ? text : escape + text + "\x1B[0m";
    }

    static string PaintRole(StatusRole role, string text) => role switch
    {
        StatusRole.Accent => Paint(ConsoleColor.Cyan, text),
        StatusRole.Ok => Paint(ConsoleColor.Green, text),
        StatusRole.Warn => Paint(ConsoleColor.Yellow, text),
        StatusRole.Bad => Paint(ConsoleColor.Red, text),
        StatusRole.Dim => Paint(ConsoleColor.DarkGray, text),
        StatusRole.Info => Paint(ConsoleColor.Blue, text),
        _ => text,
    };

    static void PrintThemeList()
    {
        foreach (var t in Themes)
        {
            bool active = t == _theme;
            Console.Write(active ? "  * " : "    ");
            var prev = _theme;
            _theme = t;
            SetRole(x => x.Banner);
            Console.Write($"{t.Name,-14}");
            ResetColor();
            _theme = prev;
            Console.WriteLine(t.Description);
        }
    }

    static void RunThemeCommand(string[] args)
    {
        if (args.Length == 0 || args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            PrintThemeList();
            Console.WriteLine("  Usage: theme <name>   (add --save to keep it)");
            return;
        }
        var theme = FindTheme(args[0]);
        if (theme == null)
        {
            Error($"Unknown theme '{args[0]}'. Available: {string.Join(", ", Themes.Select(t => t.Name))}.");
            return;
        }
        _theme = theme;
        if (_sessionDefaultLines != null)
            _sessionDefaultLines = _sessionDefaultLines.Where(l => !l.StartsWith("--theme ", StringComparison.OrdinalIgnoreCase)).Append("--theme " + theme.Name).ToArray();
        Console.WriteLine($"  Theme set to {theme.Name}.");
        if (args.Skip(1).Any(a => a.Equals("--save", StringComparison.OrdinalIgnoreCase)))
            SaveConfigFlag("--theme", theme.Name);
    }

    static void RunAutoScrollCommand(string[] args)
    {
        string? value = args.FirstOrDefault(a => !a.StartsWith("--"))?.ToLowerInvariant();
        if (value is "on" or "off")
        {
            _noAutoScroll = value == "off";
            if (_sessionDefaultLines != null)
                _sessionDefaultLines = _sessionDefaultLines.Where(l => l is not ("--autoscroll" or "--no-autoscroll")).Append(_noAutoScroll ? "--no-autoscroll" : "--autoscroll").ToArray();
        }
        else if (value != null)
        {
            Error("Usage: autoscroll on|off   (add --save to keep it)");
            return;
        }
        Console.WriteLine($"  Auto-scroll during scans is {(_noAutoScroll ? "off" : "on")}.");
        if (value != null && args.Any(a => a.Equals("--save", StringComparison.OrdinalIgnoreCase)))
        {
            SaveConfigFlag("--no-autoscroll", null, remove: !_noAutoScroll);
        }
    }

    /// <summary>Rewrites one flag in cli-config.txt, keeping every other line as it was.</summary>
    static void SaveConfigFlag(string flag, string? value, bool remove = false)
    {
        try
        {
            var lines = File.Exists(_configPath) ? File.ReadAllLines(_configPath).ToList() : new List<string>();
            lines.RemoveAll(l => l.Trim().Split(' ', 2)[0].Equals(flag, StringComparison.OrdinalIgnoreCase));
            if (!remove) lines.Add(value == null ? flag : $"{flag} {value}");
            AtomicWriteText(_configPath, string.Join(Environment.NewLine, lines) + Environment.NewLine);
            Console.WriteLine($"  Saved to {_configPath}");
        }
        catch (Exception ex)
        {
            Error($"Could not save config: {ex.Message}");
        }
    }
}
