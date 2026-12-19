using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

public static partial class ThemeManager
{
    private static bool _audioDefectsEnabled = AudioDefectPreferences.Enabled;
    private static AudioDefectSensitivity _audioDefectSensitivity = AudioDefectPreferences.Sensitivity;
    public static bool AudioDefectsEnabled
    {
        get => _audioDefectsEnabled;
        set
        {
            AudioDefectPreferences.Save(value, _audioDefectSensitivity);
            _audioDefectsEnabled = value;
            BumpSettingsRevision();
        }
    }
    public static AudioDefectSensitivity AudioDefectSensitivity
    {
        get => _audioDefectSensitivity;
        set
        {
            AudioDefectPreferences.Save(_audioDefectsEnabled, value);
            _audioDefectSensitivity = value;
            BumpSettingsRevision();
        }
    }
}
