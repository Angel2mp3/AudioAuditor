using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

/// <summary>Updating or restarting must never change a Now Playing setting the user has.</summary>
public sealed class NowPlayingSettingsUpdateTests : IDisposable
{
    private readonly List<KeyValuePair<string, string?>> _before = NowPlayingSettings.SaveEntries().ToList();
    private readonly string _directory = Directory.CreateTempSubdirectory("np-update-").FullName;
    private string OptionsPath => Path.Combine(_directory, "options.txt");

    public void Dispose()
    {
        Load(_before);
        Directory.Delete(_directory, true);
    }

    private static void Load(IEnumerable<KeyValuePair<string, string?>> entries)
    {
        var seen = new NowPlayingSettings.LayoutSeen();
        foreach (var (key, value) in entries) NowPlayingSettings.TryLoad(key, value ?? "", ref seen);
        NowPlayingSettings.ApplyPostLoadMigrations(in seen);
    }

    /// <summary>The value the app starts with, read from a second copy of the code no other test has changed.</summary>
    private static object? FreshDefault(string name)
    {
        var copy = new System.Runtime.Loader.AssemblyLoadContext("fresh settings", isCollectible: true);
        try
        {
            return copy.LoadFromAssemblyPath(typeof(NowPlayingSettings).Assembly.Location)
                .GetType(typeof(NowPlayingSettings).FullName!)!.GetProperty(name)!.GetValue(null);
        }
        finally { copy.Unload(); }
    }

    private static string? Saved(string key) => NowPlayingSettings.SaveEntries().Last(entry => entry.Key == key).Value;

    [Fact]
    public void EverySettingSurvivesARestart()
    {
        // One of these is a valid, different value for every kind of setting the store holds.
        string[] candidates = ["False", "True", "Blur", "Orbit", "Circle", "Rounded", "Snow", "Text", "Classic",
            "Wave", "LRCLIB", "es", "eq,queue", "C:\\Pictures\\sample.png", "0", "1", "5", "20", "150", "0.45", "1.35"];
        var stuck = new List<string>();
        foreach (var (key, current) in _before)
        {
            bool survived = false;
            foreach (string candidate in candidates.Where(value => value != current))
            {
                Load([.. _before, new(key, candidate)]);
                if (Saved(key) != candidate) continue;
                var written = NowPlayingSettings.SaveEntries().ToList();
                Load(_before);
                Load(written);
                survived = Saved(key) == candidate;
                if (survived) break;
            }
            if (!survived) stuck.Add(key);
            Load(_before);
        }
        Assert.Empty(stuck);
    }

    [Theory]
    [InlineData("NpVisualizerStyle", "0,1,2,3,4,5")]
    [InlineData("MiniVisualizerStyle", "0,1,2,3,4")]
    [InlineData("NpVizPlacement", "0,1")]
    [InlineData("NpLyricMode", "Standard,Blur")]
    [InlineData("NpGlowMotionMode", "Swirl,LinearLR,LinearRL,Random,DiagonalSweep,Orbit,ColorDrift")]
    [InlineData("NpBackgroundAnimationMode", "Off,Stars,Rain,Snow,Leaves,Underwater")]
    [InlineData("NpCoverShapeMode", "Default,Rounded,Circle")]
    [InlineData("NpToolbarPreset", "Compact,Balanced,Classic,Custom")]
    [InlineData("NpLyricSource", "Auto,LrcFile,Embedded,LrcLib,Netease")]
    [InlineData("NpTranslateFrom", "auto,ja,es")]
    [InlineData("NpTranslateTo", "en,de,pt")]
    [InlineData("ShowMiniPlayerButton", "True,False")]
    public void EveryChoiceOnScreenSurvivesARestart(string key, string choices)
    {
        foreach (string choice in choices.Split(','))
        {
            Load([.. _before, new(key, choice)]);
            Assert.Equal(choice, Saved(key));
        }
    }

