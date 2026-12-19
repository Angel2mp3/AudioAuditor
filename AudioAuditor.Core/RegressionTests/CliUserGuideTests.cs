using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;

namespace AudioAuditor.Core.Tests;

[Collection("CLI process state")]
public sealed class CliUserGuideTests
{
    const BindingFlags Any = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    static readonly Assembly CliAssembly = Assembly.Load("AudioAuditorCLI");
    static readonly Type Cli = CliAssembly.GetType("AudioQualityChecker.CLI.Program")!;
    static readonly Type Catalog = CliAssembly.GetType("AudioQualityChecker.Services.UserGuideCatalog")!;
    static object[] Topics => ((IEnumerable)Catalog.GetField("Topics", Any)!.GetValue(null)!).Cast<object>().ToArray();
    static T Property<T>(object value, string name) => (T)value.GetType().GetProperty(name)!.GetValue(value)!;

    static async Task<(int Code, string Output, string Error)> Run(string[] args, string? input = null)
    {
        string directory = Path.Combine(Path.GetTempPath(), "aa-user-guide-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("--runtimeconfig");
        start.ArgumentList.Add(Path.ChangeExtension(typeof(CliUserGuideTests).Assembly.Location, ".runtimeconfig.json"));
        start.ArgumentList.Add("--depsfile");
        start.ArgumentList.Add(Path.ChangeExtension(typeof(CliUserGuideTests).Assembly.Location, ".deps.json"));
        start.ArgumentList.Add(CliAssembly.Location);
        foreach (string arg in new[] { "--no-config", "--offline", "--no-update-check", "--no-color", "--no-banner" }.Concat(args))
            start.ArgumentList.Add(arg);
        start.Environment["AUDIOAUDITOR_SETTINGS_DIR"] = directory;
        using var process = Process.Start(start)!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (input != null) await process.StandardInput.WriteAsync(input);
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            return (process.ExitCode, await output, await error);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task RedirectedDefaultAndAllPrintEveryTopicAndSectionInOrder()
    {
        var all = await Run(["user-guide", "--all"]);
        var fallback = await Run(["user-guide"]);
        Assert.Equal(0, all.Code); Assert.Empty(all.Error);
        Assert.Equal((all.Code, all.Output, all.Error), fallback);
        Assert.DoesNotContain('\x1b', all.Output);
        int position = 0;
        foreach (var topic in Topics)
        {
            string title = Property<string>(topic, "Chapter") + " / " + Property<string>(topic, "Title");
            int next = all.Output.IndexOf(title, position, StringComparison.Ordinal);
            Assert.True(next >= position, title);
            position = next + title.Length;
            Assert.Contains(Property<string>(topic, "Summary"), all.Output);
            foreach (var section in Property<Array>(topic, "Sections"))
            {
                Assert.Contains(Property<string>(section!, "Heading"), all.Output);
                Assert.Contains(Property<string>(section!, "Text"), all.Output);
            }
        }
    }

    [Theory]
    [InlineData("fake")]
    [InlineData("FAKE")]
    public async Task TopicIdsReadOnlyTheRequestedArticle(string id)
    {
        var result = await Run(["user-guide", id]);
        Assert.Equal(0, result.Code); Assert.Empty(result.Error);
        var topic = Topics.Single(topic => Property<string>(topic, "Id") == "fake");
        foreach (var section in Property<Array>(topic, "Sections")) Assert.Contains(Property<string>(section!, "Text"), result.Output);
        Assert.Contains("Interface directions and shortcuts describe the GUI", result.Output);
        Assert.DoesNotContain("Add your music", result.Output);
    }

    [Fact]
    public async Task ListingAndFullTextSearchUseTheCatalog()
    {
        var list = await Run(["user-guide", "--list"]);
        Assert.Equal(0, list.Code);
        Assert.Equal(Topics.Select(topic => Property<string>(topic, "Id")),
            list.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split(' ')[0]));
        foreach (string query in new[] { "bpm tempo", "damaged", "watermark", "LUFS", "zzzz-no-such-topic" })
        {
            var result = await Run(["user-guide", "--search", query]);
            var expected = ((IEnumerable)Catalog.GetMethod("Search", Any)!.Invoke(null, [query])!).Cast<object>().ToArray();
            Assert.Equal(0, result.Code); Assert.Empty(result.Error);
            if (expected.Length == 0) Assert.Contains("No guide topics found.", result.Output);
            else Assert.Equal(expected.Select(topic => Property<string>(topic, "Id")),
                result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split(' ')[0]));
        }
    }

    [Theory]
    [InlineData("missing-topic")]
    [InlineData("--bogus")]
    [InlineData("--search")]
    [InlineData("--search", "")]
    [InlineData("--search", " ")]
    [InlineData("--list", "--all")]
    [InlineData("fake", "real")]
    [InlineData("fake", "--all")]
    [InlineData("--search", "bpm", "extra")]
    [InlineData("--truehd-track", "0")]
    public async Task InvalidArgumentsFailWithoutPrintingAnotherTopic(params string[] args)
    {
        var result = await Run(new[] { "user-guide" }.Concat(args).ToArray());
        Assert.NotEqual(0, result.Code); Assert.NotEmpty(result.Error);
        Assert.DoesNotContain("Add your music", result.Output);
    }

    [Fact]
    public async Task PromptHelpMenuAndCompletionExposeTheGuide()
    {
        var prompt = await Run([], "user-guide fake\nuser-guide --search \"bpm tempo\"\nexit\n");
        Assert.Equal(0, prompt.Code); Assert.Empty(prompt.Error);
        Assert.Contains("probably converted", prompt.Output); Assert.Contains("bpm  ", prompt.Output);
        foreach (string flag in new[] { "--help", "-h" })
        {
            var help = await Run(["user-guide", flag]);
            Assert.Equal(0, help.Code); Assert.Contains("--search", help.Output);
        }
        var menu = ((IEnumerable)Cli.GetMethod("FindMenuEntries", Any)!.Invoke(null, ["user guide"])!).Cast<object>();
        Assert.Contains(menu, entry => Property<string>(entry, "Command") == "user-guide" && Property<bool>(entry, "Direct"));
        foreach (string shell in new[] { "powershell", "bash", "zsh" })
        {
            var completion = await Run(["completion", shell]);
            Assert.Equal(0, completion.Code); Assert.Contains("user-guide", completion.Output); Assert.Contains("--search", completion.Output);
        }
        var wizard = await Run(["guide", "--help"]);
        Assert.Contains("export|convert|rename", wizard.Output);
    }

    [Theory]
    [InlineData(1)] [InlineData(12)] [InlineData(39)] [InlineData(79)] [InlineData(120)]
    public void WrappingKeepsParagraphsAndAllWordsAtEachTerminalWidth(int width)
    {
        const string text = "First paragraph with some words.\r\n\r\nSecond paragraph with averylongwordwithoutanyspaces and more words.";
        var wrapped = (string[])Cli.GetMethod("WrapGuideText", Any)!.Invoke(null, [text, width])!;
        Assert.Contains("", wrapped);
        Assert.All(wrapped, line => Assert.True(line.Length <= width));
        Assert.Equal(Regex.Replace(text, @"\s", ""), Regex.Replace(string.Join("", wrapped), @"\s", ""));
    }
}
