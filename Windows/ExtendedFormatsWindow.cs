using System.Windows;
using System.Windows.Controls;
using AudioQualityChecker.Services;
using Microsoft.Win32;

namespace AudioQualityChecker;

public sealed class ExtendedFormatsWindow : Window
{
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 12) };
    private readonly ProgressBar progress = new() { Height = 6, Minimum = 0, Maximum = 100, Margin = new Thickness(0, 0, 0, 12) };
    private readonly Button enable;
    private readonly TextBlock optimFrogStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 12) };
    private CancellationTokenSource? download;

    public ExtendedFormatsWindow()
    {
        Title = "Extended Audio Formats"; Width = 650; Height = 520; MinWidth = 480; MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "WindowBg"); SetResourceReference(ForegroundProperty, "TextPrimary");
        SetResourceReference(FontFamilyProperty, "AppFontFamily");
        ThemedTitleBar.Attach(this);
        enable = UserGuideUi.Button(this, "Enable extended formats"); enable.Margin = new Thickness(0, 0, 8, 8);
        status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        progress.SetResourceReference(Control.ForegroundProperty, "AccentColor");
        progress.SetResourceReference(Control.BackgroundProperty, "InputBg");
        progress.BorderThickness = new Thickness(0);
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = "Extended audio formats", FontSize = 20, FontWeight = FontWeights.SemiBold });
        var description = new TextBlock { Text = "Enable more audio formats, container extraction and conversion with optional FFmpeg tools.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        description.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        panel.Children.Add(description);
        panel.Children.Add(status); panel.Children.Add(progress);
        var actions = new WrapPanel(); panel.Children.Add(actions);
        actions.Children.Add(enable); enable.Click += Enable;
        Add("Select installed FFmpeg…", Select);
        Add("Use automatic detection", async (_, _) => { FfmpegToolService.UseAutomaticDiscovery(); await Refresh(); });
        Add("Remove managed download", async (_, _) =>
        {
            try { await Task.Run(FfmpegToolService.RemoveManagedInstallation); await Refresh(); }
            catch (Exception e) { status.Text = e.Message; }
        });
        Add("Cancel download", (_, _) => download?.Cancel());

        // OptimFROG is installed separately by the user; AudioAuditor only calls it.
        panel.Children.Add(new TextBlock { Text = "OptimFROG (.ofr, .ofs)", FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 18, 0, 0) });
        var optimFrogDescription = new TextBlock
        {
            Text = "OptimFROG files are always identified. Playing and analyzing them uses your own copy of OptimFROG, available free from its official site.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
        };
        optimFrogDescription.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        optimFrogStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        panel.Children.Add(optimFrogDescription);
        panel.Children.Add(optimFrogStatus);
        var optimFrogActions = new WrapPanel(); panel.Children.Add(optimFrogActions);
        AddTo(optimFrogActions, "Get OptimFROG…", (_, _) =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(OptimFrog.OfficialSite) { UseShellExecute = true }); }
            catch (Exception e) { optimFrogStatus.Text = e.Message; }
        });
        AddTo(optimFrogActions, "Select installed OptimFROG…", (_, _) =>
        {
            var picker = new OpenFileDialog { Title = "Select OptimFROG", Filter = "OptimFROG|ofr.exe|All files|*.*" };
            if (picker.ShowDialog(this) != true) return;
            try { OptimFrog.SelectExecutable(picker.FileName); }
            catch (Exception e) { optimFrogStatus.Text = e.Message; return; }
            RefreshOptimFrog();
        });
        AddTo(optimFrogActions, "Find OptimFROG automatically", (_, _) =>
        {
            try { OptimFrog.SelectExecutable(null); } catch (Exception e) { optimFrogStatus.Text = e.Message; return; }
            RefreshOptimFrog();
        });

        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Loaded += async (_, _) => { RefreshOptimFrog(); await Refresh(); };
        Closed += (_, _) => download?.Cancel();
        void Add(string text, RoutedEventHandler action) => AddTo(actions, text, action);
        void AddTo(Panel target, string text, RoutedEventHandler action)
        {
            var button = UserGuideUi.Button(this, text); button.Margin = new Thickness(0, 0, 8, 8);
            button.Click += action; target.Children.Add(button);
        }
    }

    private void RefreshOptimFrog()
    {
        string? decoder = OptimFrog.FindDecoder();
        optimFrogStatus.Text = decoder == null
            ? "OptimFROG is not installed. Install it, then select ofr.exe here or add its folder to PATH."
            : "OptimFROG found:" + Environment.NewLine + decoder;
    }

    private async Task Refresh()
    {
        var result = await Task.Run(FfmpegToolService.GetStatus);
        status.Text = result.Message + (result.Path == null ? "" : Environment.NewLine + result.Path);
        enable.IsEnabled = download == null && FfmpegToolService.CanInstall;
    }
    private async void Enable(object sender, RoutedEventArgs args)
    {
        if (download != null) return;
        if (ThemeManager.OfflineModeEnabled) { status.Text = "Turn off offline mode before downloading extended formats."; return; }
        download = new(); enable.IsEnabled = false;
        try
        {
            await FfmpegToolService.InstallAsync(new Progress<FfmpegInstallProgress>(p =>
            { status.Text = p.Message; progress.Value = p.Total > 0 ? p.Received * 100.0 / p.Total : 0; }), download.Token);
            await Refresh();
        }
        catch (OperationCanceledException) { status.Text = "Download cancelled. Existing tools are unchanged."; }
        catch (Exception e) { status.Text = "Extended formats could not be enabled. " + e.Message; }
        finally { download.Dispose(); download = null; enable.IsEnabled = FfmpegToolService.CanInstall; }
    }
    private async void Select(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog { Title = "Select FFmpeg", Filter = "FFmpeg executable|ffmpeg.exe|All files|*.*" };
        if (picker.ShowDialog(this) != true) return;
        try { await FfmpegToolService.SelectExecutableAsync(picker.FileName); await Refresh(); }
        catch (Exception e) { status.Text = e.Message; }
    }
}
