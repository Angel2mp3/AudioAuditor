using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private void AddDropdown_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = !menu.IsOpen;
    }
}
