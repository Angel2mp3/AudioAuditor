using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI;

partial class Program
{
    static bool RequestedDefectsIncomplete(AnalysisSettingsSnapshot settings, IEnumerable<AudioFileInfo> rows) =>
        settings.EnableAudioDefects && rows.Any(row => row.AudioDefects?.Status is not
            (AudioDefectStatus.NoSuspectedDefects or AudioDefectStatus.SuspectedDefects));

    static bool TryParseDefectSensitivity(string[] args, ref int index, ref AnalysisSettingsSnapshot settings, out string? error)
    {
        error = null;
        if (!args[index].Equals("--defect-sensitivity", StringComparison.OrdinalIgnoreCase)) return false;
        if (++index >= args.Length || !(args[index].Equals("conservative", StringComparison.OrdinalIgnoreCase)
            || args[index].Equals("sensitive", StringComparison.OrdinalIgnoreCase)))
        { error = "Use --defect-sensitivity conservative|sensitive."; return true; }
        settings = settings with { AudioDefectSensitivity = Enum.Parse<AudioDefectSensitivity>(args[index], true) };
        return true;
    }
}
