using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AudioQualityChecker.Services;

public sealed record UpdatePolicy(bool CheckForUpdates, bool AutomaticUpdates, bool Advisories, bool Offline);

public static class UpdatePreferences
{
    public static UpdatePolicy Read() => TryRead(out var policy, out _, out _) ? policy : new(false, false, false, true);

    private static bool TryRead(out UpdatePolicy policy, out bool missingAdvisories, out bool automatic)
    {
        string? check = null, auto = null, safety = null, offline = null;
        policy = new(false, false, false, true);
        missingAdvisories = automatic = false;
        try
        {
            foreach (string line in File.ReadLines(GuidanceState.OptionsPath))
            {
                int equals = line.IndexOf('=');
                if (equals <= 0) continue;
                switch (line.AsSpan(0, equals).Trim())
                {
                    case "CheckForUpdates": check = line[(equals + 1)..]; break;
                    case "AutomaticUpdatesEnabled": auto = line[(equals + 1)..]; break;
                    case "SafetyAdvisoriesEnabled": safety = line[(equals + 1)..]; break;
                    case "OfflineModeEnabled": offline = line[(equals + 1)..]; break;
                }
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        bool checks = OptionsBool.Parse(check, check == null);
        automatic = OptionsBool.Parse(auto, false);
        missingAdvisories = safety == null;
        policy = new(checks, checks && automatic, OptionsBool.Parse(safety, missingAdvisories && checks),
            AudioAuditorSettings.OfflineMode || OptionsBool.Parse(offline, offline != null));
        return true;
    }

    internal static bool Allowed(bool manual) => Read() is { Offline: false } p && (manual || p.AutomaticUpdates);

    internal static async ValueTask<bool> AllowedAsync(bool manual, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            if (ct.IsCancellationRequested || AudioAuditorSettings.OfflineMode) return false;
            if (TryRead(out var policy, out _, out _)) return !policy.Offline && (manual || policy.AutomaticUpdates);
            if (attempt == 8) return false;
            try { await Task.Delay(100, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        }
    }

    public static void Initialize()
    {
        UpdateCoordinator.CleanupCompleted();
        try
        {
            if (!TryRead(out var policy, out bool missing, out bool automatic)) return;
            if (missing) Set("SafetyAdvisoriesEnabled", policy.Advisories);
            if (!policy.CheckForUpdates && automatic) Set("AutomaticUpdatesEnabled", false);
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
