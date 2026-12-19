using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private void FileGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        while (source != null && source is not DataGridRow && source is not System.Windows.Controls.Primitives.DataGridColumnHeader)
            source = UiTree.GetParent(source);
        if (source is DataGridRow row)
        {
            if (!FileGrid.SelectedItems.Contains(row.Item)) FileGrid.SelectedItem = row.Item;
        }
        else if (source == null) FileGrid.UnselectAll();
    }

    private void Menu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu) menu.ConstrainToWorkArea();
    }

    private void MenuItem_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is MenuItem item) item.MaxHeight = WindowExtensions.MenuHeight(item);
    }
}
