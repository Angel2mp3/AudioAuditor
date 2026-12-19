using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

public static class AudioDefectPreferences
{
    public static bool Enabled => OptionsBool.Parse(GuidanceState.Read("AudioDefectsEnabled"), false);
    public static AudioDefectSensitivity Sensitivity => Enum.TryParse<AudioDefectSensitivity>(GuidanceState.Read("AudioDefectSensitivity"), out var value)
        && Enum.IsDefined(value) ? value : AudioDefectSensitivity.Conservative;

    public static void Save(bool enabled, AudioDefectSensitivity sensitivity)
    {
        if (!Enum.IsDefined(sensitivity)) throw new ArgumentOutOfRangeException(nameof(sensitivity));
        OptionsFileStore.Merge(GuidanceState.OptionsPath, new Dictionary<string, string?>
        {
            ["AudioDefectsEnabled"] = OptionsBool.Format(enabled), ["AudioDefectSensitivity"] = sensitivity.ToString()
        });
    }
}
