using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

// Source fixtures only need to exist; track binding does not decode them.
public sealed class MultiFileCueTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aa-cue-sources-" + Guid.NewGuid().ToString("N"));
    public MultiFileCueTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "one.wav"), "fixture");
        File.WriteAllText(Path.Combine(_dir, "two.wav"), "fixture");
    }
    public void Dispose() => Directory.Delete(_dir, true);
    private CueSheet? Parse(string body)
    {
        string cue = Path.Combine(_dir, "album.cue"); File.WriteAllText(cue, body);
        return CueSheetParser.Parse(cue);
    }

    [Fact]
    public void TracksUseTheirOwnParentsAndTimestampsRestartPerSource()
    {
        var sheet = Parse("FILE \"one.wav\" WAVE\nTRACK 01 AUDIO\nINDEX 01 00:00:00\nTRACK 02 AUDIO\nINDEX 01 00:10:00\nFILE \"two.wav\" WAVE\nTRACK 03 AUDIO\nINDEX 01 00:00:00\nTRACK 04 AUDIO\nINDEX 01 00:20:00\n");
        Assert.NotNull(sheet);
        string first = Path.Combine(_dir, "one.wav"), second = Path.Combine(_dir, "two.wav");
        Assert.Equal([first, second], sheet.AudioFilePaths);
        var one = CueVirtualTracks.Build(sheet, new AudioFileInfo { FilePath = first, DurationSeconds = 30, SampleRate = 44100 });
        var two = CueVirtualTracks.Build(sheet, new AudioFileInfo { FilePath = second, DurationSeconds = 50, SampleRate = 48000 });
        Assert.Equal([10d, 20d], one.Select(t => t.DurationSeconds));
        Assert.Equal([20d, 30d], two.Select(t => t.DurationSeconds));
        Assert.All(one, t => { Assert.Equal(first, CueVirtualTracks.AudioPath(t)); Assert.Equal(44100, t.SampleRate); });
        Assert.All(two, t => { Assert.Equal(second, CueVirtualTracks.AudioPath(t)); Assert.Equal(48000, t.SampleRate); });
        Assert.True(CueVirtualTracks.TryGetRange(two[0].FilePath, out string audio, out var start, out var end));
        Assert.Equal(second, audio); Assert.Equal(TimeSpan.Zero, start); Assert.Equal(TimeSpan.FromSeconds(20), end);
        Assert.Empty(CueVirtualTracks.Build(sheet, new AudioFileInfo { FilePath = first, DurationSeconds = 30 }, one.Select(t => t.FilePath).ToArray()));
    }

    [Theory]
    [InlineData("FILE \"missing.wav\" WAVE\nTRACK 02 AUDIO\nINDEX 01 00:00:00\n")]
    [InlineData("FILE \"two.wav\" WAVE\nTRACK 01 AUDIO\nINDEX 01 00:00:00\n")]
    [InlineData("TRACK 02 AUDIO\nINDEX 01 00:00:00\n")]
    public void InvalidSourcesOrAmbiguousTracksDoNotProduceWrongRows(string suffix)
    {
        Assert.Null(Parse("FILE \"one.wav\" WAVE\nTRACK 01 AUDIO\nINDEX 01 00:00:00\n" + suffix));
    }
}
