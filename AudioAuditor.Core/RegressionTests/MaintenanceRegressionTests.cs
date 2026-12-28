using System.IO.Compression;
using System.Reflection;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

public sealed class MaintenanceRegressionTests
{
    [Fact]
    public void CsvKeepsExactMatchesAheadOfAmbiguousNamesAndStems()
    {
        static AudioFileInfo Row(string folder, string name) => new()
        {
            FileName = name, FilePath = Path.Combine(folder, name)
        };
        var files = new[] { Row("One", "Test.flac"), Row("Two", "test.flac"), Row("One", "Test.wav"),
            Row("Three", "Ångström.flac"), Row("One", "Same.wav"), Row("Two", "Same.wav") };
        var result = PastedMetadataService.Parse(files,
            "Filename,Title\nTest.flac,First\nTEST.FLAC,Ambiguous\nTest.flac,Used\nTest,Ambiguous\ntest.flac,Second\n" +
            "ångström,Third\nSame.wav,Duplicate\n" + files[4].FilePath + ",Fourth\nSame.wav,Still ambiguous");
        Assert.Equal(5, result.Errors.Count);
        Assert.Equal(new[] { files[0].FilePath, files[1].FilePath, files[3].FilePath, files[4].FilePath },
            result.Changes.Select(c => c.FilePath));
        Assert.Equal(new[] { "First", "Second", "Third", "Fourth" }, result.Changes.Select(c => c.NewValue));
    }

    [Fact]
    public void TracklistStillChecksAlreadyAssignedTracksForAmbiguity()
    {
        var files = new[] {
            new AudioFileInfo { FileName = "One.wav", FilePath = "One.wav", Title = "Sample Song" },
            new AudioFileInfo { FileName = "Two.wav", FilePath = "Two.wav", Title = "Sample-Song" }
        };
        var result = PastedMetadataService.Parse(files, "Sample Song\nSample Song", PastedMetadataKind.Tracklist);
        Assert.Equal(new[] { "One.wav", "Two.wav" }, result.Changes.Select(c => c.FilePath));
        Assert.All(result.Changes, c =>
        {
            Assert.True(c.RequiresMatchReview);
            Assert.False(c.IsSelected);
            Assert.Equal(1, c.Confidence);
        });
    }

    [Fact]
    public void CaseOnlyRenameUsesThePreviewPathAndCanBeUndone()
    {
        string folder = Directory.CreateTempSubdirectory("aa-spelling-").FullName;
        const string oldName = "example band - sample song.mp3", newName = "Example Band - Sample Song.mp3";
        string from = Path.Combine(folder, oldName).Replace('\\', '/');
        try
        {
            File.WriteAllText(from, "sample");
            var row = new AudioFileInfo { FileName = oldName, FilePath = from, Artist = "Example Band", Title = "Sample Song" };
            var preview = Assert.Single(SmartRenameService.BuildPreview([row],
                new SmartRenameOptions { Style = SmartRenameStyle.ArtistTitle, IncludeTrackNumbers = false }));
            Assert.True(preview.IsSelected);
            Assert.Equal(newName, Path.GetFileName(preview.TargetPath));
            Assert.Equal(RenameOutcome.Renamed, FileRenamer.Rename(from, preview.TargetPath));
            Assert.Equal(newName, Path.GetFileName(Assert.Single(Directory.GetFiles(folder))));
            Assert.Equal(RenameOutcome.Renamed, FileRenamer.Rename(preview.TargetPath, from));
            Assert.Equal(oldName, Path.GetFileName(Assert.Single(Directory.GetFiles(folder))));
            Assert.Equal("sample", File.ReadAllText(from));
            string taken = Path.Combine(folder, "Other.mp3");
            File.WriteAllText(taken, "other");
            Assert.Equal(RenameOutcome.TargetExists, FileRenamer.Rename(from, taken));
            Assert.Equal("other", File.ReadAllText(taken));
        }
        finally { Directory.Delete(folder, true); }
    }

    private static MethodInfo CliMethod(string type, string name) =>
        Assembly.Load("AudioAuditorCLI").GetType("AudioQualityChecker.CLI." + type)!.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;

    [Theory]
    [InlineData("Song.aa-partial-1234abcd.wav", true)]
    [InlineData("Song.aa-partial-1234abcd-final.wav", false)]
    [InlineData("Song.aa-partial-1234abcz.wav", false)]
    [InlineData("Song.aa-gain-12345678123456781234567812345678.flac", true)]
    [InlineData(".audioauditor-edit-12345678123456781234567812345678.mp3", true)]
    [InlineData(".audioauditor-edit-sample.mp3", false)]
    public void WatchSkipsOnlyTemporaryNames(string path, bool expected) =>
        Assert.Equal(expected, CliMethod("Program", "IsWatchStage").Invoke(null, [path]));

    [Theory]
    [InlineData("Shift+1", null)]
    [InlineData("Shift+/", null)]
    [InlineData("!", "!")]
    [InlineData("?", "?")]
    [InlineData("Shift+g", "Shift+G")]
    public void ShiftedKeysUseTheTypedSymbol(string spec, string? expected) =>
        Assert.Equal(expected, CliMethod("KeyBindings", "Parse").Invoke(null, [spec]));

    [Theory]
    [InlineData(429, "limit", "First\nSecond")]
    [InlineData(200, "one line", "First\nSecond")]
    [InlineData(200, "A\nB", "A\nB")]
    public void InvalidTranslationPreservesAllOriginalLines(int status, string value, string expected)
    {
        var response = System.Text.Json.JsonSerializer.Serialize(new { responseStatus = status, responseData = new { translatedText = value } });
        Assert.Equal(expected, TranslateService.ReadTranslation("First\nSecond", response));
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("xlsx")]
    public void TablePreservesCoincidentFindingsAndLongEvidence(string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + "." + extension);
        var finding = new AudioDefectFinding { Kind = AudioDefectKind.ClickPop, StartSeconds = 1, EndSeconds = 1.001,
            Channels = [1], Evidence = "First sample" };
        var row = new AudioFileInfo { FileName = "Sample Song.wav", FilePath = "Sample Song.wav",
            AudioDefects = new AudioDefectResult { Status = AudioDefectStatus.SuspectedDefects, SampleRate = 44100,
                ChannelCount = 2, CoverageSeconds = 10, Counts = new() { [finding.Kind] = 2 },
                Findings = [finding, finding with { Channels = [2], Evidence = new string('x', 33000) + "Second sample" }] } };
        try
        {
            ExportService.Export([row], path);
            string content;
            if (extension == "csv") content = File.ReadAllText(path);
            else
            {
                using var zip = ZipFile.OpenRead(path);
                content = string.Concat(zip.Entries.Where(e => e.Name.EndsWith(".xml")).Select(e =>
                {
                    using var reader = new StreamReader(e.Open());
                    return reader.ReadToEnd();
                }));
            }
            Assert.Contains("First sample", content);
            Assert.Contains("Second sample", content);
            Assert.Contains("Audio defect events (2)", content);
        }
        finally { File.Delete(path); }
    }
}
