using AudioQualityChecker;
using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

[Collection("Update release state")]
// Fake probes keep network-path tests independent of reachable shares.
public sealed class PlaylistAccessTests
{
    // macOS temporary paths can start with a symlink such as /var. Local playlist
    // fixtures need the physical path because the reader rejects linked ancestors.
    private static DirectoryInfo CreatePlaylistDirectory(string prefix)
    {
        static DirectoryInfo PhysicalPath(DirectoryInfo directory)
        {
            if (OperatingSystem.IsWindows() || directory.Parent is not { } parent) return directory;
            var child = new DirectoryInfo(Path.Combine(PhysicalPath(parent).FullName, directory.Name));
            return child.ResolveLinkTarget(true) as DirectoryInfo ?? child;
        }

        var root = PhysicalPath(new DirectoryInfo(Path.GetTempPath()));
        return root.CreateSubdirectory(prefix + Guid.NewGuid().ToString("N"));
    }

    [Theory]
    [InlineData(@"\\server.invalid\music\song.flac")]
    [InlineData("//server.invalid/music/song.flac")]
    [InlineData("file://server.invalid/music/song.flac")]
    [InlineData(@"\\?\UNC\server.invalid\music\song.flac")]
    [InlineData(@"\\.\pipe\song.flac")]
    [InlineData(@"C:\music\NUL.flac")]
    public void DefaultPolicyRejectsNetworkAndDevicePathsBeforeAnyProbe(string entry)
    {
        int probes = 0;
        var access = new PlaylistAudioAccess(null, null, _ => { probes++; return true; }, _ => { probes++; return true; });
        Assert.Null(access.Resolve(Path.Combine(Path.GetTempPath(), "list.m3u"), entry, Path.GetTempPath()));
        Assert.Equal(0, probes);
    }

