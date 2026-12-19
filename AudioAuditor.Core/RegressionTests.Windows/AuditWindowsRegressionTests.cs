using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Text.Json;
using AudioQualityChecker;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioAuditor.Windows.RegressionTests;

public sealed class AuditWindowsRegressionTests
{
    [Fact]
    public void QueueConsumesOnlyTheCorruptPrefixAndExpectedTrack()
    {
        var first = Row("first.wav");
        var second = Row("second.wav");
        var corrupt = Row("corrupt.wav", AudioStatus.Corrupt);
        var queue = new ObservableCollection<AudioFileInfo> { corrupt, corrupt, first, second, first };
        Assert.Null(MainWindow.ConsumePlayableQueueHead(queue, second));
        Assert.Equal(new[] { corrupt, corrupt, first, second, first }, queue);
        Assert.Same(first, MainWindow.ConsumePlayableQueueHead(queue, first));
        Assert.Equal(new[] { second, first }, queue);
        queue.Insert(0, corrupt);
        Assert.Same(second, MainWindow.ConsumePlayableQueueHead(queue));
        Assert.Same(first, Assert.Single(queue));
        queue[0] = corrupt;
        Assert.Null(MainWindow.ConsumePlayableQueueHead(queue));
        Assert.Empty(queue);
    }

    [Fact]
    public void PreparedGaplessTrackIsConsumedAfterReorderingByReference()
    {
        var expected = Row("prepared.wav");
        var samePath = Row(expected.FilePath);
        var other = Row("moved-first.wav");
        var queue = new ObservableCollection<AudioFileInfo> { expected, other, samePath };
        queue.Move(1, 0);
        Assert.Same(expected, MainWindow.ConsumePreparedQueueTrack(queue, expected));
        Assert.Equal(new[] { other, samePath }, queue);
        Assert.Null(MainWindow.ConsumePreparedQueueTrack(queue, expected));
    }

    [Fact]
    public void ChangingAFileTagTargetCancelsTheCapturedOperation()
    {
        var row = Row("original.wav");
        using var operation = new FileTagOperation([row]);
        Assert.Equal("original.wav", Assert.Single(operation.Targets).Path);
        row.FilePath = "renamed.wav";
        Assert.True(operation.Token.IsCancellationRequested);
        Assert.Throws<OperationCanceledException>(() =>
            FileTagOperation.WriteMatch("original.wav", new AcoustIdResult { Title = "Match" }, operation.Token));
    }

    [Fact]
    public void SequentialAdvanceSkipsCorruptRowsAndWrapsOnlyWhenRequested()
    {
        var first = Row("first.wav");
        var second = Row("second.wav");
        var corrupt = Row("corrupt.wav", AudioStatus.Corrupt);
        AudioFileInfo[] rows = [first, corrupt, corrupt, second, corrupt];
        Assert.Same(second, MainWindow.FindNextSequentialTrack(rows, 0, wrap: false));
        Assert.Null(MainWindow.FindNextSequentialTrack(rows, 3, wrap: false));
        Assert.Same(first, MainWindow.FindNextSequentialTrack(rows, 3, wrap: true));
        Assert.Null(MainWindow.FindNextSequentialTrack([corrupt, corrupt], 0, wrap: true));
    }

