using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class SettingsWindow
{
    private async void CopyDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.IsEnabled = false;
        var display = new SupportDiagnostics.DisplayState(ThemeManager.GetRenderTier(), ThemeManager.GpuRenderMode,
            ThemeManager.MaxConcurrency, ThemeManager.OfflineModeEnabled, RenderOptions.ProcessRenderMode);
        try
        {
            string text = await Task.Run(() => SupportDiagnostics.Build(display));
            if (!IsLoaded) return;
            try { Clipboard.SetText(text); button.Content = "Diagnostic Information Copied"; }
            catch (ExternalException) { button.Content = "Clipboard Busy — Try Again"; }
        }
        finally { button.IsEnabled = true; }
    }
}
