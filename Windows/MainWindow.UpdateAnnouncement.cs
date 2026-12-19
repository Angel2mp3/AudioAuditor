using System.Windows;
using System.Windows.Media;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    internal void PresentUpdateAnnouncement(ReleaseAnnouncement announcement, string latestVersion,
        string currentVersion, bool canInstall)
    {
        UpdateAnnouncementTitle.Text = announcement.Title;
        UpdateAnnouncementIcon.Text = announcement.Type switch
        {
            UpdateNoticeType.Security => "!",
            UpdateNoticeType.Features => "✦",
            _ => "↑"
        };
        UpdateLatestText.Text = $"AudioAuditor v{latestVersion} is available";
        UpdateCurrentText.Text = $"Currently installed: v{currentVersion}";
        UpdateHighlightsText.Text = announcement.Details;
        UpdateHighlightsList.ItemsSource = announcement.Highlights.Count > 0 ? announcement.Highlights : new[] { announcement.Summary };
        UpdateBannerHeading.Text = $"{announcement.TypeLabel} · v{latestVersion}";
        UpdateBannerSummary.Text = announcement.Summary;
        if (announcement.Type == UpdateNoticeType.Security)
            UpdateBanner.BorderBrush = Brushes.DarkOrange;
        else
            UpdateBanner.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "AccentColor");

        BtnUpdateDownloadInstall.Visibility = canInstall ? Visibility.Visible : Visibility.Collapsed;
        UpdateProgressPanel.Visibility = Visibility.Collapsed;
        UpdateProgressText.Visibility = canInstall ? Visibility.Collapsed : Visibility.Visible;
        if (!canInstall) UpdateProgressText.Text = "Update from the release page.";
        UpdateOverlay.Visibility = Visibility.Collapsed;
        UpdateBanner.Visibility = Visibility.Visible;
    }

    private void UpdateDetails_Click(object sender, RoutedEventArgs e)
    {
        UpdateOverlay.Visibility = Visibility.Visible;
        if (BtnUpdateDownloadInstall.Visibility == Visibility.Visible) BtnUpdateDownloadInstall.Focus();
        else BtnUpdateOpenBrowser.Focus();
    }

    private void UpdateBannerDismiss_Click(object sender, RoutedEventArgs e)
    {
        UpdateBanner.Visibility = Visibility.Collapsed;
        UpdateOverlay.Visibility = Visibility.Collapsed;
    }
}
