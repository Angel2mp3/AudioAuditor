using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private void ConfigureImmersiveColumn()
    {
        var retired = FileGrid.Columns.FirstOrDefault(column => Equals(column.Header, "8D"));
        if (retired != null) FileGrid.Columns.Remove(retired);
        var combined = FileGrid.Columns.OfType<DataGridTextColumn>().Single(column => Equals(column.Header, "Surround / Immersive"));
        combined.Binding = new Binding(nameof(AudioFileInfo.SurroundImmersiveDisplay));
        combined.SortMemberPath = nameof(AudioFileInfo.SurroundImmersiveDisplay);
        var style = new Style(typeof(TextBlock), combined.ElementStyle);
        style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(nameof(AudioFileInfo.SurroundImmersiveDetail))));
        combined.ElementStyle = style;

        void Reveal()
        {
            _sessionHiddenColumns.Remove("TrueHD");
            combined.Visibility = Visibility.Visible;
        }
        ThemeManager.SurroundColumnRevealed += Reveal;
        Closed += (_, _) => ThemeManager.SurroundColumnRevealed -= Reveal;
    }

    internal static void RemoveRetiredEightDLayout(Dictionary<string, (int DisplayIndex, double Width)> layout)
    {
        if (!layout.Remove("8D", out var retired) || retired.DisplayIndex < 0) return;
        foreach (string header in layout.Keys.ToArray())
        {
            var entry = layout[header];
            if (entry.DisplayIndex > retired.DisplayIndex)
                layout[header] = (entry.DisplayIndex - 1, entry.Width);
        }
    }

    internal Window CreateSpatialMotionDetailsWindow(AudioFileInfo file)
    {
        var details = new TextBox
        {
            Text = file.SurroundImmersiveDetail, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(18)
        };
        var window = new Window
        {
            Owner = this, Title = "Surround / Immersive Details — " + file.FileName, Width = 720, Height = 600,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = details
        };
        ThemeDetailWindow(window, details);
        WindowWorkArea.Attach(window);
        return window;
    }
}
