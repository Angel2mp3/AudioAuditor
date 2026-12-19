using System.Globalization;
using AudioQualityChecker.Theming;

namespace AudioQualityChecker.Services;

public enum SeasonalThemeAction { None, Apply, Revert, MarkOffered }

/// <summary>
/// The once-a-season Winter theme: applied on the first launch in December or January,
/// remembering the theme it replaced, and handed back once the season is over. Only a theme
/// this class applied is ever reverted — a user who picked Winter themselves keeps it.
/// </summary>
public static class SeasonalTheme
{
    private const string OfferedSeasonKey = "SeasonalThemeOfferedSeason";
    private const string PreviousThemeKey = "SeasonalThemePrevious";
    private const string AutoAppliedKey = "SeasonalThemeAutoApplied";

    public static bool InSeason(DateTime date) => date.Month is 12 or 1;

    /// <summary>The year the season started in: January belongs to the previous December.</summary>
    public static int SeasonKey(DateTime date) => date.Month == 1 ? date.Year - 1 : date.Year;

    public static SeasonalThemeAction Decide(DateTime today, string currentTheme, int offeredSeason, bool autoApplied)
    {
        bool onWinter = string.Equals(currentTheme, ThemePalettes.WinterTheme, StringComparison.OrdinalIgnoreCase);
        bool inSeason = InSeason(today);

        // Revert first: an auto-applied theme from an earlier season must go back even when a
        // new season has started, otherwise "previous theme" would be overwritten with Winter.
        if (autoApplied && onWinter && (!inSeason || SeasonKey(today) != offeredSeason))
            return SeasonalThemeAction.Revert;
        if (inSeason && offeredSeason != SeasonKey(today))
            return onWinter ? SeasonalThemeAction.MarkOffered : SeasonalThemeAction.Apply;
        return SeasonalThemeAction.None;
    }

    public static int OfferedSeason => GuidanceState.ReadRevision(OfferedSeasonKey);
    public static bool AutoApplied => OptionsBool.Parse(GuidanceState.Read(AutoAppliedKey), false);
    public static string? PreviousTheme => GuidanceState.Read(PreviousThemeKey) is { Length: > 0 } t ? t : null;

    public static void MarkApplied(string previousTheme, int season) => Write(new()
    {
        [OfferedSeasonKey] = season.ToString(CultureInfo.InvariantCulture),
        [PreviousThemeKey] = previousTheme,
        [AutoAppliedKey] = OptionsBool.Format(true),
    });

    public static void MarkOffered(int season) => Write(new()
    {
        [OfferedSeasonKey] = season.ToString(CultureInfo.InvariantCulture),
    });

    /// <summary>The user now owns their theme choice; nothing will be reverted for them.</summary>
    public static void ClearAutoApplied()
    {
        if (AutoApplied) Write(new() { [AutoAppliedKey] = OptionsBool.Format(false) });
    }

    private static void Write(Dictionary<string, string?> updates) =>
        OptionsFileStore.Merge(GuidanceState.OptionsPath, updates);
}
