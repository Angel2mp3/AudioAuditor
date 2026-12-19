using System.Linq;
using System.Windows;
using AudioQualityChecker.Models;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private void PasteMetadata_Click(object sender, RoutedEventArgs e)
    {
        var selected = FileGrid.SelectedItems.Cast<AudioFileInfo>().ToList();
        if (selected.Count == 0 && FileGrid.SelectedItem is AudioFileInfo current)
            selected.Add(current);
        if (selected.Count == 0) return;

        var dialog = new PasteMetadataWindow(selected, this);
        dialog.ShowDialog();
        if (dialog.MetadataChanged)
            _filteredView?.Refresh();
    }

    private void ConvertFormat_Click(object sender, RoutedEventArgs e)
    {
        var selected = FileGrid.SelectedItems.Cast<AudioFileInfo>().ToList();
        if (selected.Count > 0) ShowBatchFileEditor(selected, BatchEditorTab.Convert);
    }

    private void CleanUpTags_Click(object sender, RoutedEventArgs e)
    {
        var selected = FileGrid.SelectedItems.Cast<AudioFileInfo>().ToList();
        if (selected.Count > 0) ShowBatchFileEditor(selected, BatchEditorTab.CleanUp);
    }
}
