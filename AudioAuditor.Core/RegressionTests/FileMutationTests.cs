using AudioQualityChecker.Services;
using NAudio.Wave;

namespace AudioAuditor.Core.Tests;

public sealed class FileMutationTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("aa-mutation-").FullName;

    [Fact]
    public async Task CompetingWriterCannotChangeAudioOrLeaveASecondPathLeased()
    {
        string path = Path.Combine(_directory, "source.wav");
        string secondPath = Path.Combine(_directory, "other.wav");
        using (var wave = new WaveFileWriter(path, new WaveFormat(44100, 16, 1)))
            wave.WriteSample(.25f);

        byte[] original = File.ReadAllBytes(path);
        using (AudioFileMutationGuard.AcquireWrite(path))
        {
            string alias = Path.Combine(_directory, ".", "source.wav");
            var error = await Assert.ThrowsAsync<IOException>(() => Task.Run(() =>
                MetadataEditService.Write(alias, new EditableTags { Title = "Blocked" })));
            Assert.NotEqual(AudioFileMutationGuard.PendingMessage, error.Message);
            Assert.Throws<IOException>(() => AudioFileMutationGuard.AcquireWrite(secondPath, alias));
            using var other = AudioFileMutationGuard.AcquireWrite(secondPath);
            Assert.Equal(original, File.ReadAllBytes(path));
        }

        MetadataEditService.Write(path, new EditableTags { Title = "Saved" });
        using var tags = TagLib.File.Create(path);
        Assert.Equal("Saved", tags.Tag.Title);
    }

    [Fact]
    public void AtomicCopyCleansUpAfterPartialWriteAndDoesNotOverwriteARacingTarget()
    {
        string source = Path.Combine(_directory, "source.wav");
        string target = Path.Combine(_directory, "target.wav");
        File.WriteAllText(source, "Complete source");
        Assert.Throws<IOException>(() => FileRenamer.TryCopyWithoutOverwrite(source, target, (_, temp) =>
        {
            File.WriteAllText(temp, "Partial");
            throw new IOException("Copy interrupted");
        }));
        Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(_directory, "*.aa-tmp-*"));
        Assert.True(FileRenamer.TryCopyWithoutOverwrite(source, target));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(target));
        Assert.False(FileRenamer.TryCopyWithoutOverwrite(source, target));

        File.Delete(target);
        Assert.False(FileRenamer.TryCopyWithoutOverwrite(source, target, (from, temp) =>
        {
            File.Copy(from, temp);
            File.WriteAllText(target, "Existing file");
        }));
        Assert.Equal("Existing file", File.ReadAllText(target));
        Assert.Empty(Directory.GetFiles(_directory, "*.aa-tmp-*"));

        string longName = Path.Combine(_directory, new string('a', 240) + ".wav");
        Assert.True(FileRenamer.TryCopyWithoutOverwrite(source, longName));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(longName));
    }

    [Fact]
    public void CopyPublicationRejectsSourceMutationAndPreservesDestination()
    {
        string source = Path.Combine(_directory, "changing.wav");
        string target = Path.Combine(_directory, "copied.wav");
        File.WriteAllText(source, "original");

        Assert.Throws<IOException>(() => FileRenamer.TryCopyWithoutOverwrite(source, target, (from, temp) =>
        {
            File.Copy(from, temp);
            File.WriteAllText(from, "a newer and longer source");
        }));

        Assert.False(File.Exists(target));
        Assert.Equal("a newer and longer source", File.ReadAllText(source));
        Assert.Empty(Directory.GetFiles(_directory, ".aa-tmp-*"));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
