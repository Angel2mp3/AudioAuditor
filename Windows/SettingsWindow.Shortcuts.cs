using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class SettingsWindow
{
    private StackPanel? _shortcutRowsHost;
    private TextBlock? _shortcutError;
    private readonly Dictionary<string, TextBox> _shortcutBoxes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> _shortcutChangeButtons = new(StringComparer.Ordinal);
    private string? _shortcutCaptureId;

    private TabItem CreateShortcutCategory()
    {
        var content = new StackPanel { Margin = new Thickness(12, 14, 12, 14) };
        content.Children.Add(new TextBlock { Text = "Keyboard Shortcuts", FontSize = 16, FontWeight = FontWeights.SemiBold });
        content.Children.Add(new TextBlock
        {
            Text = "Choose shortcuts for file-menu actions. They use the current selection while the library is visible, outside text entry, menus and dialogs.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8)
        });
        content.Children.Add(new TextBlock
        {
            Text = "F6 / Shift+F6 moves between main areas. Tab / Shift+Tab moves within an area. Ctrl+O adds files, Ctrl+Shift+O adds a folder, Ctrl+, opens Settings, and Ctrl+F searches. Arrows operate the focused control; seek sliders use arrows for 5 seconds and Page Up/Down for 30 seconds. Outside controls, arrows seek or change volume. Enter plays the focused library selection; Delete removes it. Shift+F10 or the Menu key opens its menu. Custom file assignments take priority in the library.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
        });
        var resetAll = new Button { Content = "Reset All Shortcuts", Style = (Style)FindResource("SmallButton"),
            HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 4, 10, 4) };
        resetAll.Click += (_, _) =>
        {
            if (!ErrorDialog.Confirm("Reset All Shortcuts",
                "Restore all file-action shortcuts to their defaults? Custom assignments will be removed.",
                this, confirmLabel: "Reset", cancelLabel: "Cancel")) return;
            CancelShortcutCapture();
            if (ThemeManager.TryResetFileShortcuts(out string error)) UpdateShortcutBoxes();
            _shortcutError!.Text = error;
        };
        content.Children.Add(resetAll);
        _shortcutError = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
        content.Children.Add(_shortcutError);
        _shortcutRowsHost = new StackPanel();
        content.Children.Add(_shortcutRowsHost);
        Loaded += (_, _) => EnsureShortcutRowsIfSelected();
        return new TabItem { Header = "Keyboard Shortcuts", Tag = "shortcuts", Content = new ScrollViewer
            { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
    }

    private void EnsureShortcutRowsIfSelected()
    {
        if (SettingsTabControl.SelectedItem is TabItem { Tag: "shortcuts" }) EnsureShortcutRows();
        else CancelShortcutCapture();
    }

    private void EnsureShortcutRows()
    {
        if (_shortcutRowsHost == null || _shortcutBoxes.Count > 0) return;
        foreach (var group in FileActionShortcuts.Actions.GroupBy(a => a.Group))
        {
            _shortcutRowsHost.Children.Add(new TextBlock { Text = group.Key, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 6) });
            foreach (var action in group)
            {
                var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(145) });
                for (int i = 0; i < 3; i++) row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var label = new Label { Content = new TextBlock { Text = action.Label, TextWrapping = TextWrapping.Wrap },
                    VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(0, 4, 8, 4) };
                label.SetResourceReference(ForegroundProperty, "TextPrimary");
                label.SetResourceReference(FontFamilyProperty, "AppFontFamily");
                var box = new TextBox { IsReadOnly = true, Text = FileActionShortcuts.Display(ThemeManager.FileShortcut(action.Id)),
                    Tag = action.Id, Margin = new Thickness(0, 0, 6, 0), VerticalContentAlignment = VerticalAlignment.Center,
                    ToolTip = action.BuiltInGesture.Length > 0 ? $"Built-in key: {action.BuiltInGesture}. This assignment adds another shortcut." : "Select Change, then press a shortcut. Escape cancels." };
                System.Windows.Automation.AutomationProperties.SetName(box, action.Label + " shortcut");
                box.PreviewKeyDown += CaptureFileShortcut;
                box.LostKeyboardFocus += (_, _) => { if (_shortcutCaptureId == action.Id) CancelShortcutCapture(); };
                label.Target = box;
                row.Children.Add(label); Grid.SetColumn(box, 1); row.Children.Add(box);
                Button AddButton(string caption, int column, Action clicked)
                {
                    var button = new Button { Content = caption, Style = (Style)FindResource("SmallButton"),
                        Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 4, 0) };
                    System.Windows.Automation.AutomationProperties.SetName(button, caption + " " + action.Label + " shortcut");
                    button.Click += (_, _) => clicked();
                    Grid.SetColumn(button, column); row.Children.Add(button); return button;
                }
                _shortcutChangeButtons[action.Id] = AddButton("Change", 2, () => BeginShortcutCapture(action.Id));
                AddButton("Clear", 3, () => SetShortcut(action.Id, ""));
                AddButton("Reset", 4, () => SetShortcut(action.Id, null));
                _shortcutBoxes[action.Id] = box;
                _shortcutRowsHost.Children.Add(row);
            }
        }
    }

    private void BeginShortcutCapture(string id)
    {
        CancelShortcutCapture();
        _shortcutCaptureId = id;
        _shortcutError!.Text = "";
        _shortcutBoxes[id].Text = "Press shortcut…";
        _shortcutBoxes[id].Focus();
    }

    private void CancelShortcutCapture()
    {
        _shortcutCaptureId = null;
        UpdateShortcutBoxes();
    }

    private void UpdateShortcutBoxes()
    {
        foreach (var pair in _shortcutBoxes) pair.Value.Text = FileActionShortcuts.Display(ThemeManager.FileShortcut(pair.Key));
    }

    private void SetShortcut(string id, string? value)
    {
        CancelShortcutCapture();
        ThemeManager.TrySetFileShortcut(id, value, out string error);
        _shortcutError!.Text = error;
        UpdateShortcutBoxes();
    }

    private void CaptureFileShortcut(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { Tag: string id } || _shortcutCaptureId != id) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Tab) { CancelShortcutCapture(); return; }
        if (key == Key.F4 && (Keyboard.Modifiers & ModifierKeys.Alt) != 0) { CancelShortcutCapture(); return; }
        e.Handled = true;
        if (key == Key.Escape) { CancelShortcutCapture(); return; }
        if (e.IsRepeat || key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt) return;
        if (Keyboard.IsKeyDown(Key.RightAlt)) { _shortcutError!.Text = "AltGr is used for typing and cannot be recorded as a shortcut."; return; }
        try
        {
            string value = new KeyGestureConverter().ConvertToInvariantString(new KeyGesture(key, Keyboard.Modifiers)) ?? "";
            SetShortcut(id, value);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            CancelShortcutCapture();
            _shortcutError!.Text = "Use Ctrl or Alt with a key, or an available function key.";
        }
    }
}
