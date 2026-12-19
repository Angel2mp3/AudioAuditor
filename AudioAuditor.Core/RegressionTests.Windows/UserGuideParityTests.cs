using System.Reflection;
using System.Text.Json;
using AudioQualityChecker;

namespace AudioAuditor.Windows.RegressionTests;

public sealed class UserGuideParityTests
{
    [Fact]
    public void GuiAndCliUseIdenticalTopicsSectionsAndGeneratedShortcuts()
    {
        const string name = "AudioQualityChecker.Services.UserGuideCatalog";
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var gui = typeof(MainWindow).Assembly.GetType(name)!;
        var cli = Assembly.Load("AudioAuditorCLI").GetType(name)!;
        string Topics(Type catalog) => JsonSerializer.Serialize(catalog.GetField("Topics", flags)!.GetValue(null));
        Assert.Equal(Topics(gui), Topics(cli));
        foreach (string query in new[] { "", "bpm tempo", "damaged", "watermark", "hotkey", "zzzz-no-such-topic" })
            Assert.Equal(JsonSerializer.Serialize(gui.GetMethod("Search", flags)!.Invoke(null, [query])),
                JsonSerializer.Serialize(cli.GetMethod("Search", flags)!.Invoke(null, [query])));
    }
}
