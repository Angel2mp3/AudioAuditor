using System.Runtime.CompilerServices;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace AudioAuditor.Core.Tests;

internal static class PublicEnvironment
{
    internal static string SettingsDirectory { get; } = Path.Combine(Path.GetTempPath(), "audioauditor-regression-" + Guid.NewGuid().ToString("N"));

    [ModuleInitializer]
    internal static void Initialize()
    {
        Directory.CreateDirectory(SettingsDirectory);
        Environment.SetEnvironmentVariable("AUDIOAUDITOR_SETTINGS_DIR", SettingsDirectory);
    }
}
