using System;
using System.Collections.Generic;
using System.IO;

namespace AudioQualityChecker.Services;

public static partial class ThemeManager
{
    internal static event Action? SurroundColumnRevealed;

    internal static void RevealSurroundColumn()
    {
        var hidden = ParseHiddenColumns(HiddenColumns);
        hidden.Remove("TrueHD");
        HiddenColumns = FormatHiddenColumns(hidden);
        SurroundColumnRevealed?.Invoke();
    }

    internal static void MigrateEightDColumn()
    {
        if (OptionsBool.Parse(GuidanceState.Read("EightDColumnMerged"), false)) return;
        try
        {
            if (EightDDetectionEnabled) RevealSurroundColumn();
            OptionsFileStore.Merge(OptionsFile, new Dictionary<string, string?>
            {
                ["EightDColumnMerged"] = OptionsBool.Format(true),
                ["HiddenColumns"] = HiddenColumns
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (CrashLoggingEnabled) LocalCrashLogger.Write(ex, "Column migration");
        }
    }
}
