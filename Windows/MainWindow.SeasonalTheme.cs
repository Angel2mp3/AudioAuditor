using System.Windows;
using AudioQualityChecker.Services;
using AudioQualityChecker.Theming;

namespace AudioQualityChecker;

public partial class MainWindow
{
    /// <summary>
    /// Runs once per launch, after onboarding/what's-new: switches to the Winter theme the
    /// first time the app opens in a season, and hands the user's own theme back once it ends.
    /// </summary>
    private void ApplySeasonalTheme()
    {
        if (_mainWindowClosed) return;
        try
        {
            DateTime today = DateTime.Today;
            int season = SeasonalTheme.SeasonKey(today);
            switch (SeasonalTheme.Decide(today, ThemeManager.CurrentTheme, SeasonalTheme.OfferedSeason, SeasonalTheme.AutoApplied))
            {
                case SeasonalThemeAction.Apply:
                    SeasonalTheme.MarkApplied(ThemeManager.CurrentTheme, season);
                    SwitchTheme(ThemePalettes.WinterTheme);
                    SeasonalThemeBanner.Visibility = Visibility.Visible;
                    ThemeManager.ThemeChanged += HideSeasonalBannerOffWinter;
                    break;
                case SeasonalThemeAction.Revert:
                    RestorePreSeasonTheme();
                    break;
                case SeasonalThemeAction.MarkOffered:
                    SeasonalTheme.MarkOffered(season);
                    break;
            }
        }
        catch (Exception ex) { if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex); }
    }

    private void SwitchTheme(string theme) => UiMotion.CrossfadeThemeChange(() =>
    {
        ThemeManager.ApplyTheme(theme);
        ApplyThemeTitleBar();
    });

    private void RestorePreSeasonTheme()
    {
        // Only hand back a theme this feature put there: if the user has since picked another
        // theme, that choice stands.
        if (!SeasonalTheme.AutoApplied
            || !ThemeManager.CurrentTheme.Equals(ThemePalettes.WinterTheme, StringComparison.OrdinalIgnoreCase))
            return;
        // ApplyTheme falls back to the default for a theme that no longer exists (e.g. a
        // deleted custom theme), so a stale saved name cannot leave the user stranded.
        string previous = SeasonalTheme.PreviousTheme ?? "Blurple";
        SeasonalTheme.ClearAutoApplied();
        SwitchTheme(previous);
    }

    /// <summary>Once the user is off Winter by any route, the banner's buttons mean nothing.</summary>
    private void HideSeasonalBannerOffWinter()
    {
        if (ThemeManager.CurrentTheme.Equals(ThemePalettes.WinterTheme, StringComparison.OrdinalIgnoreCase)) return;
        ThemeManager.ThemeChanged -= HideSeasonalBannerOffWinter;
        SeasonalThemeBanner.Visibility = Visibility.Collapsed;
    }

    private void SeasonalThemeKeep_Click(object sender, RoutedEventArgs e)
    {
        ThemeManager.ThemeChanged -= HideSeasonalBannerOffWinter;
        SeasonalThemeBanner.Visibility = Visibility.Collapsed;
    }

    private void SeasonalThemeSwitchBack_Click(object sender, RoutedEventArgs e)
    {
        ThemeManager.ThemeChanged -= HideSeasonalBannerOffWinter;
        SeasonalThemeBanner.Visibility = Visibility.Collapsed;
        RestorePreSeasonTheme();
    }
}
