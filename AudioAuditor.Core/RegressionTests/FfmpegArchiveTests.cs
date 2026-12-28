using System.IO.Compression;
using System.Security.Cryptography;
using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

public sealed class FfmpegArchiveTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("ffmpeg-test-").FullName;
    private string Archive => Path.Combine(directory, "package.zip");
    private string Root => Path.Combine(directory, "tools");

    [Theory]
    [InlineData("../escape.txt", false)]
    [InlineData("../escape.txt", true)]
    [InlineData("licenses/../../escape.txt", true)]
    [InlineData(@"licenses\..\..\escape.txt", true)]
    [InlineData("licenses/./notice.txt", true)]
    [InlineData("licenses//notice.txt", true)]
    [InlineData("NOTICE.txt:stream", true)]
    [InlineData(null, true)]
    public async Task RejectsUnsafeEntriesWithoutChangingInstallation(string? name, bool inCatalog)
    {
        name ??= Path.Combine(directory, "escape.txt").Replace('\\', '/');
        var package = CreatePackage(name, inCatalog);
        Directory.CreateDirectory(Root);
        string marker = Path.Combine(Root, "current.json");
        File.WriteAllText(marker, "\"previous\"");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            FfmpegToolService.InstallArchiveAsync(package, Archive, Root, CancellationToken.None));

        Assert.Equal(marker, Assert.Single(Directory.EnumerateFileSystemEntries(Root)));
        Assert.Equal("\"previous\"", File.ReadAllText(marker));
        Assert.False(File.Exists(Path.Combine(directory, "escape.txt")));
    }

    [Fact]
    public async Task InstallsNestedCatalogEntry()
    {
        var package = CreatePackage("licenses/notice.txt", true);
        await FfmpegToolService.InstallArchiveAsync(package, Archive, Root, CancellationToken.None);

        string installed = Assert.Single(Directory.EnumerateDirectories(Root));
        Assert.Equal("licenses/notice.txt", File.ReadAllText(Path.Combine(installed, "licenses", "notice.txt")));
    }

    private FfmpegPackage CreatePackage(string entryName, bool inCatalog)
    {
        string suffix = OperatingSystem.IsWindows() ? ".exe" : "";
        var package = new FfmpegPackage
        {
            Rid = OperatingSystem.IsWindows() ? "win-x64" : "linux-x64",
            Version = "9.0.2",
            Url = "https://github.com/Angel2mp3/AudioAuditor/releases/download/V3.0.0/test.zip"
        };
        using (var zip = ZipFile.Open(Archive, ZipArchiveMode.Create))
        {
            foreach (string name in new[] { "ffmpeg" + suffix, "ffprobe" + suffix, "NOTICE.txt", entryName })
            {
                byte[] data = System.Text.Encoding.UTF8.GetBytes(name);
                using var output = zip.CreateEntry(name).Open();
                output.Write(data);
                if (inCatalog || name != entryName)
                    package.Files.Add(name, Convert.ToHexString(SHA256.HashData(data)));
            }
        }
        // Pin the complete fixture so a checksum mismatch cannot mask a path validation failure.
        byte[] archive = File.ReadAllBytes(Archive);
        package.Bytes = archive.Length;
        package.Sha256 = Convert.ToHexString(SHA256.HashData(archive));
        return package;
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
