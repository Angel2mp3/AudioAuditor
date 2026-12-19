using AudioQualityChecker;
using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

public sealed class LocalStatsTests
{
    [Fact]
    public async Task KeepsExactlyTheLatestEventsAndDoesNotRepublishResetHistory()
    {
        bool previous = AudioAuditorSettings.StatsCollectionEnabled;
        string path = AppPaths.AppDataPath("stats.json.gz");
        try
        {
            AudioAuditorSettings.StatsCollectionEnabled = false;
            LocalStatsCollector.RecordScan(1, 1);
            LocalStatsCollector.Flush();
            Assert.False(File.Exists(path));

            AudioAuditorSettings.StatsCollectionEnabled = true;
            for (int i = 1; i <= 150_000; i++) LocalStatsCollector.RecordScan(i, i);
            var writing = Task.Run(LocalStatsCollector.Flush);
            LocalStatsCollector.RecordScan(150_001, 150_001);
            await writing;
            LocalStatsCollector.Flush();

            var snapshot = LocalStatsCollector.GetSnapshot();
            Assert.Equal(150_001, snapshot.ScanSessionCount);
            Assert.Equal(100_000, snapshot.ScanEvents.Count);
            Assert.Equal(50_002, snapshot.ScanEvents[0].FileCount);
            Assert.Equal(150_001, snapshot.ScanEvents[^1].FileCount);
            Assert.Equal(150_001, CompressedJsonStore.Load<StatsData>(path)!.ScanEvents[^1].FileCount);

            LocalStatsCollector.RecordScan(1, 1);
            writing = Task.Run(LocalStatsCollector.Flush);
            LocalStatsCollector.Reset();
            await writing;
            Assert.Empty(CompressedJsonStore.Load<StatsData>(path)!.ScanEvents);
        }
        finally { AudioAuditorSettings.StatsCollectionEnabled = previous; }
    }
}
