using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private void InitializeKeyboardNavigation()
    {
        SeekSlider.PreviewKeyDown += SeekSliderKeyboard;
        NpSeekSlider.PreviewKeyDown += SeekSliderKeyboard;
        var dismiss = new Dictionary<FrameworkElement, Action>
        {
            [DonationOverlay] = () => HideDonationOverlay(),
            [Donation30DayOverlay] = () => Donation30DayClose_Click(this, new RoutedEventArgs()),
            [FeedbackOneHourOverlay] = () => FeedbackClose_Click(this, new RoutedEventArgs()),
            [FeatureConfigOverlay] = () => HideFeatureConfigOverlay(),
            [CosmicPrivacyOverlay] = () => CosmicPrivacyDecline_Click(this, new RoutedEventArgs()),
            [CosmicBatchOverlay] = () => HideCosmicBatchOverlay(false),
            [CosmicNoticeOverlay] = () => HideCosmicNotice(),
            [UpdateOverlay] = () => UpdateOverlay.Visibility = Visibility.Collapsed,
            [RestoreSessionOverlay] = () => RestoreSessionDismiss_Click(this, new RoutedEventArgs()),
            [ThemedDialogOverlay] = () => HideThemedDialog(),
            [WrappedOverlay] = () => HideWrappedOverlay(),
            [WrappedResetConfirmOverlay] = () => WrappedResetConfirmCancel_Click(this, new RoutedEventArgs())
        };
        foreach (var pair in dismiss)
        {
            var overlay = pair.Key;
            IInputElement? returnFocus = null;
            KeyboardNavigation.SetTabNavigation(overlay, KeyboardNavigationMode.Cycle);
            KeyboardNavigation.SetControlTabNavigation(overlay, KeyboardNavigationMode.Cycle);
            overlay.IsVisibleChanged += (_, args) =>
            {
                if (args.NewValue is true)
                {
                    returnFocus = Keyboard.FocusedElement;
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (overlay.IsVisible) overlay.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                    }, DispatcherPriority.Loaded);
                }
                else if (returnFocus is UIElement { IsVisible: true, IsEnabled: true } previous) previous.Focus();
                if (!overlay.IsVisible) DrainStartupActions();
            };
            overlay.KeyDown += (_, args) =>
            {
                if (args.Handled || args.Key != Key.Escape) return;
                pair.Value(); args.Handled = true;
            };
        }
        NpCoverBorder.Focusable = true;
        NpCoverBorder.SetResourceReference(Control.FocusVisualStyleProperty, SystemParameters.FocusVisualStyleKey);
        System.Windows.Automation.AutomationProperties.SetName(NpCoverBorder, "Edit current track metadata");
        NpCoverBorder.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter || args.IsRepeat) return;
            _npLastCoverClick = DateTime.UtcNow;
            NpCoverBorder_MouseDoubleClick(NpCoverBorder, new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left));
            args.Handled = true;
        };
    }

    private void SeekSliderKeyboard(object sender, KeyEventArgs args)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (!SeekBarInput.TryKeyboardPosition(args.Key, ((Slider)sender).Value, _player.TotalDuration.TotalSeconds, out double seconds)) return;
        CommitPlayerSeek(seconds);
        args.Handled = true;
    }

    private bool TryBuiltInLibraryKey(Key key, ModifierKeys modifiers, bool repeat)
    {
        if (modifiers != ModifierKeys.None || !FileGrid.IsKeyboardFocusWithin || !FileShortcutContextAvailable()) return false;
        string? action = key switch { Key.Enter => "PlayFile", Key.Delete => "RemoveFromList", _ => null };
        if (action == null) return false;
        // Preview routing keeps DataGrid's native Enter handling from consuming the Play command.
        if (!repeat && CanExecuteFileAction(action)) FileActionShortcuts.ById[action].Command.Execute(null, FileGrid);
        return true;
    }

    private bool TryNavigationShortcut(Key key, ModifierKeys modifiers, bool repeat, bool altGr)
    {
        if (altGr || _guidanceOpen || _fileShortcutOverlays.Any(overlay => overlay.IsVisible)) return false;
        if (key == Key.F6 && modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            if (repeat) return true;
            FrameworkElement[] regions = _npVisible
                ? new FrameworkElement[] { NpControlsPanel.IsVisible ? NpControlsSearch : NpControlsButton, NpLyricsScroller, NpPlayPauseBtn, NpSeekSlider, NpVolumeSlider }
                : new FrameworkElement[] { ToolbarCommands, SearchBox, FileGrid, BtnPlayPause, SeekSlider, VolumeSlider };
            regions = regions.Where(region => region.IsVisible && region.IsEnabled).ToArray();
            int current = Array.FindIndex(regions, region => region.IsKeyboardFocusWithin);
            int direction = modifiers == ModifierKeys.Shift ? -1 : 1;
            for (int step = 1; step <= regions.Length; step++)
            {
                int index = ((current < 0 ? (direction > 0 ? -1 : 0) : current) + step * direction + regions.Length * 2) % regions.Length;
                var region = regions[index];
                if (region is ToolBar or ScrollViewer)
                {
                    if (region.MoveFocus(new TraversalRequest(FocusNavigationDirection.First))) return true;
                }
                else if (region.Focus()) return true;
            }
            return false;
        }
        if (HasKeyboardPopupFocus()) return false;
        if (key == Key.OemComma && modifiers == ModifierKeys.Control)
        { if (!repeat) Settings_Click(this, new RoutedEventArgs()); return true; }
        if (key == Key.O && modifiers == ModifierKeys.Control)
        { if (!repeat) AddFiles_Click(this, new RoutedEventArgs()); return true; }
        if (key == Key.O && modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        { if (!repeat) AddFolder_Click(this, new RoutedEventArgs()); return true; }
        return false;
    }

    private static bool FocusedControlOwnsNavigation()
    {
        for (DependencyObject? element = Keyboard.FocusedElement as DependencyObject; element != null; element = UiTree.GetParent(element))
            if (element is Control and not Window || element is TextBlock { Focusable: true }) return true;
        return false;
    }
}
