using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

/// <summary>
/// The Player controls menu and the small popups above the Now Playing bar. The quick settings
/// (equalizer, crossfade, color options, background effects, song lookup) exist once: they sit in
/// their popup, and move into the menu while it is open.
/// </summary>
public partial class MainWindow
{
    private bool _npControlsSyncing;
    private bool _npControlsInitialized;
    private readonly Dictionary<string, CheckBox> _npControlToggles = new();
    private readonly Dictionary<string, ComboBox> _npControlChoices = new();
    private readonly List<Expander> _npSearchExpanded = new();

    private bool NpMenuOpen => NpControlsPanel?.Visibility == Visibility.Visible;

    private StackPanel[] NpMenuPages => [NpPagePlayback, NpPageLyrics, NpPageLook, NpPageLayout];

    private (Popup Popup, Border Host)[] NpQuickEditors =>
    [
        (NpCrossfadePopup, NpCrossfadeHost), (NpColorMatchPopup, NpColorMatchHost),
        (NpBgFxPopup, NpBgFxHost), (NpSearchPopup, NpSearchHost)
    ];

    private void NpControls_Click(object sender, RoutedEventArgs e)
    {
        if (NpMenuOpen) NpCloseControls();
        else NpShowControls();
    }

    private void NpShowControls()
    {
        if (NpMenuOpen) return;
        if (!_npControlsInitialized) NpInitializeControls();
        NpClosePopups();
        foreach (var (popup, host) in NpQuickEditors)
            if (popup.Child is Border { Child: { } content } frame)
            {
                frame.Child = null;
                host.Child = content;
            }
        NpControlsPanel.Visibility = Visibility.Visible;
        NpPrepareEqualizer(NpEqHost);
        NpPrepareCrossfade();
        NpUpdateColorCountLabel();
        NpSyncBgFxPopup();
        NpPrepareSearch();
        NpPrepareTranslateSettings();
        NpPrepareLayoutEditor();
        NpUpdateSaveLyricsButton();
        NpUpdateControlValues();
        NpRefreshControlRows();
        NpControlsSearch.Focus();
    }

    private void NpCloseControls()
    {
        NpClosePopups();
        if (!NpMenuOpen) return;
        FlushNpVisualPreviews();
        foreach (var (popup, host) in NpQuickEditors)
            if (host.Child is { } content && popup.Child is Border frame)
            {
                host.Child = null;
                frame.Child = content;
            }
        ReturnEqualizerPanelHome(collapse: true);
        NpSavePreferences();
        NpControlsPanel.Visibility = Visibility.Collapsed;
        NpControlsButton.Focus();
    }

    private void NpClosePopups()
    {
        if (NpOptionsBar == null) return;
        foreach (var popup in NpOptionsBar.Children.OfType<Popup>()) popup.IsOpen = false;
    }

    /// <summary>
    /// Opens a quick setting above its button. Only one is ever open, and none while the menu is:
    /// the button then shows the same setting in the menu.
    /// </summary>
    private void NpToggleQuickPopup(string id, Popup popup, Action prepare)
    {
        if (NpMenuOpen) { NpRevealControl(id); return; }
        bool wasOpen = popup.IsOpen;
        NpClosePopups();
        if (wasOpen) return;
        prepare();
        popup.IsOpen = true;
    }

    /// <summary>Opens the menu on the tab holding a setting and brings the setting to the top.</summary>
    private void NpRevealControl(string id)
    {
        NpShowControls();
        NpControlsSearch.Clear();
        foreach (var page in NpMenuPages)
            foreach (FrameworkElement row in page.Children)
            {
                if (!Equals(row.Tag, id)) continue;
                NpSelectMenuTab(page);
                if (row is Expander fold) fold.IsExpanded = true;
                NpControlsPanel.UpdateLayout();
                NpControlsScroller.ScrollToVerticalOffset(row.TranslatePoint(new Point(), NpControlRows).Y);
                row.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                return;
            }
    }

    private void NpControlsClose_Click(object sender, RoutedEventArgs e) => NpCloseControls();

