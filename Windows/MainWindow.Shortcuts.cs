using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private readonly Dictionary<string, MenuItem> _fileActionMenus = new(StringComparer.Ordinal);
    private readonly Dictionary<MenuItem, string> _fileMenuLabels = new();
    private readonly Dictionary<(Key Key, ModifierKeys Modifiers), string> _fileActionGestures = new();
    private FrameworkElement[] _fileShortcutOverlays = Array.Empty<FrameworkElement>();
    internal Action<string>? FileActionInvokedForTest;

    private void InitializeFileActionShortcuts()
    {
        var handlers = new Dictionary<string, RoutedEventHandler>(StringComparer.Ordinal)
        {
            ["PlayFile"] = PlayFile_Click, ["AddToQueue"] = AddToQueue_Click,
            ["ToggleFavorite"] = ToggleFavorite_Click, ["MoveFavoriteUp"] = MoveFavoriteUp_Click, ["MoveFavoriteDown"] = MoveFavoriteDown_Click,
            ["EditMetadata"] = EditMetadata_Click, ["OpenMetadataWorkspace"] = OpenMetadataWorkspace_Click,
            ["BatchEditTags"] = BatchEditTags_Click, ["BatchMetadata"] = BatchMetadata_Click,
            ["PasteMetadata"] = PasteMetadata_Click, ["ConvertFormat"] = ConvertFormat_Click, ["CleanUpTags"] = CleanUpTags_Click,
            ["TransferFromFolder"] = TransferFromFolder_Click, ["WriteAnalysis"] = WriteAnalysis_Click,
            ["StripMetadata"] = StripMetadata_Click, ["RestoreBackup"] = RestoreBackup_Click,
            ["BatchRename"] = BatchRename_Click, ["QuickRename"] = QuickRename_Click,
            ["AutoRenameArtistTitle"] = AutoRenameArtistTitle_Click, ["AutoRenameTitleArtist"] = AutoRenameTitleArtist_Click,
            ["WriteReplayGain"] = WriteReplayGain_Click, ["WriteAlbumReplayGain"] = WriteAlbumReplayGain_Click, ["AcoustIdIdentify"] = AcoustIdIdentify_Click,
            ["ViewAiEvidence"] = ViewAiEvidence_Click, ["ViewQualityDetails"] = ViewQualityDetails_Click,
            ["VerifyIntegrity"] = VerifyIntegrity_Click,
            ["ScanAudioDefects"] = ScanAudioDefects_Click, ["ReviewAudioDefects"] = ReviewAudioDefects_Click,
            ["ViewTrueHdDetails"] = ViewTrueHdDetails_Click,
            ["ViewImportedReportDetails"] = ViewImportedReportDetails_Click, ["ViewAiCapabilities"] = ViewAiCapabilities_Click,
            ["VerifyWithOpenAi"] = VerifyWithOpenAi_Click, ["CompareWaveforms"] = CompareWaveforms_Click,
            ["CompareSpectrograms"] = CompareSpectrograms_Click, ["FindDuplicates"] = FindDuplicates_Click, ["AudioBaseline"] = AudioBaseline_Click,
            ["CdRipChecker"] = CdRipChecker_Click, ["FindSheetMusic"] = FindSheetMusic_Click,
            ["ViewSpectrogram"] = ViewSpectrogram_Click, ["SaveSpectrogram"] = SaveSpectrogram_Click,
            ["ViewAlbumCover"] = ViewAlbumCover_Click, ["CopyToFolder"] = CopyToFolder_Click,
            ["MoveToFolder"] = MoveToFolder_Click, ["SaveToPlaylist"] = SaveToPlaylist_Click,
            ["OpenFileLocation"] = OpenFileLocation_Click, ["CopyPath"] = CopyPath_Click,
            ["CopyFileName"] = CopyFileName_Click, ["RemoveFromList"] = RemoveFromList_Click
        };
        void Register(ItemsControl parent)
        {
            foreach (var menu in parent.Items.OfType<MenuItem>())
            {
                _fileMenuLabels[menu] = menu.Header?.ToString() ?? "";
                if (menu.HasItems) { Register(menu); continue; }
                if (menu.Tag is not string id || !FileActionShortcuts.ById.TryGetValue(id, out var definition))
                    throw new InvalidOperationException("The file menu contains an unknown action.");
                _fileActionMenus.Add(id, menu);
                menu.Command = definition.Command;
                menu.CommandTarget = FileGrid;
                var handler = handlers[id];
                CommandBindings.Add(new CommandBinding(definition.Command, (_, e) =>
                {
                    e.Handled = true;
                    if (!CanExecuteFileAction(id)) return;
                    if (FileActionInvokedForTest is { } observer) observer(id);
                    else handler(menu, new RoutedEventArgs(MenuItem.ClickEvent, menu));
                }, (_, e) => { e.CanExecute = CanExecuteFileAction(id); e.Handled = true; }));
            }
        }
        Register(FileGrid.ContextMenu);
        _fileShortcutOverlays = new FrameworkElement[] { DonationOverlay, Donation30DayOverlay, FeedbackOneHourOverlay,
            FeatureConfigOverlay, CosmicPrivacyOverlay, CosmicBatchOverlay, CosmicNoticeOverlay, UpdateOverlay,
            RestoreSessionOverlay, ThemedDialogOverlay, WrappedOverlay, WrappedResetConfirmOverlay };
        InitializeKeyboardNavigation();
        ThemeManager.FileShortcutsChanged += FileShortcutsChanged;
        Closed += (_, _) => ThemeManager.FileShortcutsChanged -= FileShortcutsChanged;
        PreviewKeyDown += FileActionShortcut_KeyDown;
        FileGrid.SelectionChanged += (_, _) => { RefreshFileMenuAvailability(); CommandManager.InvalidateRequerySuggested(); };
        FileShortcutsChanged();
    }

    internal MenuItem FileActionMenu(string id) => _fileActionMenus[id];

    internal bool CanExecuteFileAction(string id)
    {
        if (_fileTagOperation != null && id is ("AcoustIdIdentify" or "WriteReplayGain" or "WriteAlbumReplayGain")) return false;
        if (!FileActionShortcuts.ById.TryGetValue(id, out var definition) || FileGrid.SelectedItem is not AudioFileInfo primary) return false;
        var selected = FileGrid.SelectedItems.OfType<AudioFileInfo>();
        if (!definition.ReportSafe && selected.Any(f => !string.IsNullOrEmpty(f.ImportedReportPath) && f.ImportedAudioUnavailable)) return false;
        if (definition.WritesSource && selected.Any(f => !string.IsNullOrWhiteSpace(f.FilePath) && AudioFileMutationGuard.IsProtected(f.FilePath))) return false;
        return id switch
        {
            "ScanAudioDefects" => !_scanningAudioDefects,
            "ReviewAudioDefects" => FileGrid.SelectedItems.Count == 1,
            "VerifyIntegrity" => !_verifyingIntegrity && selected.Any(file => !file.IsCueVirtualTrack),
            "ViewImportedReportDetails" => !string.IsNullOrEmpty(primary.ImportedReportPath),
            "CompareWaveforms" or "CompareSpectrograms" => FileGrid.SelectedItems.Count == 2,
            "ViewSpectrogram" => primary.Status != AudioStatus.Corrupt,
            "SaveSpectrogram" => selected.Any(f => f.Status != AudioStatus.Corrupt),
            "FindDuplicates" => _files.Count >= 2,
            "MoveFavoriteUp" or "MoveFavoriteDown" => FileGrid.SelectedItems.Count == 1 && primary.IsFavorite,
            _ => true
        };
    }

    private void RefreshFileMenuAvailability()
    {
        if (_fileActionMenus.Count == 0) return;
        bool Apply(MenuItem menu)
        {
            bool enabled = menu.HasItems ? menu.Items.OfType<MenuItem>().Select(Apply).ToArray().Any(value => value)
                : menu.Tag is string id && CanExecuteFileAction(id);
            menu.IsEnabled = enabled;
            return enabled;
        }
        foreach (var menu in FileGrid.ContextMenu.Items.OfType<MenuItem>()) Apply(menu);
    }

    private void FileShortcutsChanged()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(FileShortcutsChanged)); return; }
        _fileActionGestures.Clear();
        foreach (var action in FileActionShortcuts.Actions)
        {
            string value = ThemeManager.FileShortcut(action.Id);
            if (value.Length > 0)
            {
                var gesture = (KeyGesture)new KeyGestureConverter().ConvertFromInvariantString(value)!;
                _fileActionGestures[(gesture.Key, gesture.Modifiers)] = action.Id;
            }
            if (_fileActionMenus.TryGetValue(action.Id, out var menu))
                menu.InputGestureText = string.Join(" / ", new[] { action.BuiltInGesture, value.Length > 0 ? FileActionShortcuts.Display(value) : "" }.Where(s => s.Length > 0));
        }
        UpdateFileMenuHeaders();
        RefreshFileMenuAvailability();
    }

    private void UpdateFileMenuHeaders()
    {
        if (_fileMenuLabels.Count == 0) return;
        var favorites = FileGrid.SelectedItems.OfType<AudioFileInfo>().ToArray();
        _fileMenuLabels[MenuToggleFavorite] = favorites.Length > 0 && favorites.All(f => f.IsFavorite) ? "Remove from Favorites"
            : favorites.Any(f => f.IsFavorite) ? "Toggle Favorites" : "Add to Favorites";
        void Apply(ItemsControl parent)
        {
            var siblings = parent.Items.OfType<MenuItem>().ToArray();
            var letters = new Dictionary<MenuItem, char>();
            var used = new HashSet<char>();
            foreach (var menu in siblings)
            {
                char letter = (menu.Tag as string) switch
                {
                    "Group.Metadata" => 'M', "Group.Spectrogram" => 'S', "EditMetadata" => 'E',
                    "SaveSpectrogram" => 'S', "ViewSpectrogram" => 'V', "ToggleFavorite" => 'F',
                    "MoveFavoriteUp" => 'U', "MoveFavoriteDown" => 'D', _ => '\0'
                };
                if (letter != '\0' && used.Add(letter)) letters[menu] = letter;
            }
            foreach (var menu in siblings)
            {
                string label = _fileMenuLabels[menu];
                if (!letters.TryGetValue(menu, out char letter))
                {
                    letter = label.Select(char.ToUpperInvariant).FirstOrDefault(c => char.IsLetter(c) && !used.Contains(c));
                    if (letter != '\0') used.Add(letter);
                }
                int index = letter == '\0' ? -1 : label.ToUpperInvariant().IndexOf(letter);
                menu.Header = new AccessText { Text = index < 0 ? label : label.Insert(index, "_") };
                if (menu.HasItems) Apply(menu);
            }
        }
        Apply(FileGrid.ContextMenu);
    }

    internal bool FileShortcutContextAvailable() => IsActive && FileGrid.IsVisible && !IsTextEntryFocused()
        && !FileGrid.ContextMenu.IsOpen && !_fileShortcutOverlays.Any(o => o.IsVisible)
        && !HasKeyboardPopupFocus();

    private static bool HasKeyboardPopupFocus()
    {
        for (DependencyObject? node = Keyboard.FocusedElement as DependencyObject; node != null; node = UiTree.GetParent(node))
            if (node is MenuBase or MenuItem or ComboBox) return true;
        return false;
    }

    private void FileActionShortcut_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        bool altGr = Keyboard.IsKeyDown(Key.RightAlt) && (modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == (ModifierKeys.Control | ModifierKeys.Alt);
        if (TryBuiltInLibraryKey(key, modifiers, e.IsRepeat)
            || TryDispatchFileShortcut(key, modifiers, e.IsRepeat, altGr)
            || TryNavigationShortcut(key, modifiers, e.IsRepeat, altGr)) e.Handled = true;
    }

    internal bool TryDispatchFileShortcut(Key key, ModifierKeys modifiers, bool repeat = false, bool altGr = false)
    {
        if (!FileShortcutContextAvailable() || altGr) return false;
        if (key == Key.Apps || key == Key.F10 && modifiers == ModifierKeys.Shift)
        {
            if (!repeat) OpenFileMenuFromKeyboard();
            return true;
        }
        if (!_fileActionGestures.TryGetValue((key, modifiers), out string? id)) return false;
        if (!repeat && CanExecuteFileAction(id)) FileActionShortcuts.ById[id].Command.Execute(null, FileGrid);
        return true;
    }

    internal void OpenFileMenuFromKeyboard()
    {
        if (FileGrid.SelectedItem is not AudioFileInfo selected) return;
        FileGrid.ScrollIntoView(selected);
        FileGrid.UpdateLayout();
        var menu = FileGrid.ContextMenu;
        menu.PlacementTarget = FileGrid.ItemContainerGenerator.ContainerFromItem(selected) as UIElement ?? FileGrid;
        menu.Placement = PlacementMode.Bottom;
        menu.Closed += RestorePlacement;
        menu.IsOpen = true;
        void RestorePlacement(object? sender, RoutedEventArgs e)
        {
            menu.Closed -= RestorePlacement;
            menu.ClearValue(ContextMenu.PlacementTargetProperty);
            menu.ClearValue(ContextMenu.PlacementProperty);
        }
    }
}
