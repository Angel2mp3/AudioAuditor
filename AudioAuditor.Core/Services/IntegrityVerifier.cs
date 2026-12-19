namespace AudioQualityChecker.Services;

/// <summary>Compatibility entry points for callers built against earlier Core releases.</summary>
public static class IntegrityVerifier
{
    public static (bool isTampered, string? reason) Verify() => (false, null);
    public static bool QuickCheck() => false;
    public static string GetWarningMessage() => string.Empty;
}
