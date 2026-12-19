using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace AudioQualityChecker.Services;

public static class DropdownDismissal
{
    public static readonly DependencyProperty ToggleOnAnchorClickProperty = DependencyProperty.RegisterAttached(
        "ToggleOnAnchorClick", typeof(bool), typeof(DropdownDismissal), new PropertyMetadata(false, Changed));
    public static void SetToggleOnAnchorClick(DependencyObject target, bool value) => target.SetValue(ToggleOnAnchorClickProperty, value);
    public static bool GetToggleOnAnchorClick(DependencyObject target) => (bool)target.GetValue(ToggleOnAnchorClickProperty);

    private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is Popup popup)
        {
            if ((bool)args.NewValue) popup.Closed += PopupClosed;
            else popup.Closed -= PopupClosed;
        }
        else if (target is ContextMenu menu)
        {
            if ((bool)args.NewValue) menu.Closed += MenuClosed;
            else menu.Closed -= MenuClosed;
        }
    }

    private static void PopupClosed(object? sender, EventArgs args) => SuppressReopen(((Popup)sender!).PlacementTarget);
    private static void MenuClosed(object sender, RoutedEventArgs args) => SuppressReopen(((ContextMenu)sender).PlacementTarget);

    private static void SuppressReopen(UIElement? target)
    {
        if (target is not ButtonBase anchor || Mouse.LeftButton != MouseButtonState.Pressed
            || !new Rect(anchor.RenderSize).Contains(Mouse.GetPosition(anchor))) return;
        PreventAnchorReopen(anchor);
    }

    internal static void PreventAnchorReopen(ButtonBase anchor)
    {
        // Outside-click dismissal runs before the anchor receives the same click.
        // Consume its remaining down/up events so it cannot immediately reopen the menu.
        var expiry = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromSeconds(1) };
        MouseButtonEventHandler? suppress = null;
        void Detach()
        {
            expiry.Stop();
            anchor.RemoveHandler(UIElement.PreviewMouseLeftButtonDownEvent, suppress!);
            anchor.RemoveHandler(UIElement.PreviewMouseLeftButtonUpEvent, suppress!);
        }
        suppress = (_, input) =>
        {
            input.Handled = true;
            if (input.RoutedEvent == UIElement.PreviewMouseLeftButtonUpEvent) Detach();
        };
        anchor.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, suppress, true);
        anchor.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, suppress, true);
        expiry.Tick += (_, _) => Detach();
        expiry.Start();
    }
}
