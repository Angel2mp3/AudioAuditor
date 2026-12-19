using System;

namespace AudioQualityChecker.Services;

public static partial class ThemeManager
{
    private static void ApplyScanCacheDefaultsMigration()
    {
        try { ScanCacheEnabled = ScanCacheDefaultsMigration.Apply(OptionsFile, ScanCacheEnabled); }
        catch (Exception ex) { if (CrashLoggingEnabled) LocalCrashLogger.Write(ex); }
    }
}
