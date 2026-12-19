using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Persists the user's named Now Playing layout profiles to JSON in AppData. Mirrors
    /// <see cref="CustomThemeStore"/>, but PRESERVES insertion order (no alphabetical sort) so the
    /// user can reorder profiles. Save/Delete/Reorder operate by name (case-insensitive).
    /// </summary>
    public static class NpLayoutProfileStore
    {
        private static readonly string SettingsDir =
            AppPaths.AppDataDirectory;

        private static readonly string ProfilesFile = Path.Combine(SettingsDir, "np-layout-profiles.json");

        /// <summary>Profiles for display. An unreadable file shows as none; saving refuses instead.</summary>
        public static List<NpLayoutProfile> LoadProfiles()
        {
            try { return ReadProfiles(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return new List<NpLayoutProfile>();
            }
        }

        /// <summary>Profiles to rewrite. Throws when the file exists but cannot be read, so a save never erases it.</summary>
        private static List<NpLayoutProfile> ReadProfiles()
        {
            var profiles = JsonStoreFile.Load(ProfilesFile, text =>
                JsonSerializer.Deserialize<List<NpLayoutProfile>>(text, NpLayoutProfile.JsonOptions)
                ?? new List<NpLayoutProfile>());
            if (profiles == null) return new List<NpLayoutProfile>();

            // Drop nameless/duplicate entries, keep first occurrence to preserve order.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<NpLayoutProfile>();
            foreach (var p in profiles)
            {
                if (p == null || string.IsNullOrWhiteSpace(p.Name)) continue;
                if (seen.Add(p.Name)) result.Add(p);
            }
            return result;
        }

        public static NpLayoutProfile? FindProfile(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            return LoadProfiles().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        public static bool Exists(string name) => FindProfile(name) != null;

        /// <summary>
        /// Adds a new profile (appended to the end) or overwrites an existing one with the same
        /// name in place (preserving its position in the list).
        /// </summary>
        public static void SaveProfile(NpLayoutProfile profile)
        {
            if (profile == null || string.IsNullOrWhiteSpace(profile.Name)) return;

            var profiles = ReadProfiles();
            int idx = profiles.FindIndex(p => p.Name.Equals(profile.Name, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
                profiles[idx] = profile;          // overwrite in place
            else
                profiles.Add(profile);            // append new

            SaveAll(profiles);
        }

        public static void DeleteProfile(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            var profiles = ReadProfiles();
            profiles.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            SaveAll(profiles);
        }

        /// <summary>Moves the named profile up or down one slot in the list.</summary>
        public static void MoveProfile(string name, int direction)
        {
            if (string.IsNullOrWhiteSpace(name) || direction == 0) return;
            var profiles = ReadProfiles();
            int idx = profiles.FindIndex(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return;
            int target = idx + Math.Sign(direction);
            if (target < 0 || target >= profiles.Count) return;
            (profiles[idx], profiles[target]) = (profiles[target], profiles[idx]);
            SaveAll(profiles);
        }

        private static void SaveAll(IReadOnlyCollection<NpLayoutProfile> profiles)
        {
            JsonStoreFile.WriteAtomic(ProfilesFile, JsonSerializer.Serialize(profiles, NpLayoutProfile.JsonOptions));
        }
    }
}
