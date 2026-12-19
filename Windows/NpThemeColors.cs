using System.Windows.Controls;
using System.Windows.Media;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private static bool NpIsLightTheme => ThemeManager.CurrentTheme == "Light";

    private static Color NpLightSurface(Color color) => Color.FromRgb(
        (byte)(232 + color.R * 0.08), (byte)(232 + color.G * 0.08), (byte)(232 + color.B * 0.08));

    private static Color NpLightAccent(Color color) => Color.FromRgb(
        (byte)(color.R * 0.35), (byte)(color.G * 0.35), (byte)(color.B * 0.35));

    private static Color NpLyricColor(byte alpha) => NpIsLightTheme
        ? Color.FromRgb((byte)(100 - alpha * 72 / 255), (byte)(100 - alpha * 72 / 255), (byte)(100 - alpha * 72 / 255))
        : Color.FromArgb(alpha, 255, 255, 255);

    private void NpApplyLightAppearance()
    {
        if (!NpIsLightTheme) return;
        bool matched = NpGetEffectiveColorMatchPalette(out var primary, out var secondary, out _, out var background, out _);
        var text = new SolidColorBrush(Color.FromRgb(28, 31, 36));
        var muted = new SolidColorBrush(Color.FromRgb(74, 78, 86));
        var targets = ThemeManager.NpColorMatchTargets;
        bool matchText = matched && targets.HasFlag(ColorMatchTarget.Text);
        bool matchIcons = matched && targets.HasFlag(ColorMatchTarget.ButtonsAndIcons);
        bool matchBackground = matched && targets.HasFlag(ColorMatchTarget.Backgrounds);
        var accent = matchText ? new SolidColorBrush(NpLightAccent(primary)) : text;
        var icon = matchIcons ? new SolidColorBrush(NpLightAccent(primary)) : text;
        var secondaryAccent = matchText ? new SolidColorBrush(NpLightAccent(secondary)) : muted;
        NowPlayingPanel.Background = new SolidColorBrush(matchBackground ? NpLightSurface(background) : Color.FromRgb(247, 248, 250));
        // A light scrim keeps artwork and animated gradients behind readable dark text.
        NpDarkOverlay.Background = new SolidColorBrush(Color.FromArgb(232, 255, 255, 255));
        NpBottomBar.Background = matchBackground
            ? new SolidColorBrush(NpLightSurface(primary)) : (Brush)FindResource("GlassToolbarBg");
        NpSongTitle.Foreground = NpBigTitle.Foreground = accent;
        NpSongArtist.Foreground = secondaryAccent;
        NpNextTrackLabel.Foreground = muted;
        NpNextTrackText.Foreground = text;
        NpTimeElapsed.Foreground = NpTimeTotal.Foreground = muted;
        NpPlayPath.Fill = NpPausePath.Fill = icon;
        NpPrevLine.Stroke = NpNextLine.Stroke = icon;
        NpPrevFill.Fill = NpNextFill.Fill = icon;
        NpVolumeIconPath.Fill = NpVolumeIconPath.Stroke = muted;
        NpVizStyleIcon.Stroke = NpProviderCircle.Stroke = NpSaveLyricsIcon.Stroke = muted;
        NpProviderArc.Stroke = accent;
        NpSearchIcon.Foreground = NpQueueIcon.Foreground = muted;
        NpSettingsGear.Stroke = NpSettingsCenter.Stroke = NpTranslateSettingsIcon.Stroke = NpLayoutIcon.Stroke = muted;
        NpEqIcon.Stroke = NpEqKnob1.Fill = NpEqKnob2.Fill = NpEqKnob3.Fill = muted;
    }
}