    [Fact]
    public void MoveAndRenameUpdateQueuedCopiesAndPersistFavoriteOrder() => WindowTestHost.Run(async () =>
    {
        var sourceDir = Directory.CreateTempSubdirectory("aa-audit-move-");
        string? separateVolume = Environment.GetEnvironmentVariable("AUDIOAUDITOR_TEST_MOVE_DESTINATION");
        string destination = Path.Combine(separateVolume ?? sourceDir.FullName, "aa-move-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(destination);
        var main = new MainWindow();
        var before = Row(Path.Combine(sourceDir.FullName, "before.wav"));
        var file = Row(Path.Combine(sourceDir.FullName, "file.wav"));
        var after = Row(Path.Combine(sourceDir.FullName, "after.wav"));
        var copy = Row(file.FilePath);
        var stale = Row(Path.Combine(destination, "file.wav"));
        FavoritesService.ToggleRange([before, file, after, stale]);
        try
        {
            var queue = (ObservableCollection<AudioFileInfo>)typeof(MainWindow)
                .GetField("_queue", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;
            queue.Add(copy);
            queue.Add(file);
            await File.WriteAllTextAsync(file.FilePath, "source");
            await File.WriteAllTextAsync(stale.FilePath, "destination");
            Assert.Equal(RenameOutcome.TargetExists, MainWindow.MoveFileToFolder(file.FilePath, stale.FilePath));
            Assert.Equal("source", await File.ReadAllTextAsync(file.FilePath));
            Assert.Equal("destination", await File.ReadAllTextAsync(stale.FilePath));
            File.Delete(stale.FilePath);
            long sourceLength = new FileInfo(file.FilePath).Length;
            if (separateVolume != null)
            {
                Assert.NotEqual(Path.GetPathRoot(file.FilePath), Path.GetPathRoot(stale.FilePath));
                using var source = File.OpenWrite(file.FilePath);
                sourceLength = 128 * 1024 * 1024;
                source.SetLength(sourceLength);
            }

            var move = Task.Run(() => MainWindow.MoveFileToFolder(file.FilePath, stale.FilePath));
            bool movingDuringDispatcherWork = await main.Dispatcher.InvokeAsync(() => !move.IsCompleted);
            if (separateVolume != null) Assert.True(movingDuringDispatcherWork);
            Assert.Equal(RenameOutcome.Renamed, await move);
            Assert.Equal(sourceLength, new FileInfo(stale.FilePath).Length);
            var change = main.ApplyAudioPathChange(file, stale.FilePath);
            Assert.False(File.Exists(change.Source));
            Assert.All(queue, row =>
            {
                Assert.Equal(stale.FilePath, row.FilePath);
                Assert.Equal("file.wav", row.FileName);
                Assert.Equal(destination, row.FolderPath);
            });

            string renamed = Path.Combine(destination, "FILE.wav");
            Assert.Equal(RenameOutcome.Renamed, FileRenamer.Rename(file.FilePath, renamed));
            FavoritesService.MigratePaths([change, main.ApplyAudioPathChange(file, renamed)]);
            Assert.Equal(new[] { before.FilePath, renamed, after.FilePath },
                FavoritesService.GetAll().Where(row => row.FilePath.StartsWith(sourceDir.FullName, StringComparison.OrdinalIgnoreCase)
                    || row.FilePath.StartsWith(destination, StringComparison.OrdinalIgnoreCase)).Select(row => row.FilePath));
            using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(AppPaths.AppDataDirectory, "favorites.json")));
            var stored = saved.RootElement.EnumerateArray().Where(entry => string.Equals(
                entry.GetProperty("FilePath").GetString(), renamed, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(renamed, Assert.Single(stored).GetProperty("FilePath").GetString());

            Assert.ThrowsAny<IOException>(() => MainWindow.MoveFileToFolder(change.Source, Path.Combine(destination, "missing.wav")));
            Assert.All(queue, row => Assert.Equal(renamed, row.FilePath));
        }
        finally
        {
            FavoritesService.ToggleRange([before, after, file]);
            main.Close();
            if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
            sourceDir.Delete(recursive: true);
        }
    });

    [Fact]
    public async Task SpectrogramExportBoundsWorkersAndStopsSchedulingOnCancellation()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var allWorkersEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int entered = 0;
        var export = MainWindow.RunSpectrogramExportWorkers(50_000, 6, cancellation.Token, async (_, token) =>
        {
            if (Interlocked.Increment(ref entered) == 3) allWorkersEntered.SetResult();
            await release.Task.WaitAsync(token);
        });
        try
        {
            await allWorkersEntered.Task.WaitAsync(cancellation.Token);
            Assert.Equal(3, Volatile.Read(ref entered));
        }
        finally { cancellation.Cancel(); release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export);
        Assert.Equal(3, entered);

        int completed = 0;
        await MainWindow.RunSpectrogramExportWorkers(501, 0, default, (_, _) =>
        {
            Interlocked.Increment(ref completed);
            return ValueTask.CompletedTask;
        });
        Assert.Equal(501, completed);
    }

    private static AudioFileInfo Row(string path, AudioStatus status = AudioStatus.Valid) =>
        new() { FilePath = path, FileName = Path.GetFileName(path), Status = status };
}
