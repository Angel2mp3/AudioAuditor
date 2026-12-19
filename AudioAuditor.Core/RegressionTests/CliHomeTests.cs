using System.Reflection;
using System.Text.RegularExpressions;

namespace AudioAuditor.Core.Tests;

public sealed class CliHomeTests
{
    const string Version = "3.0.0";
    static readonly MethodInfo RenderHeader = Assembly.Load("AudioAuditorCLI")
        .GetType("AudioQualityChecker.CLI.Program")!
        .GetMethod("StartupHeader", BindingFlags.Static | BindingFlags.NonPublic)!;

    static string[] Header(int width, int height, bool banner = true, bool color = false, bool trueColor = true) =>
        (string[])RenderHeader.Invoke(null, [width, height, banner, Version, color, trueColor])!;

    static string Unstyled(string line) => Regex.Replace(line, @"\x1b\[[0-9;]*m", "");

    [Theory]
    [InlineData(120, 30)]
    [InlineData(96, 24)]
    [InlineData(80, 24)]
    public void StandardTerminalsShowTheOriginalLargeNameAndWaveform(int width, int height)
    {
        var header = Header(width, height, color: true).Select(Unstyled).ToArray();

        Assert.Contains(header, line => line.Contains(@"|____/___\___/", StringComparison.Ordinal));
        Assert.Contains(header, line => line.Contains("-|-", StringComparison.Ordinal));
        Assert.Contains(header, line => line.Trim().Length >= 30
            && line.All(ch => ch is ' ' or '.' or ':' or '-' or '|' or '+'));
        Assert.Contains(header, line => line.TrimEnd().EndsWith("v" + Version, StringComparison.Ordinal));
        Assert.All(header, line => Assert.True(line.Length < width));
        Assert.True(header.Length + 4 <= height);
    }

    [Theory]
    [InlineData(true, "\x1b[38;2;79;80;198m", "\x1b[38;2;61;197;214m")]
    [InlineData(false, "\x1b[34m", "\x1b[36m")]
    public void ColorArtUsesTheThemeAndResetsEachStyledRow(bool trueColor, string logoInk, string titleInk)
    {
        var header = Header(80, 24, color: true, trueColor: trueColor);

        Assert.Contains(header, line => line.Contains(logoInk, StringComparison.Ordinal));
        Assert.Contains(header, line => line.Contains(titleInk, StringComparison.Ordinal));
        Assert.All(header.Where(line => line.Contains('\x1b')), line => Assert.EndsWith("\x1b[0m", line.TrimEnd()));
    }

    [Fact]
    public void ColorAndMonochromeDrawTheSamePrintableAsciiArt()
    {
        var header = Header(80, 24);

        Assert.Equal(header, Header(80, 24, color: true).Select(Unstyled));
        Assert.All(header.SelectMany(line => line), character => Assert.InRange(character, ' ', '~'));
    }

    [Fact]
    public void MonochromeHasNoEscapeCodes()
    {
        var monochrome = Header(80, 24);
        Assert.All(monochrome, line => Assert.DoesNotContain('\x1b', line));
    }

    [Theory]
    [InlineData(80, 12, true)]
    [InlineData(56, 15, true)]
    [InlineData(40, 24, true)]
    [InlineData(32, 24, true)]
    [InlineData(52, 11, false)]
    [InlineData(20, 8, false)]
    public void SmallTerminalsKeepTheTitleAndVersionInView(int width, int height, bool logoFits)
    {
        var header = Header(width, height, color: true).Select(Unstyled).ToArray();

        Assert.Equal(logoFits, header.Length > 2);
        Assert.Contains("AudioAuditor", string.Join('\n', header));
        Assert.Contains("v" + Version, string.Join('\n', header));
        Assert.All(header, line => Assert.True(line.Length < width));
        Assert.True(header.Length + 4 <= height);
    }

    [Fact]
    public void DisablingTheBannerKeepsTheTitleAndVersion()
    {
        Assert.Equal("AudioAuditor CLI v" + Version, Assert.Single(Header(80, 24, banner: false, color: true)));
    }
}
