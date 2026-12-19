using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class SettingsWindow
{
    private static readonly string[] LegacyCategoryIds = { "appearance", "playback", "analysis", "files", "export", "integrations", "about" };
    private static readonly Lazy<Task<HashSet<string>>> InstalledFontNames = new(() => Task.Run(() =>
        new HashSet<string>(Fonts.SystemFontFamilies.Select(f => f.Source), StringComparer.OrdinalIgnoreCase)));
    private bool _fontPickerLoaded;
    private bool _fontPickerSyncing;
    private bool _detectorStatusRequested;

    private async void RequestDetectorPackStatus()
    {
        if (!IsLoaded || _detectorStatusRequested || SettingsTabControl.SelectedItem is not TabItem { Tag: "analysis" }) return;
        _detectorStatusRequested = true;
        var status = await Task.Run(LocalNeuralDetectorPackService.GetStatus);
        if (!IsLoaded) return;
        AiDetectorPackStatusText.Text = status.Available
            ? $"Local AudioSeal/PerTh pack: verified ({status.Version})."
            : $"Local AudioSeal/PerTh pack: {status.Message}";
    }

    private void BuildSettingsCategories()
    {
        var old = SettingsTabControl.Items.Cast<TabItem>().ToArray();
        var np = new StackPanel { Margin = new Thickness(12, 14, 12, 14) };
        var performance = new StackPanel { Margin = new Thickness(12, 14, 12, 14) };
        void Move(FrameworkElement section, Panel destination, string? advancedTitle = null)
        {
            ((Panel)section.Parent).Children.Remove(section);
            if (advancedTitle == null) destination.Children.Add(section);
            else
            {
                var expander = new Expander { Header = advancedTitle, Content = section, Margin = new Thickness(0, 10, 0, 10) };
                expander.SetResourceReference(Expander.ForegroundProperty, "TextPrimary");
                destination.Children.Add(expander);
            }
        }
        var heading = new TextBlock { Text = "Now Playing", FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        np.Children.Add(heading);
        // Keep the original controls, names, bindings, event handlers and values intact.
        var appearanceGrid = (Grid)NpPlaybarAnimationCombo.Parent;
        var npAnimation = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        npAnimation.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        npAnimation.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (var child in appearanceGrid.Children.Cast<UIElement>().Where(c => Grid.GetRow(c) == 6).ToArray())
        {
            appearanceGrid.Children.Remove(child);
            Grid.SetRow(child, 0);
            if (child is TextBlock label) label.Text = "Playbar animation:";
            npAnimation.Children.Add(child);
        }
        np.Children.Add(npAnimation);
        Move(NpColorScopeSection, np);
        Move(NpVisualSettingsSection, np, "Background & color effects");
        Move(NpVisualizerCycleSection, np, "Visualizer cycle details");
        Move(NpVisualizerVolumeSection, np);
        Move(NpSearchSettingsSection, np);
        Move(MotionSettingsSection, performance);
        Move(PerformanceSettingsSection, performance);

        TabItem Category(string title, string id, StackPanel content) => new()
        { Header = title, Tag = id, Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = content } };
        for (int i = 0; i < old.Length; i++) old[i].Tag = LegacyCategoryIds[i];
        old[1].Header = "Playback & Audio";
        old[3].Header = "Files & Cache";
        SettingsTabControl.Items.Clear();
        foreach (var tab in new[] { old[2], old[0], Category("Now Playing", "now-playing", np), old[1], old[3],
                     Category("Performance", "performance", performance), CreateShortcutCategory(), old[5], old[4], old[6] })
            SettingsTabControl.Items.Add(tab);
        SelectLegacyCategory(ThemeManager.LastSettingsTab);
        AddExtendedFormatsCategory();
        SelectCategory(ThemeManager.LastSettingsCategory);
        BuildGuidanceControls();
    }

    public void SelectLegacyCategory(int index) => SelectCategory(LegacyCategoryIds.ElementAtOrDefault(index) ?? "appearance");

    public void SelectCategory(string? id)
    {
        var tab = SettingsTabControl.Items.OfType<TabItem>().FirstOrDefault(t => string.Equals(t.Tag as string, id, StringComparison.Ordinal));
        if (tab == null) return;
        SettingsTabControl.SelectedItem = tab;
    }

    private async void AppFontPicker_Opened(object? sender, EventArgs e)
    {
        if (_fontPickerLoaded) return;
        HashSet<string> installed;
        try { installed = await InstalledFontNames.Value; }
        catch (Exception ex)
        {
            if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex);
            return;
        }
        if (_fontPickerLoaded) return;
        _fontPickerSyncing = true;
        try
        {
            foreach (string font in ThemeManager.BuiltInFontFamilies.Where(installed.Contains))
                if (!AppFontCombo.Items.Contains(font)) AppFontCombo.Items.Add(font);
            _fontPickerLoaded = true;
        }
        finally { _fontPickerSyncing = false; }
    }
}
