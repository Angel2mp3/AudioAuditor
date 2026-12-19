using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

public sealed class StateStoreTests
{
    [Fact]
    public void StartupMarksOversizeCacheAsSkippedAndPublishesNoEntries()
    {
        Assert.Equal(PublicEnvironment.SettingsDirectory, AppPaths.AppDataDirectory);
        Assert.True(ScanCacheService.TryClear());
        string path = Path.Combine(PublicEnvironment.SettingsDirectory, "scan_cache.json.gz");
        using (var file = new FileStream(path, FileMode.Create, FileAccess.Write))
        {
            file.Write([0x1F, 0x8B]);
            file.SetLength(20 * 1024 * 1024 + 1);
        }
        try
        {
            ScanCacheService.EnsureLoaded();
            Assert.True(ScanCacheService.CacheSkipped);
            Assert.Equal(0, ScanCacheService.EntryCount);
        }
        finally { Assert.True(ScanCacheService.TryClear()); }
    }

    [Fact]
    public void DismissalAndIntegrityOptionsPreserveOtherPreferences()
    {
        OptionsFileStore.Merge(GuidanceState.OptionsPath, new Dictionary<string, string?>
        {
            ["OfflineModeEnabled"] = "True", ["StatsCollectionEnabled"] = "False", ["UnrecognizedSetting"] = "keep"
        });
        GuidanceState.MarkSeen(GuidanceMode.FirstRun);
        GuidanceState.SetIntegrityEnabled(true);
        Assert.Equal(GuidanceState.TutorialRevision, GuidanceState.ReadRevision("OnboardingRevisionSeen"));
        Assert.Equal(GuidanceState.HighlightsRevision, GuidanceState.ReadRevision("WhatsNewRevisionSeen"));
        Assert.True(GuidanceState.IntegrityEnabled);
        Assert.Equal("True", GuidanceState.Read("OfflineModeEnabled"));
        Assert.Equal("False", GuidanceState.Read("StatsCollectionEnabled"));
        Assert.Equal("keep", GuidanceState.Read("UnrecognizedSetting"));
        GuidanceState.SetIntegrityEnabled(false);
        AudioDefectPreferences.Save(true, AudioQualityChecker.Models.AudioDefectSensitivity.Sensitive);
        Assert.True(AudioDefectPreferences.Enabled);
        Assert.Equal(AudioQualityChecker.Models.AudioDefectSensitivity.Sensitive, AudioDefectPreferences.Sensitivity);
        Assert.Equal("True", GuidanceState.Read("AudioDefectsEnabled"));
        Assert.Equal("keep", GuidanceState.Read("UnrecognizedSetting"));
        AudioDefectPreferences.Save(false, AudioQualityChecker.Models.AudioDefectSensitivity.Conservative);
    }
}
