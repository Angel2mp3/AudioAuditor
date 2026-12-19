using System.Globalization;

namespace AudioQualityChecker.Services;

public enum GuidanceMode { None, FirstRun, Update }

public static class GuidanceState
{
    public const int TutorialRevision = 1;
    public const int HighlightsRevision = 2;

    public static GuidanceMode Select(bool firstLaunchComplete, int tutorialSeen, int highlightsSeen) =>
        !firstLaunchComplete && tutorialSeen < TutorialRevision ? GuidanceMode.FirstRun
            : highlightsSeen < HighlightsRevision ? GuidanceMode.Update : GuidanceMode.None;

    public static string OptionsPath => Path.Combine(AppPaths.AppDataDirectory, "options.txt");

    public static string? Read(string key)
    {
        try
        {
            if (!File.Exists(OptionsPath)) return null;
            string? value = null;
            foreach (string line in File.ReadLines(OptionsPath))
            {
                int equals = line.IndexOf('=');
                if (equals > 0 && line[..equals].Trim() == key) value = line[(equals + 1)..].Trim();
            }
            return value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static int ReadRevision(string key) => int.TryParse(Read(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0;

    public static void MarkSeen(GuidanceMode mode)
    {
        var updates = new Dictionary<string, string?> { ["WhatsNewRevisionSeen"] = HighlightsRevision.ToString(CultureInfo.InvariantCulture) };
        if (mode == GuidanceMode.FirstRun) updates["OnboardingRevisionSeen"] = TutorialRevision.ToString(CultureInfo.InvariantCulture);
        OptionsFileStore.Merge(OptionsPath, updates);
    }

    public static bool IntegrityEnabled => OptionsBool.Parse(Read("IntegrityVerificationEnabled"), false);
    public static void SetIntegrityEnabled(bool value) => OptionsFileStore.Merge(OptionsPath,
        new Dictionary<string, string?> { ["IntegrityVerificationEnabled"] = OptionsBool.Format(value) });
}
