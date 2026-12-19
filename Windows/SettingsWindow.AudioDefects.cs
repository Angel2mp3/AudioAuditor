using System.Windows;
using System.Windows.Controls;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class SettingsWindow
{
    private void BuildAudioDefectControls(StackPanel analysis)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        panel.SetResourceReference(ForegroundProperty, "TextPrimary");
        var enabled = new CheckBox { Content = "Scan for suspected audio defects", FontSize = 12,
            IsChecked = ThemeManager.AudioDefectsEnabled,
            ToolTip = "Find suspected clicks, dropouts, stuck samples, repeated audio and abrupt cuts. Separate from corruption checks; intentional sounds can resemble defects." };
        var sensitivity = new ComboBox { ItemsSource = Enum.GetValues<AudioDefectSensitivity>(),
            SelectedItem = ThemeManager.AudioDefectSensitivity, Width = 180, HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 8, 0, 0), ToolTip = "Conservative reduces false alarms. Sensitive includes weaker evidence." };
        panel.Children.Add(enabled); panel.Children.Add(sensitivity);
        bool restoring = false;
        void Save()
        {
            if (restoring) return;
            try
            {
                ThemeManager.AudioDefectSensitivity = (AudioDefectSensitivity)sensitivity.SelectedItem;
                ThemeManager.AudioDefectsEnabled = enabled.IsChecked == true;
            }
            catch (Exception ex)
            {
                restoring = true; enabled.IsChecked = ThemeManager.AudioDefectsEnabled;
                sensitivity.SelectedItem = ThemeManager.AudioDefectSensitivity; restoring = false;
                MessageBox.Show(this, ex.Message, "Could not save audio defect settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        enabled.Checked += (_, _) => Save(); enabled.Unchecked += (_, _) => Save();
        sensitivity.SelectionChanged += (_, _) => Save();
        ExtraChecksHost.Children.Add(panel);
    }
}
