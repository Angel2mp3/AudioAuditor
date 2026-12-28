using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

public sealed class SavedVolumeTests
{
    [Theory]
    [InlineData("0", 0)]
    [InlineData("42.75", 42.75)]
    [InlineData("100", 100)]
    [InlineData("250", 100)]
    [InlineData("-3", 0)]
    [InlineData("NaN", 50)]
    [InlineData("Infinity", 50)]
    [InlineData("35,5", 50)]
    [InlineData("", 50)]
    [InlineData(null, 50)]
    public void AnUnreadableVolumeIsNeverFullVolume(string? stored, double expected) =>
        Assert.Equal(expected, OptionsVolume.Parse(stored));
}
