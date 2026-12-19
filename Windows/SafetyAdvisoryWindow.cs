using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

internal sealed class SafetyAdvisoryWindow : Window
{
    internal SafetyAdvisoryWindow(Window owner, SafetyAdvisory[] advisories)
    {
        Owner = owner; Title = "AudioAuditor security and safety notices"; ThemedTitleBar.Attach(this);
        Width = 700; Height = 540; MinWidth = 420; MinHeight = 320;
        WindowWorkArea.Attach(this);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        MaxWidth = Math.Max(320, SystemParameters.WorkArea.Width - 24); MaxHeight = Math.Max(320, SystemParameters.WorkArea.Height - 24);
        MinWidth = Math.Min(MinWidth, MaxWidth); MinHeight = Math.Min(MinHeight, MaxHeight);
        Width = Math.Min(Width, MaxWidth); Height = Math.Min(Height, MaxHeight);
        SetResourceReference(BackgroundProperty, "WindowBg"); SetResourceReference(ForegroundProperty, "TextPrimary"); SetResourceReference(FontFamilyProperty, "AppFontFamily");
        var root = new DockPanel();
        var footer = new WrapPanel { Margin = new Thickness(0, 16, 0, 0) }; DockPanel.SetDock(footer, Dock.Bottom);
        var releases = UserGuideUi.Button(owner, "Open update page"); releases.Margin = new Thickness(0, 0, 12, 0);
        releases.Click += (_, _) => { try { Process.Start(new ProcessStartInfo(UpdateMetadata.ReleasesUrl) { UseShellExecute = true }); } catch { } };
        footer.Children.Add(releases);
        var close = UserGuideUi.Button(owner, "Continue"); close.IsCancel = true; close.IsDefault = true;
        close.Click += (_, _) => Close(); footer.Children.Add(close); root.Children.Add(footer);
        var article = new StackPanel();
        foreach (var notice in advisories)
        {
            article.Children.Add(new TextBlock { Text = notice.Title, FontSize = 21, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
            article.Children.Add(new TextBlock { Text = notice.Message + "\n\n" + notice.Action + $"\n\nFixed in version {notice.FixedVersion}.", FontSize = 14,
                LineHeight = 22, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 12, 24) });
        }
        root.Children.Add(new ScrollViewer { Content = article, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var surface = new Border { Child = root, Padding = new Thickness(24) };
        surface.SetResourceReference(BackgroundProperty, "WindowBg"); Content = surface;
    }
}
