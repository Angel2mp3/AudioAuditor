using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Controls;
using System.Windows.Media;
using System.Globalization;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private bool _folderGroupingReady;
    private bool _changingFolderGrouping;
    private Style? _groupedRowStyle;

    private void InitializeFolderGrouping()
    {
        ConfigureGroupedRowStyle(ThemeManager.GroupFilesByFolder);
        ConfigureFlatRowHeight(ThemeManager.GroupFilesByFolder);
        if (ThemeManager.GroupFilesByFolder)
            _filteredView!.GroupDescriptions.Add(new PropertyGroupDescription(nameof(AudioFileInfo.FolderPath)));
        FolderGroupingToggle.IsChecked = ThemeManager.GroupFilesByFolder;
        _folderGroupingReady = true;
    }

    private void FolderGrouping_Changed(object sender, RoutedEventArgs e)
    {
        if (_folderGroupingReady && !_changingFolderGrouping)
            SetFolderGrouping(FolderGroupingToggle.IsChecked == true, persist: true);
    }

    internal void SetFolderGrouping(bool grouped, bool persist = false)
    {
        if (_filteredView == null) return;
        _changingFolderGrouping = true;
        try
        {
            var selected = FileGrid.SelectedItems.OfType<AudioFileInfo>().ToArray();
            var current = FileGrid.CurrentItem;
            // This scope changes view settings only. It never yields or publishes source rows.
            using (_filteredView.DeferRefresh())
            {
                ConfigureFlatRowHeight(grouped);
                _filteredView.GroupDescriptions.Clear();
                if (grouped) _filteredView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(AudioFileInfo.FolderPath)));
            }
            ConfigureGroupedRowStyle(grouped);
            var remainingSelection = FileGrid.SelectedItems.OfType<AudioFileInfo>().ToHashSet(ReferenceEqualityComparer.Instance);
            foreach (var row in selected)
                if (_filteredView.Contains(row) && remainingSelection.Add(row)) FileGrid.SelectedItems.Add(row);
            if (current is AudioFileInfo file && _filteredView.Contains(file)) FileGrid.CurrentItem = file;
            FolderGroupingToggle.IsChecked = grouped;
            if (persist)
            {
                ThemeManager.GroupFilesByFolder = grouped;
                ThemeManager.SavePlayOptionsDebounced();
            }
        }
        finally { _changingFolderGrouping = false; }
    }

    private void ConfigureGroupedRowStyle(bool grouped)
    {
        if (grouped && _groupedRowStyle == null)
        {
            // A recycled group temporarily detaches its rows from the grid. Keep the same
            // cell template in scope so WPF can reuse each cell's content presenter.
            _groupedRowStyle = new Style(typeof(DataGridRow), FileGrid.RowStyle);
            _groupedRowStyle.Resources[typeof(DataGridCell)] = FileGrid.CellStyle;
        }
        if (_groupedRowStyle != null)
            FileGrid.RowStyle = grouped ? _groupedRowStyle : _groupedRowStyle.BasedOn;
    }

    private void ConfigureFlatRowHeight(bool grouped)
    {
        // Virtualized columns must not change row height as different cells become visible.
        // The same font-derived height also keeps flat-view row virtualization bounded.
        FileGrid.SetResourceReference(Control.FontFamilyProperty, "AppFontFamily");
        FileGrid.SetBinding(DataGrid.RowHeightProperty, new Binding(nameof(Control.FontFamily))
        {
            Source = FileGrid, Converter = new FlatRowHeightConverter()
        });
    }

    private sealed class FlatRowHeightConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            Math.Ceiling(14 * (value is FontFamily font ? font.LineSpacing : 1.4) + 8);
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
