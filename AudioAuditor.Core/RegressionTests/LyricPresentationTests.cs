using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

public sealed class LyricPresentationTests
{
    [Theory]
    [InlineData("[00:01.00]<00:01.00>Word <00:02.00>", "Word")]
    [InlineData("[00:01.00]<00:01.00>H<00:01.10>e<00:01.20>llo<00:01.30>   <00:01.40>world!", "Hello world!")]
    [InlineData("[00:01.00]<00:01.00>Hey <00:01.10>there, <00:01.20>world!", "Hey there, world!")]
    [InlineData("[00:01.00]<00:01.00>One <00:01.10>   <00:01.20>word", "One word")]
    public void TimedFragmentsPreserveBoundariesPunctuationAndTiming(string lrc, string expected)
    {
        var line = Assert.Single(LrcParser.Parse(lrc).Lines);
        Assert.Equal(expected, line.Text);
        Assert.Equal(expected, string.Concat(line.DisplayFragments));
        Assert.Equal(line.Words!.Count, line.DisplayFragments.Count);
        Assert.True(line.Words[1].Start > line.Words[0].Start);
    }

    [Fact]
    public void LineTimedFallbackKeepsPunctuation()
    {
        var line = new LyricLine(TimeSpan.Zero, "Hello, world! (Again.)");
        Assert.Equal(line.Text, string.Concat(line.DisplayFragments));
    }
}
