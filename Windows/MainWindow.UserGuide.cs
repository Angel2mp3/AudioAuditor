using System.Windows;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private void UserGuide_Click(object sender, RoutedEventArgs args) => new UserGuideWindow(this).ShowDialog();
}
