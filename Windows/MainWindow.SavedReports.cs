using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using Microsoft.Win32;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private readonly SavedReportLibrary _reportLibrary = new();

    /// <summary>
    /// Keeps a snapshot of every report opened from outside the library, so it stays reopenable from
    /// Saved Report History after the original file moves. A failed snapshot never fails the import.
    /// </summary>
    private async Task SaveReportSnapshotAsync(string path, IReadOnlyList<AudioFileInfo> rows, List<string> problems, CancellationToken token)
    {
        if (_reportLibrary.Owns(path)) return;
        try { await Task.Run(() => _reportLibrary.Save(rows, Path.GetFileName(path), token), token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            problems.Add($"{Path.GetFileName(path)}: the report was opened, but no history snapshot was saved ({ex.Message}).");
        }
    }

    private void OpenSavedReports_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open saved analysis reports",
            Filter = "AudioAuditor Reports|*.csv;*.txt;*.xlsx;*.pdf;*.docx;*.json;*.jsonl|All Files|*.*",
            Multiselect = true
        };
        if (dialog.ShowDialog(this) == true)
            ObserveUiTask(PrepareAndAnalyzeAsync(dialog.FileNames), "Open saved reports");
    }

    private void SavedReportHistory_Click(object sender, RoutedEventArgs e)
    {
        var list = new ListBox { BorderThickness = new Thickness(0) };
        list.SetResourceReference(Control.BackgroundProperty, "InputBg");
        list.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
        var open = new Button { Content = "Open saved results", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 10, 0) };
        var delete = new Button { Content = "Delete selected snapshot", Padding = new Thickness(12, 4, 12, 4) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(open);
        buttons.Children.Add(delete);
        var panel = new DockPanel { Margin = new Thickness(18) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        panel.Children.Add(list);
        var window = new Window
        {
            Owner = this, Title = "Saved Report History", Width = 780, Height = 450,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel
        };
        ThemedTitleBar.Attach(window);
        window.SetResourceReference(Control.BackgroundProperty, "WindowBg");
        window.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
        window.SetResourceReference(Control.FontFamilyProperty, "AppFontFamily");
        WindowWorkArea.Attach(window);

        void Reload()
        {
            list.ItemsSource = _reportLibrary.List();
            open.IsEnabled = delete.IsEnabled = list.Items.Count > 0;
        }
        open.Click += (_, _) =>
        {
            if (list.SelectedItem is not SavedReportEntry entry) return;
            window.Close();
            ObserveUiTask(PrepareAndAnalyzeAsync(new[] { entry.Path }), "Open saved report");
        };
        list.MouseDoubleClick += (_, _) => open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        delete.Click += (_, _) =>
        {
            if (list.SelectedItem is not SavedReportEntry entry) return;
            if (!ErrorDialog.Confirm("Delete snapshot", "Delete this saved report snapshot? Source recordings and exported reports are kept.", window)) return;
            try { _reportLibrary.Delete(entry); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ErrorDialog.Show("Snapshot could not be deleted", ex.Message, window);
            }
            Reload();
        };
        Reload();
        window.ShowDialog();
    }
}
