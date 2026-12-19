using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace AudioQualityChecker.Services;

public static class FolderHeaderLayout
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(FolderHeaderLayout), new PropertyMetadata(false, Changed));
    public static void SetEnabled(DependencyObject target, bool value) => target.SetValue(EnabledProperty, value);
    public static bool GetEnabled(DependencyObject target) => (bool)target.GetValue(EnabledProperty);

    private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is Border border && args.NewValue is true) border.Loaded += Loaded;
    }

    private static void Loaded(object sender, RoutedEventArgs args)
    {
        var border = (Border)sender;
        if (border.Child is not DockPanel dock || dock.Children.Count != 2) return;
        DependencyObject? parent = border;
        while (parent != null && parent is not ScrollViewer) parent = VisualTreeHelper.GetParent(parent);
        if (parent is not ScrollViewer scroll) return;
        var summary = (TextBlock)dock.Children[0];
        var path = (TextBlock)dock.Children[1];
        dock.Children.Clear();
        summary.Margin = default;
        summary.TextTrimming = TextTrimming.CharacterEllipsis;
        var panel = new HeaderPanel();
        panel.Children.Add(path);
        panel.Children.Add(summary);
        panel.SetBinding(HeaderPanel.ViewportProperty, new Binding(nameof(ScrollViewer.ViewportWidth)) { Source = scroll });
        border.Child = panel;
        var width = new MultiBinding { Converter = new HeaderWidthConverter() };
        width.Bindings.Add(new Binding(nameof(ScrollViewer.ViewportWidth)) { Source = scroll });
        width.Bindings.Add(new Binding(nameof(ScrollViewer.ExtentWidth)) { Source = scroll });
        border.SetBinding(FrameworkElement.WidthProperty, width);
    }

    private sealed class HeaderWidthConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
            values.OfType<double>().Where(double.IsFinite).DefaultIfEmpty(0).Max();
        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }

    private sealed class HeaderPanel : Panel
    {
        internal static readonly DependencyProperty ViewportProperty = DependencyProperty.Register(
            "Viewport", typeof(double), typeof(HeaderPanel), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));
        private double _pathWidth, _summaryWidth;
        protected override Size MeasureOverride(Size available)
        {
            const double gap = 8;
            double width = Math.Max(0, (double)GetValue(ViewportProperty) - 16);
            var path = Children[0]; var summary = Children[1];
            path.Measure(new Size(double.PositiveInfinity, available.Height));
            summary.Measure(new Size(double.PositiveInfinity, available.Height));
            double summaryNatural = summary.DesiredSize.Width;
            _pathWidth = Math.Min(path.DesiredSize.Width, Math.Max(0, width - gap - summaryNatural));
            if (summaryNatural + gap > width) _pathWidth = Math.Min(path.DesiredSize.Width, width * .4);
            _summaryWidth = Math.Max(0, Math.Min(summaryNatural, width - _pathWidth - gap));
            path.Measure(new Size(_pathWidth, available.Height));
            summary.Measure(new Size(_summaryWidth, available.Height));
            return new Size(_pathWidth + gap + _summaryWidth, Math.Max(path.DesiredSize.Height, summary.DesiredSize.Height));
        }
        protected override Size ArrangeOverride(Size size)
        {
            Children[0].Arrange(new Rect(0, 0, _pathWidth, size.Height));
            Children[1].Arrange(new Rect(_pathWidth + 8, 0, _summaryWidth, size.Height));
            return size;
        }
    }
}
