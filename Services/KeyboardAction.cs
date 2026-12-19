using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AudioQualityChecker.Services;

public static class KeyboardAction
{
    public static readonly DependencyProperty EventProperty = DependencyProperty.RegisterAttached(
        "Event", typeof(string), typeof(KeyboardAction), new PropertyMetadata(null, Changed));
    public static void SetEvent(DependencyObject target, string value) => target.SetValue(EventProperty, value);
    public static string? GetEvent(DependencyObject target) => (string?)target.GetValue(EventProperty);

    private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not FrameworkElement element) return;
        element.KeyDown -= Activate;
        if (args.NewValue is not string) return;
        element.Focusable = true;
        KeyboardNavigation.SetIsTabStop(element, true);
        element.SetResourceReference(Control.FocusVisualStyleProperty, SystemParameters.FocusVisualStyleKey);
        element.KeyDown += Activate;
    }

    private static void Activate(object sender, KeyEventArgs args)
    {
        if (args.Handled || args.Key is not (Key.Enter or Key.Space) || Keyboard.Modifiers != ModifierKeys.None) return;
        var element = (FrameworkElement)sender;
        if (!args.IsRepeat)
        {
            var routedEvent = GetEvent(element) switch
            {
                "PreviewMouseLeftButtonDown" => UIElement.PreviewMouseLeftButtonDownEvent,
                "MouseLeftButtonUp" => UIElement.MouseLeftButtonUpEvent,
                _ => UIElement.MouseLeftButtonDownEvent
            };
            element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = routedEvent });
        }
        args.Handled = true;
    }
}
