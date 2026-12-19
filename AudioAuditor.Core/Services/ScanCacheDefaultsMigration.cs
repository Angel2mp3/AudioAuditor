namespace AudioQualityChecker.Services;

public static class ScanCacheDefaultsMigration
{
    private const string MigrationKey = "ScanCacheDefaultOnMigrated";

    public static bool Apply(string optionsFile, bool configuredValue)
    {
        bool migrated = false;
        if (File.Exists(optionsFile))
            foreach (string line in File.ReadLines(optionsFile))
            {
                int separator = line.IndexOf('=');
                if (separator > 0 && line[..separator] == MigrationKey)
                    migrated = OptionsBool.Parse(line[(separator + 1)..], false);
            }

        if (migrated) return configuredValue;

        // Share the marker across builds so a later opt-out is never treated as an old default.
        OptionsFileStore.Merge(optionsFile, new KeyValuePair<string, string?>[]
        {
            new("ScanCacheEnabled", OptionsBool.Format(true)),
            new(MigrationKey, OptionsBool.Format(true))
        });
        return true;
    }
}
