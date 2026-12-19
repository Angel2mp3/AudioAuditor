using System.Globalization;
using System.Text.Json;

namespace AudioQualityChecker.Services;

internal enum RecoverableOperation { FavoritesSave, ProgressivePlaybackFallback, SettingsLoad, SettingsSave, ScanCacheLoad }

public static partial class LocalCrashLogger
{
    internal static void WriteRecoverable(RecoverableOperation operation, Exception error,
        RecoverableLogWriter? writer = null)
    {
        try
        {
            bool enabled = AudioAuditorSettings.CrashLoggingEnabled;
            if (!enabled) return;
            (writer ?? RecoverableLogs).Write(operation, error, enabled,
                GuidanceState.Read("CrashLoggingEnabled"));
        }
        catch { /* Diagnostics must never interrupt recovery. */ }
    }

    internal sealed class RecoverableLogWriter(string directory, Func<DateTimeOffset>? utcNow = null)
    {
        private readonly Dictionary<(RecoverableOperation, string), DateTimeOffset> _lastWritten = new();

        internal void Write(RecoverableOperation operation, Exception error, bool enabled, string? savedConsent)
        {
            try
            {
                // Runtime defaults do not establish consent for these additional records.
                if (!enabled || !bool.TryParse(savedConsent, out bool consent) || !consent
                    || error is OperationCanceledException || !Enum.IsDefined(operation)) return;

                string category = error switch
                {
                    UnauthorizedAccessException => "AccessDenied",
                    InvalidDataException or JsonException => "InvalidData",
                    IOException => "IO",
                    NotSupportedException => "Unsupported",
                    ArgumentException => "InvalidArgument",
                    _ => "Unexpected"
                };
                lock (_lastWritten)
                {
                    var now = utcNow?.Invoke() ?? DateTimeOffset.UtcNow;
                    var key = (operation, category);
                    if (_lastWritten.TryGetValue(key, out var previous)
                        && now - previous < TimeSpan.FromMinutes(1)) return;

                    // Allowlisted fields only: exception text and app state can contain private data.
                    string report = string.Join(Environment.NewLine,
                        "AudioAuditor Recoverable Failure",
                        "Timestamp: " + now.ToString("O", CultureInfo.InvariantCulture),
                        "Version: " + typeof(LocalCrashLogger).Assembly.GetName().Version,
                        "Operation: " + operation,
                        "Error: " + category,
                        "Error code: " + error.HResult.ToString("X8", CultureInfo.InvariantCulture));
                    Directory.CreateDirectory(directory);
                    string name = "crash-recoverable-" + now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture)
                        + "-" + Guid.NewGuid().ToString("N") + ".txt";
                    File.WriteAllText(Path.Combine(directory, name), report);
                    _lastWritten[key] = now;
                    PurgeOldLogs(directory);
                }
            }
            catch { /* A failed diagnostic write must not change the original operation. */ }
        }
    }
}
