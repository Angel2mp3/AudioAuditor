using System.Security.Cryptography;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

public sealed class MetadataTransferReliabilityTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "aa-metadata-" + Guid.NewGuid().ToString("N"));
    public MetadataTransferReliabilityTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, true);

    private AudioFileInfo Wave(string name, string title = "Song")
    {
        string path = Path.Combine(_directory, name);
        using (var stream = File.Create(path))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write("RIFF"u8.ToArray()); writer.Write(40); writer.Write("WAVEfmt "u8.ToArray());
            writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(44100);
            writer.Write(88200); writer.Write((short)2); writer.Write((short)16);
            writer.Write("data"u8.ToArray()); writer.Write(4); writer.Write(0);
        }
        using (var tags = TagLib.File.Create(path))
        {
            tags.Tag.Title = title; tags.Tag.Album = "Original"; tags.Tag.Year = 1999;
            tags.Tag.Performers = new[] { "First", "Second" }; tags.Tag.Genres = new[] { "Rock", "Pop" };
            tags.Save();
        }
        return new() { FilePath = path, FileName = name, Title = title, Album = "Original" };
    }

    private static MetadataEnrichmentChange Edit(AudioFileInfo file, MetadataEnrichmentField field, string value) => new()
        { FilePath = file.FilePath, FileName = file.FileName, Field = field, NewValue = value, IsSelected = true };

    [Theory]
    [InlineData("write")]
    [InlineData("validate")]
    [InlineData("replace")]
    public async Task StagedMetadataFailurePreservesOriginal(string phase)
    {
        var target = Wave("original.wav");
        byte[] original = File.ReadAllBytes(target.FilePath);
        bool replacementAttempted = false;
        await Assert.ThrowsAnyAsync<Exception>(() => MetadataWriteTransaction.RunAsync(target.FilePath, true, stage =>
        {
            if (phase != "replace") File.WriteAllBytes(stage, [1, 2, 3]);
            if (phase == "write") throw new IOException("Injected staged write failure.");
            return Task.FromResult(0);
        }, replace: (_, _) =>
        {
            replacementAttempted = true;
            throw new UnauthorizedAccessException("Injected replacement failure.");
        }));
        Assert.Equal(phase == "replace", replacementAttempted);
        Assert.Equal(original, File.ReadAllBytes(target.FilePath));
        Assert.Empty(Directory.EnumerateFiles(_directory, ".audioauditor-edit-*"));
    }

    [Fact]
    public async Task UnixMetadataImportWritesCaseDistinctPaths()
    {
        if (!OperatingSystem.IsLinux()) return;
        var upper = Wave("Track.wav");
        var lower = Wave("track.wav");
        var preview = PastedMetadataService.Parse([lower, upper], "filename,album\nTrack.wav,Upper\ntrack.wav,Lower");
        var summary = await new MetadataEnrichmentService().ApplyAsync(preview.Changes, false);
        Assert.Equal(2, summary.FilesChanged);
        Assert.Equal("Upper", MetadataEditService.Read(upper.FilePath).Album);
        Assert.Equal("Lower", MetadataEditService.Read(lower.FilePath).Album);
    }

    [Fact]
    public void UnixStagedEditPreservesSymbolicLink()
    {
        if (!OperatingSystem.IsLinux()) return;
        var target = Wave("recording.wav");
        string link = Path.Combine(_directory, "alias.wav");
        File.CreateSymbolicLink(link, target.FilePath);
        MetadataEditService.Write(link, new EditableTags { Title = "Edited through link" });
        Assert.Equal(target.FilePath, new FileInfo(link).LinkTarget);
        Assert.Equal("Edited through link", MetadataEditService.Read(target.FilePath).Title);
    }

    private static PastedMetadataService.SourceTagSet Source(string path, string title)
    {
        var source = new PastedMetadataService.SourceTagSet { FilePath = path, FileName = Path.GetFileName(path), Title = title };
        source.Values[MetadataEnrichmentField.Album] = title + " Album";
        return source;
    }

    [Fact]
    public void EqualCountsNeverMatchUnrelatedFilesByPosition()
    {
        var sources = new[] { Source("s/zzzz.wav", "zzzz"), Source("s/yyyy.wav", "yyyy") };
        var targets = new[] { new AudioFileInfo { FilePath = "t/aaaa.wav", FileName = "aaaa.wav" },
            new AudioFileInfo { FilePath = "t/bbbb.wav", FileName = "bbbb.wav" } };
        var preview = PastedMetadataService.BuildCopyFromFolderChanges(sources, targets, new HashSet<MetadataEnrichmentField> { MetadataEnrichmentField.Album });
        Assert.Empty(preview.Changes); Assert.Equal(0, preview.MatchedFiles);
        Assert.All(preview.Matches, m => Assert.Null(m.Source));
    }

    [Theory]
    [InlineData("Song", "s/3.wav")]
    [InlineData("zzzz", null)]
    public void ATargetWhoseTwoBestSourcesAreTakenStillGetsAValidThirdOne(string thirdTitle, string? expected)
    {
        var sources = new[] { Source("s/1.wav", "Song"), Source("s/2.wav", "Song"), Source("s/3.wav", thirdTitle) };
        var targets = new[] { "t/a.wav", "t/b.wav", "t/c.wav" }
            .Select(path => new AudioFileInfo { FilePath = path, FileName = Path.GetFileName(path), Title = "Song" }).ToArray();

        var preview = MetadataTransferService.MatchFolder(sources, targets,
            new HashSet<MetadataEnrichmentField> { MetadataEnrichmentField.Album }, StringComparer.OrdinalIgnoreCase);

        var last = preview.Matches.Single(m => m.Target.FilePath == "t/c.wav");
        Assert.Equal(expected, last.Source?.FilePath);
        Assert.True(last.RequiresReview);
        Assert.Equal(expected == null ? 2 : 3, preview.MatchedFiles);
        Assert.Equal(preview.MatchedFiles, preview.Matches.Where(m => m.Source != null).Select(m => m.Source!.FilePath).Distinct().Count());
    }

    [Fact]
    public void CancelledFolderPreviewsStopBeforeScoringFiles()
    {
        Assert.Throws<OperationCanceledException>(() => MetadataTransferService.MatchFolder(
            new[] { Source("s/song.wav", "Song") }, new[] { Wave("song.wav") },
            new HashSet<MetadataEnrichmentField> { MetadataEnrichmentField.Album }, StringComparer.OrdinalIgnoreCase, new CancellationToken(true)));
    }

    [Fact]
    public void ExplicitSourceChoiceAllowsUnmatchedTracksWithoutEnablingOtherFields()
    {
        var target = new AudioFileInfo { FilePath = "t/zzzz.wav", FileName = "zzzz.wav", Title = "zzzz" };
        var source = Source("s/aaaa.wav", "aaaa"); source.Values[MetadataEnrichmentField.Genre] = "Keep out";
        var preview = MetadataTransferService.ChooseSource(source, target, new HashSet<MetadataEnrichmentField> { MetadataEnrichmentField.Album });
        var change = Assert.Single(preview.Changes);
        Assert.True(change.IsSelected); Assert.True(change.SourceChosenByUser); Assert.False(change.RequiresMatchReview);
        Assert.Equal(MetadataEnrichmentField.Album, change.Field); Assert.Equal("s/aaaa.wav", change.SourceFilePath);
    }

    [Fact]
    public void EverySourceRemainsAvailableWhenAutomaticMatchesAreAmbiguous()
    {
        var sources = new[] { Source("s/a.wav", "Song"), Source("s/b.wav", "Song"), Source("s/c.wav", "Song") };
        var targets = new[] { Wave("one.wav"), Wave("two.wav"), Wave("three.wav") };
        var fields = new HashSet<MetadataEnrichmentField> { MetadataEnrichmentField.Album };
        var preview = PastedMetadataService.BuildCopyFromFolderChanges(sources, targets, fields);
        Assert.Equal(sources, preview.Sources);
        Assert.All(preview.Changes, c => Assert.False(c.IsSelected));
        var chosen = MetadataTransferService.ChooseSource(preview.Sources[2], targets[2], fields);
        Assert.Equal("s/c.wav", Assert.Single(chosen.Changes).SourceFilePath);
    }

    [Fact]
    public void ASourceTwoTargetsWantIsContestedWhileAnUncontestedMatchIsNot()
    {
        var sources = new[] { Source("s/x.wav", "Sample Song"), Source("s/y.wav", "Fixture Melody") };
        var targets = new[] { "t/1.wav", "t/2.wav" }
            .Select(path => new AudioFileInfo { FilePath = path, FileName = Path.GetFileName(path), Title = "Sample Song" })
            .Append(new AudioFileInfo { FilePath = "t/3.wav", FileName = "3.wav", Title = "Fixture Melody" }).ToArray();

        var preview = MetadataTransferService.MatchFolder(sources, targets,
            new HashSet<MetadataEnrichmentField> { MetadataEnrichmentField.Album }, StringComparer.OrdinalIgnoreCase);

        var contested = preview.Matches.Single(m => m.Source?.FilePath == "s/x.wav");
        Assert.True(contested.RequiresReview);
        Assert.Equal("Ambiguous match; confirm the source", contested.Reason);
        var clear = preview.Matches.Single(m => m.Target.FilePath == "t/3.wav");
        Assert.Equal("s/y.wav", clear.Source?.FilePath);
        Assert.False(clear.RequiresReview);
    }

    [Fact]
    public void DuplicateTitlesRequireReviewInsteadOfChoosingTheFirstSilently()
    {
        var sources = new[] { Source("s/a.wav", "Song"), Source("s/b.wav", "Song") };
        var target = new AudioFileInfo { FilePath = "t/song.wav", FileName = "song.wav", Title = "Song" };
        var preview = PastedMetadataService.BuildCopyFromFolderChanges(sources, new[] { target }, new HashSet<MetadataEnrichmentField> { MetadataEnrichmentField.Album });
        Assert.True(Assert.Single(preview.Matches).RequiresReview);
        Assert.False(Assert.Single(preview.Changes).IsSelected);
    }

    [Fact]
    public void UnreadableSourcesAreReportedAndCannotDriveRenames()
    {
        string path = Path.Combine(_directory, "song.wav");
        File.WriteAllText(path, "not an audio file");
        var sources = PastedMetadataService.ReadSourceTagSets(new[] { path });
        var target = new AudioFileInfo { FileName = "song.flac", FilePath = "target/song.flac", Title = "song" };
        var preview = PastedMetadataService.BuildCopyFromFolderChanges(sources, new[] { target },
            new HashSet<MetadataEnrichmentField> { MetadataEnrichmentField.FileName });
        Assert.Empty(preview.Changes); Assert.Single(preview.Errors);
    }

    [Fact]
    public void MissingMasterDoesNotCopyStaleModelValues()
    {
        var master = new AudioFileInfo { FilePath = Path.Combine(_directory, "missing.wav"), FileName = "missing.wav", Album = "Stale" };
        var preview = PastedMetadataService.BuildCopyFromMasterChanges(master, new[] { Wave("target.wav") });
        Assert.Empty(preview.Changes); Assert.Single(preview.Errors);
    }

    [Fact]
    public void EqualCountsAloneOnlySuggestATracklistMatch()
    {
        var file = new AudioFileInfo { FileName = "zzzz.wav", FilePath = "target/zzzz.wav", Title = "zzzz" };
        var changes = PastedMetadataService.Parse(new[] { file }, "1. aaaa", PastedMetadataKind.Tracklist).Changes;
        Assert.NotEmpty(changes);
        Assert.All(changes, change => Assert.True(change.RequiresMatchReview && !change.IsSelected));
        Assert.Empty(PastedMetadataService.Parse(new[] { file }, "1. aaaa\n2. bbbb", PastedMetadataKind.Tracklist).Changes);
    }

    [Fact]
    public void StrongMatchesAreResolvedBeforeWeakerTargetsRegardlessOfOrder()
    {
        var sources = new[] { Source("s/a.wav", "Perfect song"), Source("s/b.wav", "Different") };
        var strong = new AudioFileInfo { FilePath = "t/a.wav", FileName = "a.wav", Title = "Perfect song" };
        var weak = new AudioFileInfo { FilePath = "t/other.wav", FileName = "other.wav", Title = "Perfect" };
        var fields = new HashSet<MetadataEnrichmentField> { MetadataEnrichmentField.Album };
        foreach (var targets in new[] { new[] { weak, strong }, new[] { strong, weak } })
        {
            var preview = PastedMetadataService.BuildCopyFromFolderChanges(sources.Reverse().ToArray(), targets, fields);
            Assert.Equal("s/a.wav", preview.Matches.Single(m => m.Target == strong).Source!.FilePath);
        }
    }

    [Fact]
    public void PreviewReadsActualOldValuesAndOmitsUnchangedFields()
    {
        var file = Wave("target.wav");
        var preview = new PastedMetadataResult();
        preview.Changes.Add(Edit(file, MetadataEnrichmentField.Year, "2024"));
        preview.Changes.Add(Edit(file, MetadataEnrichmentField.Genre, "Jazz"));
        preview.Changes.Add(Edit(file, MetadataEnrichmentField.Album, "Original"));
        MetadataTransferService.ReadDestinationValues(preview);
        Assert.Equal("1999", preview.Changes.Single(c => c.Field == MetadataEnrichmentField.Year).OldValue);
        Assert.Equal("Rock; Pop", preview.Changes.Single(c => c.Field == MetadataEnrichmentField.Genre).OldValue);
        Assert.DoesNotContain(preview.Changes, c => c.Field == MetadataEnrichmentField.Album);
    }

    [Fact]
    public async Task ArtworkIsSelectableAndCapturedAtPreviewTime()
    {
        var source = Wave("source.wav"); var target = Wave("target.wav");
        using (var tags = TagLib.File.Create(source.FilePath))
        {
            tags.Tag.Pictures = new TagLib.IPicture[] { new TagLib.Picture(new TagLib.ByteVector(new byte[] { 1, 2, 3 }))
                { MimeType = "image/png", Type = TagLib.PictureType.FrontCover } };
            tags.Save();
        }
        var preview = new PastedMetadataResult();
        MetadataTransferService.AddCoverChanges(preview, new[] { (source.FilePath, target.FilePath) }, new[] { target });
        var cover = Assert.Single(preview.Changes); cover.IsSelected = false;
        Assert.Empty((await MetadataTransferService.ApplyAsync(preview.Changes, false)).Results);
        using (var tags = TagLib.File.Create(target.FilePath)) Assert.Empty(tags.Tag.Pictures);
        using (var tags = TagLib.File.Create(source.FilePath)) { tags.Tag.Pictures = Array.Empty<TagLib.IPicture>(); tags.Save(); }
        cover.IsSelected = true;
        Assert.Equal(1, (await MetadataTransferService.ApplyAsync(preview.Changes, false)).Succeeded);
        using var written = TagLib.File.Create(target.FilePath);
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.Single(written.Tag.Pictures).Data.Data);
    }

    [Fact]
    public void IdenticalArtworkIsStoredOnceAcrossPreviewRows()
    {
        var source = Wave("source.wav"); var first = Wave("one.wav"); var second = Wave("two.wav");
        using (var tags = TagLib.File.Create(source.FilePath))
        {
            tags.Tag.Pictures = new TagLib.IPicture[] { new TagLib.Picture(new TagLib.ByteVector(new byte[] { 1, 2, 3 })) };
            tags.Save();
        }
        var preview = new PastedMetadataResult();
        MetadataTransferService.AddCoverChanges(preview, new[] { (source.FilePath, first.FilePath), (source.FilePath, second.FilePath) }, new[] { first, second });
        Assert.Equal(2, preview.Changes.Count);
        Assert.Same(preview.Changes[0].LocalPictures, preview.Changes[1].LocalPictures);
    }

    [Theory]
    [InlineData(MetadataEnrichmentField.Year)]
    [InlineData(MetadataEnrichmentField.TrackNumber)]
    [InlineData(MetadataEnrichmentField.DiscNumber)]
    public async Task InvalidNumbersRejectTheWholeBatchWithoutTouchingFiles(MetadataEnrichmentField field)
    {
        var first = Wave("one.wav"); var second = Wave("two.wav");
        byte[] before = File.ReadAllBytes(first.FilePath);
        var changes = new[] { Edit(first, MetadataEnrichmentField.Album, "New"), Edit(second, field, "typo") };
        var result = await new MetadataEnrichmentService().ApplyAsync(changes, true);
        Assert.Equal(0, result.FilesChanged); Assert.NotEmpty(result.Errors);
        Assert.Equal(before, File.ReadAllBytes(first.FilePath));
        Assert.Empty(FileRenamer.FindBackups(first.FilePath));
    }

    [Fact]
    public async Task PartialFailureReportsOnlyCommittedOperations()
    {
        var good = Wave("good.wav"); var blocked = Wave("blocked.wav");
        using var protection = AudioFileMutationGuard.ProtectForLocalAi(blocked.FilePath);
        var result = await MetadataTransferService.ApplyAsync(new[] { Edit(good, MetadataEnrichmentField.Album, "Saved"),
            Edit(blocked, MetadataEnrichmentField.Album, "Never saved") }, false);
        Assert.Equal(1, result.Succeeded); Assert.Equal(1, result.Failed);
        Assert.Equal("Saved", MetadataEditService.Read(good.FilePath).Album);
        Assert.Equal("Original", MetadataEditService.Read(blocked.FilePath).Album);
    }

    [Fact]
    public async Task ApplyUsesADetachedSnapshotOfTheSelectedRows()
    {
        var file = Wave("snapshot.wav"); var change = Edit(file, MetadataEnrichmentField.Album, "Reviewed");
        var pending = MetadataTransferService.ApplyAsync(new[] { change }, false);
        change.NewValue = "Changed after starting"; change.IsSelected = false;
        Assert.Equal(1, (await pending).Succeeded);
        Assert.Equal("Reviewed", MetadataEditService.Read(file.FilePath).Album);
    }

    [Fact]
    public async Task RenamingNeverOverwritesAnExistingAudioFile()
    {
        var source = Wave("first.wav"); var existing = Wave("second.wav");
        byte[] before = File.ReadAllBytes(existing.FilePath);
        var result = await MetadataTransferService.ApplyAsync(new[] { Edit(source, MetadataEnrichmentField.FileName, "second.wav") }, true);
        Assert.Equal(1, result.Failed); Assert.Equal(0, result.Succeeded);
        Assert.True(File.Exists(source.FilePath)); Assert.Equal(before, File.ReadAllBytes(existing.FilePath));
    }

    [Fact]
    public async Task CancellationRetainsTheCompletedFileAndLeavesLaterFilesUntouched()
    {
        var first = Wave("first.wav"); var second = Wave("second.wav"); using var cts = new CancellationTokenSource();
        var result = await MetadataTransferService.ApplyAsync(new[] { Edit(first, MetadataEnrichmentField.Album, "Saved"),
            Edit(second, MetadataEnrichmentField.Album, "Never saved") }, false, new CancelProgress(cts), cts.Token);
        Assert.True(result.Cancelled); Assert.Equal(1, result.Succeeded);
        Assert.Equal("Saved", MetadataEditService.Read(first.FilePath).Album);
        Assert.Equal("Original", MetadataEditService.Read(second.FilePath).Album);
    }

    [Fact]
    public async Task ManualBatchCancellationReturnsCompletedPathsInsteadOfLosingTheSummary()
    {
        var first = Wave("first.wav"); var second = Wave("second.wav"); using var cts = new CancellationTokenSource();
        var result = await new BatchFieldEditService().ApplyAsync(new[] { first, second },
            new BatchFieldEditOptions { SetAlbum = true, Album = "Saved" }, false, new CancelBatchProgress(cts), cts.Token);
        Assert.True(result.Cancelled); Assert.Equal(1, result.FilesChanged);
        Assert.Contains(first.FilePath, result.WrittenPaths); Assert.DoesNotContain(second.FilePath, result.WrittenPaths);
        Assert.Equal("Original", MetadataEditService.Read(second.FilePath).Album);
    }

    [Fact]
    public async Task CancelledEnrichmentReturnsAnEmptyCancelledSummary()
    {
        var target = Wave("target.wav");
        var result = await new MetadataEnrichmentService().ApplyAsync(new[] { Edit(target, MetadataEnrichmentField.Album, "New") },
            false, new CancellationToken(true));
        Assert.True(result.Cancelled); Assert.Empty(result.WrittenPaths);
        Assert.Equal("Original", MetadataEditService.Read(target.FilePath).Album);
    }

    [Fact]
    public async Task TransferRenameAndRestoreRecoverOriginalBytes()
    {
        var target = Wave("before.wav"); byte[] original = SHA256.HashData(File.ReadAllBytes(target.FilePath));
        string destination = Path.Combine(_directory, "after.wav");
        var result = await MetadataTransferService.ApplyAsync(new[] { Edit(target, MetadataEnrichmentField.Album, "New"),
            Edit(target, MetadataEnrichmentField.FileName, "after.wav") }, true);
        Assert.Equal(2, result.Succeeded); Assert.False(File.Exists(target.FilePath));
        var backups = FileRenamer.FindBackups(destination);
        string backup = Assert.IsType<string>(backups.FirstOrDefault());
        FileRenamer.Restore(backup, destination);
        Assert.Equal(original, SHA256.HashData(File.ReadAllBytes(destination)));
        Assert.NotEmpty(FileRenamer.FindBackups(target.FilePath));
    }

    [Fact]
    public void RenameNeverMergesAnotherFilesBackupHistory()
    {
        var source = Wave("before.wav");
        string destination = Path.Combine(_directory, "after.wav");
        string existing = destination + FileRenamer.BackupSuffix + "20260101000000";
        File.WriteAllBytes(existing, new byte[] { 9, 9 });
        FileRenamer.CreateBackup(source.FilePath);
        Assert.Throws<IOException>(() => FileRenamer.Rename(source.FilePath, destination));
        Assert.True(File.Exists(source.FilePath)); Assert.False(File.Exists(destination));
        Assert.Equal(new byte[] { 9, 9 }, File.ReadAllBytes(existing));
    }

    private sealed class CancelProgress(CancellationTokenSource cts) : IProgress<string>
    {
        public void Report(string value) => cts.Cancel();
    }

    private sealed class CancelBatchProgress(CancellationTokenSource cts) : IProgress<(int done, int total, string fileName)>
    {
        public void Report((int done, int total, string fileName) value) => cts.Cancel();
    }
}
