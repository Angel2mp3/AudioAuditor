using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Built-in and user-saved EQ profiles. Built-ins are read-only;
    /// user profiles are persisted as JSON in %APPDATA%/AudioAuditor/eq-profiles.json.
    /// </summary>
    public static class EqProfileManager
    {
        public sealed record EqProfile(string Name, float[] Gains, bool IsBuiltIn);

        // 10 bands; matches AudioPlayer's 10-band Equalizer
        public static IReadOnlyList<EqProfile> BuiltIn { get; } = new List<EqProfile>
        {
            new("Flat",       new float[10],                                            true),
            new("Bass Boost", new[] { 6f, 5f, 4f, 2f, 0f, 0f, 0f, 0f, 0f, 0f },         true),
            new("Vocal",      new[] {-2f,-1f, 0f, 1f, 3f, 3f, 2f, 1f, 0f,-1f },         true),
            new("Rock",       new[] { 4f, 3f, 1f,-1f,-1f, 1f, 3f, 4f, 4f, 4f },         true),
            new("Pop",        new[] {-1f, 0f, 2f, 4f, 4f, 2f, 0f,-1f,-1f,-1f },         true),
            new("Jazz",       new[] { 3f, 2f, 1f, 2f,-1f,-1f, 0f, 1f, 2f, 3f },         true),
            new("Classical",  new[] { 4f, 3f, 2f, 1f, 0f, 0f,-1f,-1f, 0f, 1f },         true),
            new("Electronic", new[] { 4f, 3f, 1f, 0f,-2f, 2f, 1f, 1f, 3f, 4f },         true),
        };

        private static List<EqProfile> _custom = new();
        public static IReadOnlyList<EqProfile> Custom => _custom;

        private static string SettingsDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioAuditor");
        private static string ProfilesFile => Path.Combine(SettingsDir, "eq-profiles.json");

        public static IEnumerable<EqProfile> All() => BuiltIn.Concat(_custom);

        public static EqProfile? FindByName(string name) =>
            All().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// The profile whose curve the given gains currently sit on, or null when the user has
        /// moved a band off every preset. Built-ins are checked before customs, so a custom saved
        /// as a copy of a built-in does not shadow it.
        ///
        /// The 0.05 dB tolerance is WPF's (<c>Windows/NpCore.cs:2081</c>): gains round-trip
        /// through <c>options.txt</c> as decimal text, so an exact float comparison would stop
        /// matching a profile the moment it was reloaded from disk. WPF keeps its own inline copy
        /// of this and converges when that file is next touched.
        /// </summary>
        public static EqProfile? FindMatching(float[] gains)
        {
            if (gains == null) return null;
            return All().FirstOrDefault(p => GainsEqual(p.Gains, gains));
        }

        private static bool GainsEqual(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (Math.Abs(a[i] - b[i]) > 0.05f) return false;
            return true;
        }

        /// <summary>
        /// Snapshot the given gains into a custom profile and persist. Replaces an
        /// existing custom profile with the same name. Built-in names cannot be overwritten.
        /// </summary>
        public static EqProfile? SaveCustom(string name, float[] gains)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            name = name.Trim();
            if (BuiltIn.Any(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)))
                return null;
            if (gains == null || gains.Length != 10) return null;
            if (!EnsureReadable()) return null;

            var copy = new float[10];
            Array.Copy(gains, copy, 10);

            var previous = _custom.ToList();
            var existing = _custom.FindIndex(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            var profile = new EqProfile(name, copy, false);
            if (existing >= 0)
                _custom[existing] = profile;
            else
                _custom.Add(profile);

            if (Save()) return profile;
            _custom = previous;
            return null;
        }

        public static bool DeleteCustom(string name)
        {
            if (!EnsureReadable()) return false;
            var previous = _custom.ToList();
            int removed = _custom.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (removed == 0) return false;
            if (Save()) return true;
            _custom = previous;
            return false;
        }

        // Set when the profile file exists but could not be read. Saving then would rewrite it
        // from an empty list, so saves retry the read first and refuse while it still fails.
        private static bool _unreadable;

        public static void Load()
        {
            try
            {
                _custom = JsonStoreFile.Load(ProfilesFile, ParseProfiles) ?? new List<EqProfile>();
                _unreadable = false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _custom = new List<EqProfile>();
                _unreadable = true;
            }
        }

        private static bool EnsureReadable()
        {
            if (_unreadable) Load();
            return !_unreadable;
        }

        internal static List<EqProfile> ParseProfiles(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var list = new List<EqProfile>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                if (!el.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String) continue;
                if (!el.TryGetProperty("gains", out var gainsEl) || gainsEl.ValueKind != JsonValueKind.Array) continue;
                string name = nameEl.GetString() ?? "";
                if (string.IsNullOrWhiteSpace(name)) continue;
                var gains = new float[10];
                int i = 0;
                foreach (var g in gainsEl.EnumerateArray())
                {
                    if (i >= 10) break;
                    // One bad value used to throw away every profile; it now reads as 0 dB.
                    gains[i++] = g.ValueKind == JsonValueKind.Number && g.TryGetDouble(out double value)
                        ? (float)value : 0f;
                }
                list.Add(new EqProfile(name, gains, false));
            }
            return list;
        }

        public static bool Save() => SaveProfiles(ProfilesFile, _custom);

        internal static bool SaveProfiles(string path, IEnumerable<EqProfile> profiles)
        {
            string? temporary = null;
            try
            {
                string fullPath = Path.GetFullPath(path);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

                using var ms = new MemoryStream();
                using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
                {
                    w.WriteStartArray();
                    foreach (var p in profiles)
                    {
                        w.WriteStartObject();
                        w.WriteString("name", p.Name);
                        w.WriteStartArray("gains");
                        foreach (var g in p.Gains) w.WriteNumberValue(g);
                        w.WriteEndArray();
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                File.WriteAllBytes(temporary, ms.ToArray());
                File.Move(temporary, fullPath, overwrite: true);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (temporary != null)
                    try { File.Delete(temporary); } catch { }
            }
        }
    }
}
