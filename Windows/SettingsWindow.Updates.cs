using System.Windows;
using System.Windows.Controls;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class SettingsWindow
{
    private void BuildUpdatePreferences(StackPanel about)
    {
        UpdatePreferences.Initialize();
        ChkCheckForUpdates.Content = "Check for updates";
        if (ChkCheckForUpdates.Parent is Panel updatePanel && updatePanel.Children.IndexOf(ChkCheckForUpdates) + 1 is var descriptionIndex
            && descriptionIndex < updatePanel.Children.Count && updatePanel.Children[descriptionIndex] is TextBlock checkDescription)
            checkDescription.Text = "Checks at startup and periodically while AudioAuditor is open.";
        var policy = UpdatePreferences.Read();
        var automatic = new CheckBox { Content = "Automatically update AudioAuditor on Windows (GUI and CLI)", IsChecked = policy.AutomaticUpdates,
            Margin = new Thickness(0, 10, 0, 4), FontSize = 13 };
        automatic.SetResourceReference(ForegroundProperty, "TextPrimary");
        var description = new TextBlock { Text = "Optional. The GUI installs a verified update on its next launch. The CLI applies it after active commands exit. An installed update may require Windows approval.",
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(22, 0, 0, 10) };
        description.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        var advisories = new CheckBox { Content = "Receive security and serious safety advisories", IsChecked = policy.Advisories, FontSize = 13,
            Margin = new Thickness(0, 4, 0, 4), ToolTip = "Checks for notices affecting this version. Independent of ordinary update checks. Offline mode prevents requests." };
        advisories.SetResourceReference(ForegroundProperty, "TextPrimary");
        bool synchronizing = false;
        void Restore()
        {
            synchronizing = true;
            bool wasInitializing = _initializing;
            _initializing = true;
            try
            {
                var saved = UpdatePreferences.Read();
                automatic.IsChecked = saved.AutomaticUpdates; advisories.IsChecked = saved.Advisories;
                ThemeManager.CheckForUpdates = saved.CheckForUpdates; ChkCheckForUpdates.IsChecked = saved.CheckForUpdates;
            }
            finally { _initializing = wasInitializing; synchronizing = false; }
        }
        Loaded += (_, _) => Restore();
        void SaveAutomatic(object sender, RoutedEventArgs args)
        {
            if (synchronizing) return;
            try
            {
                bool enabled = automatic.IsChecked == true;
                UpdatePreferences.SetAutomatic(enabled);
                if (enabled) { ThemeManager.CheckForUpdates = true; ChkCheckForUpdates.IsChecked = true; }
                (Owner as MainWindow)?.UpdatePolicyChanged();
            }
            catch (Exception ex) { Restore(); MessageBox.Show(this, ex.Message, "Could not save update preference", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
        automatic.Checked += SaveAutomatic; automatic.Unchecked += SaveAutomatic;
        ChkCheckForUpdates.Unchecked += (_, _) =>
        {
            if (synchronizing) return;
            synchronizing = true; automatic.IsChecked = false; synchronizing = false;
            try { UpdatePreferences.SetChecks(false); (Owner as MainWindow)?.UpdatePolicyChanged(); }
            catch (Exception ex) { Restore(); MessageBox.Show(this, ex.Message, "Could not save update preference", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        void SaveAdvisories(object sender, RoutedEventArgs args)
        {
            if (synchronizing) return;
            try { UpdatePreferences.SetAdvisories(advisories.IsChecked == true); (Owner as MainWindow)?.UpdatePolicyChanged(); }
            catch (Exception ex) { Restore(); MessageBox.Show(this, ex.Message, "Could not save advisory preference", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
        advisories.Checked += SaveAdvisories; advisories.Unchecked += SaveAdvisories;
        int index = about.Children.IndexOf(ChkCheckForUpdates) + 2;
        about.Children.Insert(index++, automatic); about.Children.Insert(index++, description); about.Children.Insert(index, advisories);
    }
}
