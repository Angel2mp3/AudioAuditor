namespace AudioQualityChecker.Services;

public static partial class ThemeManager
{
    private static bool _integrityVerificationEnabled = GuidanceState.IntegrityEnabled;
    public static bool IntegrityVerificationEnabled
    {
        get => _integrityVerificationEnabled;
        set
        {
            GuidanceState.SetIntegrityEnabled(value);
            _integrityVerificationEnabled = value;
            BumpSettingsRevision();
        }
    }
}
