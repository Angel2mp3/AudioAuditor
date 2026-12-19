using System.IO;
using System.Reflection;
using AudioQualityChecker.Services;

namespace AudioAuditor.Windows.RegressionTests;

/// <summary>
/// Opens a complete v2.0 settings file, in which every value is something other than the default,
/// and checks that nothing changes except what version 3.0 changes on purpose.
/// </summary>
public sealed class SettingsFromV2Tests
{
    // Every entry is a change a person who updates will notice. Add one only if that is the intent.
    private static readonly Dictionary<string, string?> Intended = new()
    {
        ["DefaultAiDetectionEnabled"] = "False", // local AI detection is now something to turn on
        ["ScanCacheEnabled"] = "True",           // rescans reuse earlier results
        ["SHLabsAiDetection"] = null,            // the service is gone
        ["SHLabsPrivacyAccepted"] = null,
        // Columns that did not exist in 2.0 start hidden; the ones hidden before stay hidden.
        ["HiddenColumns"] = "8D,Audio Defects,BPM,Clipping,DR,Date Created,HDCD,Integrity,LRA,MQA,PLR,Path"
    };

    [Fact]
    public void UpdatingFromV2KeepsEverySetting() => WindowTestHost.Run(() =>
    {
        string options = Path.Combine(Environment.GetEnvironmentVariable("AUDIOAUDITOR_SETTINGS_DIR")!, "options.txt");
        ThemeManager.SavePlayOptions();
        byte[] before = File.ReadAllBytes(options);
        try
        {
            string fixture = Path.Combine(AppContext.BaseDirectory, "v2.0-options.txt");
            var old = Read(fixture);
            Assert.True(old.Count > 250, "the v2.0 settings file is incomplete");
            File.Copy(fixture, options, overwrite: true);
            for (int start = 1; start <= 2; start++) // the second start must not undo anything either
            {
                Load();
                ThemeManager.SavePlayOptions();
                var now = Read(options);
                var changed = old.Where(pair => now.GetValueOrDefault(pair.Key) != pair.Value)
                    .ToDictionary(pair => pair.Key, pair => now.GetValueOrDefault(pair.Key));
                Assert.True(Describe(Intended) == Describe(changed),
                    $"Start {start} changed these settings:\n{Describe(changed)}\n\nOnly these may change:\n{Describe(Intended)}");
            }
        }
        finally { File.WriteAllBytes(options, before); Load(); }
        return Task.CompletedTask;
    }, TimeSpan.FromMinutes(1));

    private static void Load() =>
        typeof(ThemeManager).GetMethod("LoadPlayOptions", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
    private static Dictionary<string, string> Read(string path) => File.ReadAllLines(path)
        .Select(line => line.Split('=', 2)).Where(parts => parts.Length == 2)
        .ToDictionary(parts => parts[0], parts => parts[0] is "HiddenColumns" or "UserShownColumns"
            ? string.Join(",", parts[1].Split(',').Order(StringComparer.Ordinal)) : parts[1]); // the order means nothing there
    private static string Describe(Dictionary<string, string?> settings) =>
        string.Join("\n", settings.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value ?? "(removed)"}"));
}