    [Theory]
    [InlineData("", "", "", "Classic")]
    [InlineData("eq,queue", "", "", "Custom")]
    [InlineData("", "visualizer", "", "Custom")]
    [InlineData("", "", "t_next,t_play,t_prev", "Custom")]
    public void UpdatingKeepsTheToolbarTheUserHad(string order, string hidden, string transport, string expected)
    {
        var old = new Dictionary<string, string?>
        {
            ["AutoPlayNext"] = "True", ["NpButtonOrder"] = order, ["NpButtonHidden"] = hidden,
            ["NpTransportOrder"] = transport, ["NpVisualizerEnabled"] = "False", ["NpColorMatchEnabled"] = "False"
        };
        OptionsFileStore.Merge(OptionsPath, old);
        NowPlayingSettings.NpVisualizerEnabled = NowPlayingSettings.NpColorMatchEnabled = false;
        NowPlayingSettings.ApplyStartingChoices(OptionsPath);

        Assert.Equal(expected, NowPlayingSettings.NpToolbarPreset);
        Assert.False(NowPlayingSettings.NpVisualizerEnabled);
        Assert.False(NowPlayingSettings.NpColorMatchEnabled);
        string text = File.ReadAllText(OptionsPath);
        Assert.Contains("NpToolbarPreset=" + expected, text);
        foreach (var (key, value) in old) Assert.Contains(key + "=" + value, text);
        // v2.0 showed every button that wasn't hidden by hand.
        Assert.Equal(hidden.Length == 0 ? [] : [hidden], NpToolbarPresets.Hidden(expected, ["eq", "queue", "visualizer"], hidden));
    }

    [Theory]
    [InlineData("Compact")] [InlineData("Balanced")] [InlineData("Classic")] [InlineData("Custom")]
    public void AChosenToolbarIsNeverReplaced(string preset)
    {
        OptionsFileStore.Merge(OptionsPath, new Dictionary<string, string?> { ["AutoPlayNext"] = "True", ["NpToolbarPreset"] = preset });
        NowPlayingSettings.NpToolbarPreset = preset;
        NowPlayingSettings.ApplyStartingChoices(OptionsPath);
        NowPlayingSettings.ApplyStartingChoices(OptionsPath);
        Assert.Equal(preset, NowPlayingSettings.NpToolbarPreset);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The command-line tool can create the file before the app is ever opened.
    public void ANewUserStartsWithColorMatchGlowAndVisualizer(bool commandLineRanFirst)
    {
        if (commandLineRanFirst)
            OptionsFileStore.Merge(OptionsPath, new Dictionary<string, string?> { ["ScanCacheEnabled"] = "True" });
        NowPlayingSettings.NpVisualizerEnabled = NowPlayingSettings.NpColorMatchEnabled = false;
        NowPlayingSettings.ApplyStartingChoices(OptionsPath);
        Assert.True(NowPlayingSettings.NpVisualizerEnabled);
        Assert.True(NowPlayingSettings.NpColorMatchEnabled);
        Assert.True((bool)FreshDefault(nameof(NowPlayingSettings.NpCoverGlowMotionEnabled))!);
        Assert.True((double)FreshDefault(nameof(NowPlayingSettings.NpCoverGlowSize))! > 0);
        Assert.Equal("Balanced", NowPlayingSettings.NpToolbarPreset);

        // Turning them off must stick, even if nothing else was ever saved.
        OptionsFileStore.Merge(OptionsPath, new Dictionary<string, string?> { ["NpVisualizerEnabled"] = "False", ["NpColorMatchEnabled"] = "False" });
        NowPlayingSettings.NpVisualizerEnabled = NowPlayingSettings.NpColorMatchEnabled = false;
        NowPlayingSettings.ApplyStartingChoices(OptionsPath);
        Assert.False(NowPlayingSettings.NpVisualizerEnabled);
        Assert.False(NowPlayingSettings.NpColorMatchEnabled);
    }
}
