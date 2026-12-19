using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AudioQualityChecker.Services;

public sealed record UpdatePolicy(bool CheckForUpdates, bool AutomaticUpdates, bool Advisories, bool Offline);

public static class UpdatePreferences
{
    public static UpdatePolicy Read()
    {
        bool checks = OptionsBool.Parse(GuidanceState.Read("CheckForUpdates"), true);
        return new(checks, checks && OptionsBool.Parse(GuidanceState.Read("AutomaticUpdatesEnabled"), false),
            OptionsBool.Parse(GuidanceState.Read("SafetyAdvisoriesEnabled"), checks),
            AudioAuditorSettings.OfflineMode || OptionsBool.Parse(GuidanceState.Read("OfflineModeEnabled"), false));
    }

    public static void Initialize()
    {
        UpdateCoordinator.CleanupCompleted();
        try
        {
            if (GuidanceState.Read("SafetyAdvisoriesEnabled") == null) Set("SafetyAdvisoriesEnabled", Read().Advisories);
            if (!Read().CheckForUpdates && OptionsBool.Parse(GuidanceState.Read("AutomaticUpdatesEnabled"), false)) Set("AutomaticUpdatesEnabled", false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static void SetAutomatic(bool enabled) => OptionsFileStore.Merge(GuidanceState.OptionsPath,
        enabled ? new Dictionary<string, string?> { ["CheckForUpdates"] = OptionsBool.Format(true), ["AutomaticUpdatesEnabled"] = OptionsBool.Format(true) }
            : new Dictionary<string, string?> { ["AutomaticUpdatesEnabled"] = OptionsBool.Format(false) });
    public static void SetChecks(bool enabled) => OptionsFileStore.Merge(GuidanceState.OptionsPath,
        enabled ? new Dictionary<string, string?> { ["CheckForUpdates"] = OptionsBool.Format(true) }
            : new Dictionary<string, string?> { ["CheckForUpdates"] = OptionsBool.Format(false), ["AutomaticUpdatesEnabled"] = OptionsBool.Format(false) });
    public static void SetAdvisories(bool enabled) => Set("SafetyAdvisoriesEnabled", enabled);
    private static void Set(string key, bool value) => OptionsFileStore.Merge(GuidanceState.OptionsPath,
        new Dictionary<string, string?> { [key] = OptionsBool.Format(value) });

    private static string AcknowledgmentKey(SafetyAdvisory advisory, string product) => "SafetyAdvisorySeen_"
        + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(product + ":" + advisory.Id))).ToLowerInvariant();
    public static bool HasSeen(SafetyAdvisory advisory, string product) => GuidanceState.ReadRevision(AcknowledgmentKey(advisory, product)) >= advisory.Revision;
    public static void MarkSeen(IEnumerable<SafetyAdvisory> advisories, string product) => OptionsFileStore.Merge(GuidanceState.OptionsPath,
        advisories.Select(advisory => new KeyValuePair<string, string?>(AcknowledgmentKey(advisory, product), advisory.Revision.ToString(CultureInfo.InvariantCulture))));
}
