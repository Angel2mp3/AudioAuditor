using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace AudioQualityChecker;

internal static class UiTree
{
    internal static DependencyObject? GetParent(DependencyObject element) => element switch
    {
        ContentElement content => ContentOperations.GetParent(content)
            ?? (content as FrameworkContentElement)?.Parent,
        Visual or Visual3D => VisualTreeHelper.GetParent(element)
            ?? LogicalTreeHelper.GetParent(element),
        _ => LogicalTreeHelper.GetParent(element)
    };
}