    [Fact]
    public void ApprovalIsScopedToPlaylistShareAndSessionAndOfflineOverridesIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        bool previous = AudioAuditorSettings.OfflineMode;
        try
        {
            AudioAuditorSettings.OfflineMode = false;
            int approvals = 0, probes = 0;
            var access = new PlaylistAudioAccess((_, _) => ++approvals == 1, null, _ => { probes++; return true; }, _ => true);
            string first = Path.Combine(Path.GetTempPath(), "first.m3u"), second = Path.Combine(Path.GetTempPath(), "second.m3u");
            Assert.NotNull(access.Resolve(first, @"\\server.invalid\music\a.flac", Path.GetTempPath()));
            Assert.NotNull(access.Resolve(first, "//SERVER.INVALID/music/b.flac", Path.GetTempPath()));
            Assert.Equal(1, approvals);
            Assert.Null(access.Resolve(second, @"\\server.invalid\music\a.flac", Path.GetTempPath()));
            Assert.Null(access.Resolve(first, @"\\server.invalid\other\a.flac", Path.GetTempPath()));
            int before = probes;
            AudioAuditorSettings.OfflineMode = true;
            Assert.Null(access.Resolve(first, @"\\server.invalid\music\a.flac", Path.GetTempPath()));
            Assert.Equal(before, probes);
        }
        finally { AudioAuditorSettings.OfflineMode = previous; }
    }

    [Fact]
    public void ReparseAncestorRejectionPreventsTheFileProbe()
    {
        int probes = 0;
        var access = new PlaylistAudioAccess(null, null, _ => { probes++; return true; }, _ => false);
        Assert.Null(access.Resolve(Path.Combine(Path.GetTempPath(), "list.m3u"), "song.flac", Path.GetTempPath()));
        Assert.Equal(0, probes);
    }

    [Fact]
    public void LocalPathsAndFileUrisResolveToTheSameTrack()
    {
        var directory = CreatePlaylistDirectory("aa-local-");
        try
        {
            string playlist = Path.Combine(directory.FullName, "list.m3u");
            string song = Path.Combine(directory.FullName, "Sample Song.flac");
            File.WriteAllText(song, "fixture");
            var access = new PlaylistAudioAccess();
            foreach (string entry in new[] { Path.GetFileName(song), song, new Uri(song).AbsoluteUri })
                Assert.Equal(song, access.Resolve(playlist, entry, directory.FullName));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void NestedPlaylistsResolveLocalEntriesAndStopCycles()
    {
        string directory = CreatePlaylistDirectory("aa-playlist-").FullName;
        try
        {
            string first = Path.Combine(directory, "first.m3u"), second = Path.Combine(directory, "second.pls"), song = Path.Combine(directory, "song.flac");
            File.WriteAllText(song, "fixture");
            File.WriteAllText(first, "second.pls\n");
            File.WriteAllText(second, "[playlist]\nFile1=first.m3u\nFile2=song.flac\n");
            Assert.Equal([song], FileSourceExpander.ExpandPlaylists([first]));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void SessionFallbackKeepsSavedAudioWhenRootIsMissingOrUnreadable()
    {
        var directory = CreatePlaylistDirectory("aa-session-");
        try
        {
            string first = Path.Combine(directory.FullName, "first.flac");
            string second = Path.Combine(directory.FullName, "second.flac");
            string playlist = Path.Combine(directory.FullName, "saved.m3u");
            string missing = Path.Combine(directory.FullName, "missing");
            File.WriteAllText(first, "fixture");
            File.WriteAllText(second, "fixture");
            File.WriteAllText(playlist, "first.flac\nmissing-entry.flac\n");

            FileDiscoveryResult Restore(params string[] roots) => FileSourceExpander.DiscoverSessionSources(
                roots, [second, first, second], default, null, null, new PlaylistAudioAccess());

            // A missing entry does not make an otherwise readable playlist unavailable.
            Assert.Equal([first], Restore(playlist).Files);
            Assert.Equal([first], Restore(missing, playlist).Files);
            Assert.Equal([second, first], Restore().Files);
            Assert.Equal([missing, playlist], Restore(missing, playlist).Roots);
            using (File.Open(playlist, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.Equal([second, first], Restore(playlist).Files);
            File.Delete(playlist);
            Assert.Equal([second, first], Restore(playlist).Files);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void MixedSessionRestoresOnlyPathsOwnedByFailedRoots()
    {
        var directory = Directory.CreateTempSubdirectory("aa-mixed-session-");
        try
        {
            string healthy = Path.Combine(directory.FullName, "healthy");
            string failed = Path.Combine(directory.FullName, "offline");
            string prefix = Path.Combine(directory.FullName, "offline-other");
            Directory.CreateDirectory(healthy);
            string current = Path.Combine(healthy, "current.flac");
            File.WriteAllText(current, "fixture");
            string recovered = Path.Combine(failed, "saved.flac");
            string ambiguous = Path.Combine(prefix, "other.flac");
            // Model a saved file accessible after its root failed discovery.
            var access = new PlaylistAudioAccess(null, null, _ => true, _ => true);
            var result = FileSourceExpander.DiscoverSessionSources(
                [healthy, failed, Path.Combine(healthy, "missing")],
                [ambiguous, Path.Combine(healthy, "missing", "stale.flac"), recovered],
                default, null, null, access);
            Assert.Equal([current, recovered], result.Files);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void SessionFallbackRequiresNetworkApprovalBeforeProbingSavedAudio()
    {
        if (!OperatingSystem.IsWindows()) return;
        bool previous = AudioAuditorSettings.OfflineMode;
        try
        {
            AudioAuditorSettings.OfflineMode = false;
            int approvals = 0, probes = 0;
            var access = new PlaylistAudioAccess((_, _) => { approvals++; return false; }, null,
                _ => { probes++; return true; }, _ => { probes++; return true; });
            var result = FileSourceExpander.DiscoverSessionSources([], [@"\\server.invalid\music\saved.flac"],
                default, null, null, access);
            Assert.Empty(result.Files);
            Assert.Equal(1, approvals);
            Assert.Equal(0, probes);
        }
        finally { AudioAuditorSettings.OfflineMode = previous; }
    }
}
