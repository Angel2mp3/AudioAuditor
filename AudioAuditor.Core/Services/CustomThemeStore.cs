using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services
{
    public static class CustomThemeStore
    {
        private static readonly string SettingsDir =
            AppPaths.AppDataDirectory;

        private static readonly string ThemesFile = Path.Combine(SettingsDir, "custom-themes.json");

        /// <summary>Themes for display. An unreadable file shows as none; saving refuses instead.</summary>
        public static IReadOnlyList<CustomThemeDefinition> LoadThemes()
        {
            try { return ReadThemes(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return Array.Empty<CustomThemeDefinition>();
            }
        }

        /// <summary>Themes to rewrite. Throws when the file exists but cannot be read, so a save never erases it.</summary>
        private static IReadOnlyList<CustomThemeDefinition> ReadThemes()
        {
            var themes = JsonStoreFile.Load(ThemesFile, text =>
                JsonSerializer.Deserialize<List<CustomThemeDefinition>>(text, CustomThemeDefinition.JsonOptions)
                ?? new List<CustomThemeDefinition>());
            if (themes == null) return Array.Empty<CustomThemeDefinition>();

            return themes
                .Select(t => t.Sanitize())
                .Where(t => !t.Name.Equals("Liquid Glass", StringComparison.OrdinalIgnoreCase))
                .GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Last())
                .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public static CustomThemeDefinition? FindTheme(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;

            return LoadThemes()
                .FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        public static void SaveTheme(CustomThemeDefinition theme)
        {
            var sanitized = theme.Sanitize();
            if (sanitized.Name.Equals("Liquid Glass", StringComparison.OrdinalIgnoreCase))
                sanitized = sanitized with { Name = "Custom Theme" };

            var themes = ReadThemes()
                .Where(t => !t.Name.Equals(sanitized.Name, StringComparison.OrdinalIgnoreCase))
                .Append(sanitized)
                .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            SaveThemes(themes);
        }

        public static void DeleteTheme(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return;

            var themes = ReadThemes()
                .Where(t => !t.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                .ToList();

            SaveThemes(themes);
        }

        public static CustomThemeDefinition ImportTheme(string filePath)
        {
            var theme = JsonSerializer.Deserialize<CustomThemeDefinition>(
                File.ReadAllText(filePath),
                CustomThemeDefinition.JsonOptions);

            if (theme == null)
                throw new InvalidDataException("The selected file does not contain a valid theme.");

            var sanitized = theme.Sanitize();
            SaveTheme(sanitized);
            return sanitized;
        }

        public static void ExportTheme(CustomThemeDefinition theme, string filePath)
        {
            File.WriteAllText(
                filePath,
                JsonSerializer.Serialize(theme.Sanitize(), CustomThemeDefinition.JsonOptions));
        }

        private static void SaveThemes(IReadOnlyCollection<CustomThemeDefinition> themes)
        {
            JsonStoreFile.WriteAtomic(ThemesFile, JsonSerializer.Serialize(themes, CustomThemeDefinition.JsonOptions));
        }
    }
}