    private static bool NpDropdownOpen => Mouse.Captured is ComboBox { IsDropDownOpen: true };

    private void NpControls_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || NpDropdownOpen) return;
        NpCloseControls();
        e.Handled = true;
    }

    /// <summary>
    /// The wheel always scrolls the page. Handling it before the controls do keeps a focused
    /// dropdown from changing its value when the user only meant to scroll past it.
    /// </summary>
    private void NpControls_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (NpDropdownOpen) return;
        double step = SystemParameters.WheelScrollLines > 0
            ? SystemParameters.WheelScrollLines * 16 : NpControlsScroller.ViewportHeight;
        NpControlsScroller.ScrollToVerticalOffset(NpControlsScroller.VerticalOffset - e.Delta / 120.0 * step);
        e.Handled = true;
    }

    private void NpMenuTab_Click(object sender, RoutedEventArgs e)
    {
        if (!_npControlsInitialized) return;
        NpControlsSearch.Clear();
        NpRefreshControlRows();
        NpControlsScroller.ScrollToTop();
    }

    private void NpSelectMenuTab(StackPanel page)
    {
        ((RadioButton)NpMenuTabs.Children[Array.IndexOf(NpMenuPages, page)]).IsChecked = true;
        NpRefreshControlRows();
    }

    private void NpControlsSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_npControlsInitialized) return;
        NpControlsSearchHint.Visibility = NpControlsSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        NpRefreshControlRows();
        NpControlsScroller.ScrollToTop();
    }

    /// <summary>Shows the selected tab, or every setting matching the search whichever tab it is on.</summary>
    private void NpRefreshControlRows()
    {
        string query = NpControlsSearch.Text.Trim();
        foreach (var fold in _npSearchExpanded) fold.IsExpanded = false;
        _npSearchExpanded.Clear();
        bool any = false;
        for (int i = 0; i < NpMenuPages.Length; i++)
        {
            var page = NpMenuPages[i];
            var rows = page.Children.OfType<FrameworkElement>().Skip(1).ToArray();
            bool pageShown = query.Length == 0 && ((RadioButton)NpMenuTabs.Children[i]).IsChecked == true;
            bool pageMatches = query.Length > 0 && Contains((string)page.Tag);
            foreach (var row in rows)
            {
                bool match = query.Length == 0 || pageMatches || Contains((string)row.Tag) || NpMenuText(row).Any(Contains);
                row.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                if (query.Length == 0 || !match) continue;
                pageShown = true;
                if (row is Expander { IsExpanded: false } fold && !pageMatches && !Contains((string)fold.Header))
                {
                    fold.IsExpanded = true;
                    _npSearchExpanded.Add(fold);
                }
            }
            page.Visibility = pageShown ? Visibility.Visible : Visibility.Collapsed;
            page.Children[0].Visibility = query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            any |= pageShown;
        }
        NpControlsEmpty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;

        bool Contains(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The labels and choices a person can read in a setting, for the search.</summary>
    private static IEnumerable<string> NpMenuText(DependencyObject element)
    {
        if (element is TextBlock text) { yield return text.Text; yield break; }
        if (element is ComboBox choice)
        {
            // Long lists such as languages would match nearly any search.
            if (choice.Items.Count <= 12)
                foreach (object item in choice.Items)
                    yield return (item is ContentControl option ? option.Content : item)?.ToString() ?? "";
            yield break;
        }
        if (element is HeaderedContentControl { Header: string header }) yield return header;
        if (element is ContentControl { Content: string content }) yield return content;
        foreach (object child in LogicalTreeHelper.GetChildren(element))
            if (child is DependencyObject node)
                foreach (string found in NpMenuText(node)) yield return found;
    }

    private void NpInitializeControls()
    {
        _npControlsInitialized = true;
        foreach (string preset in new[] { "Compact", "Balanced", "Classic", "Custom" }) NpToolbarPresetCombo.Items.Add(preset);

        string[] toggles = ["autoplay", "t_shuffle", "lyricsoff", "karaoke", "translate", "autosave", "uncensored", "visualizer"];
        var choices = new Dictionary<string, IEnumerable<string>>
        {
            ["t_loop"] = ["Off", "All tracks", "Current track"],
            ["vizstyle"] = _vizStyleNames,
            ["vizplace"] = ["Full-width", "Under cover"],
            ["focusedlyrics"] = [nameof(NpLyricDisplayMode.Standard), nameof(NpLyricDisplayMode.Blur)],
            ["provider"] = NpLyricProviders.Select(provider => provider.Name)
        };
        void Collect(DependencyObject element)
        {
            if (element is CheckBox { Tag: string toggle } check && toggles.Contains(toggle)) _npControlToggles[toggle] = check;
            if (element is ComboBox { Tag: string id } choice && choices.TryGetValue(id, out var items))
            {
                foreach (string item in items) choice.Items.Add(item);
                _npControlChoices[id] = choice;
            }
            foreach (object child in LogicalTreeHelper.GetChildren(element))
                if (child is DependencyObject node) Collect(node);
        }
        Collect(NpControlRows);

        // The menu keeps showing the truth when a button on the bar is used while it is open.
        foreach (var def in NpOptionButtonDefs.Concat(NpTransportSideDefs))
            def.Get(this)?.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, _) => NpUpdateControlValues()), true);
    }

    private void NpToolbarPreset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_npControlsSyncing || NpToolbarPresetCombo.SelectedItem is not string preset) return;
        ThemeManager.NpToolbarPreset = preset;
        PersistNpButtonBar();
    }

    private void NpMenuToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_npControlsSyncing || sender is not CheckBox { Tag: string id }) return;
        if (id == "autosave") NpAutoSaveLyricsToggle_Click(sender, e);
        else if (id == "uncensored") NpAvoidCensoredLyricsToggle_Click(sender, e);
        else if (NpOptionButtonDefs.Concat(NpTransportSideDefs).First(def => def.Id == id).Get(this) is { } button)
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        NpUpdateControlValues();
    }

    private void NpMenuChoice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_npControlsSyncing || sender is not ComboBox { Tag: string id, SelectedIndex: >= 0 and var index }) return;
        switch (id)
        {
            case "t_loop": ThemeManager.LoopMode = (LoopMode)index; ThemeManager.SavePlayOptions(); UpdateLoopUI(); break;
            case "vizstyle": NpApplyVisualizerStyle(index); break;
            case "vizplace": if (_npVizPlacement != index) NpVizPlacement_Click(sender, e); break;
            case "focusedlyrics": NpSetLyricMode(index == 0 ? NpLyricDisplayMode.Standard : NpLyricDisplayMode.Blur); break;
            case "provider": NpSetLyricProvider(index); break;
        }
        NpUpdateControlValues();
    }

    private void NpUpdateControlValues()
    {
        if (!_npControlsInitialized || _npControlsSyncing) return;
        _npControlsSyncing = true;
        try
        {
            NpToolbarPresetCombo.SelectedItem = NpCurrentToolbarPreset;
            foreach (var (id, toggle) in _npControlToggles) toggle.IsChecked = id switch
            {
                "autoplay" => ThemeManager.AutoPlayNext,
                "visualizer" => _npVisualizerEnabled,
                "lyricsoff" => !_npLyricsHidden,
                "translate" => _npTranslateEnabled,
                "karaoke" => _npKaraokeEnabled,
                "t_shuffle" => _shuffleMode,
                "autosave" => ThemeManager.NpAutoSaveLyricsEnabled,
                "uncensored" => ThemeManager.LyricsAvoidCensored,
                _ => false
            };
            foreach (var (id, choice) in _npControlChoices) choice.SelectedIndex = id switch
            {
                "t_loop" => (int)ThemeManager.LoopMode,
                "vizstyle" => _npVisualizerStyle,
                "vizplace" => _npVizPlacement,
                "focusedlyrics" => NpBlurMode ? 1 : 0,
                "provider" => _npProviderIndex,
                _ => -1
            };
        }
        finally { _npControlsSyncing = false; }
    }
}
