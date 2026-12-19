using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private void ConfigureTrueHdFeatures()
    {
        void Warn(string message) => Dispatcher.BeginInvoke(() => ErrorDialog.ShowWarning("TrueHD Playback", message, this));
        TrueHdAudio.PlaybackWarning += Warn;
        Closed += (_, _) => TrueHdAudio.PlaybackWarning -= Warn;
    }

    /// <summary>Gives a plain code-built details window the app theme instead of default white chrome.</summary>
    private static void ThemeDetailWindow(Window window, TextBox details)
    {
        ThemedTitleBar.Attach(window);
        window.SetResourceReference(Control.BackgroundProperty, "WindowBg");
        window.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
        window.SetResourceReference(Control.FontFamilyProperty, "AppFontFamily");
        details.BorderThickness = new Thickness(0);
        details.SetResourceReference(Control.BackgroundProperty, "InputBg");
        details.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
    }

    internal Task<AudioFileInfo> AnalyzeTrueHdPresentationAsync(string path, int? track, int presentation,
        CancellationToken token)
    {
        TrueHdAudio.SetSelection(path, track, presentation);
        var settings = AnalysisSettingsSnapshot.From(new ThemeManagerSettings());
        return DecoderWorkers.RunAsync(ct =>
        {
            using var selection = TrueHdAudio.BeginScope(track, presentation);
            return _scanFileAnalyzer != null ? _scanFileAnalyzer(path, settings, ct) : AudioAnalyzer.AnalyzeFile(path, settings, ct);
        }, Math.Max(1, ThemeManager.MaxConcurrency),
            AudioDefectScanner.ScanTimeBudget(settings.EnableIntegrityVerification, settings.EnableAudioDefects),
            token, System.IO.Path.GetExtension(path));
    }

    private async void ViewTrueHdDetails_Click(object sender, RoutedEventArgs args)
    {
        if (FileGrid.SelectedItem is not AudioFileInfo file) return;
        if (file.TrueHd == null && file.DolbyAudio == null && file.HasSpatialMotionResult)
        {
            CreateSpatialMotionDetailsWindow(file).ShowDialog();
            return;
        }
        if (file.TrueHd == null)
        {
            if (file.DolbyAudio != null)
            {
                var dolbyText = new TextBox { Text = file.DolbyAudioDetail, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(18) };
                var dolbyWindow = new Window
                {
                    Owner = this, Title = "Surround / Immersive Details — " + file.FileName, Width = 720, Height = 600,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = dolbyText
                };
                ThemeDetailWindow(dolbyWindow, dolbyText);
                dolbyText.Text = file.SurroundImmersiveDetail;
                dolbyWindow.ShowDialog();
                return;
            }
            ErrorDialog.ShowWarning("TrueHD", "Analyze a TrueHD/MLP file to view its verification details. Container input requires extended formats.", this); return;
        }
        var details = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Text = file.DolbyAudioDetail + Environment.NewLine + Environment.NewLine + file.TrueHd.Detail, Margin = new Thickness(0, 12, 0, 12) };
        details.Text = file.SurroundImmersiveDetail + Environment.NewLine + Environment.NewLine + file.TrueHd.Detail;
        var presentation = new ComboBox { ItemsSource = new[] { "0 — Stereo presentation", "1 — Six-channel presentation", "2 — Eight-channel presentation", "3 — Highest available presentation" }, SelectedIndex = file.TrueHd.RequestedPresentation, Margin = new Thickness(0, 8, 0, 8) };
        var tracks = new ComboBox { ItemsSource = file.TrueHd.Tracks, DisplayMemberPath = "Title", SelectedValuePath = "Index", SelectedValue = file.TrueHd.TrackIndex, Margin = new Thickness(0, 8, 0, 8), Visibility = file.TrueHd.Tracks.Count > 1 ? Visibility.Visible : Visibility.Collapsed };
        // Include track indices and languages even when the container has no title tags.
        tracks.DisplayMemberPath = "";
        var refresh = new Button { Content = "Analyze selected presentation", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(12, 6, 12, 6) };
        var panel = new DockPanel { Margin = new Thickness(18) };
        var actions = new StackPanel(); actions.Children.Add(tracks); actions.Children.Add(presentation); actions.Children.Add(refresh);
        DockPanel.SetDock(actions, Dock.Bottom); panel.Children.Add(actions); panel.Children.Add(details);
        var window = new Window { Owner = this, Title = "TrueHD Verification — " + file.FileName, Width = 720, Height = 600, Content = panel, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        ThemeDetailWindow(window, details);
        refresh.Click += async (_, _) =>
        {
            refresh.IsEnabled = false;
            using var cancellation = new CancellationTokenSource();
            EventHandler close = (_, _) => cancellation.Cancel(); window.Closed += close;
            try
            {
                if (AudioFileStamp.Capture(file.FilePath) is not { } source)
                {
                    details.Text = "The recording is unavailable.";
                    return;
                }
                var updated = await AnalyzeTrueHdPresentationAsync(source.Path, tracks.SelectedValue as int?,
                    presentation.SelectedIndex, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                if (!_sourcePositions.ContainsKey(file)) return;
                if (!string.Equals(file.FilePath, source.Path, StringComparison.OrdinalIgnoreCase) || !source.IsCurrent())
                {
                    details.Text = "The recording changed during analysis. Previous results were retained.";
                    return;
                }
                file.CopyAnalysisFrom(updated);
                details.Text = updated.SurroundImmersiveDetail + Environment.NewLine + Environment.NewLine + updated.TrueHdDetail;
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            { details.Text = "Analysis timed out. Previous results were retained."; }
            catch (OperationCanceledException) { }
            catch (Exception e) { details.Text = e.Message; }
            finally { window.Closed -= close; refresh.IsEnabled = true; }
        };
        window.ShowDialog();
        await Task.CompletedTask;
    }
}
