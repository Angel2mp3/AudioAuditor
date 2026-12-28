using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
#if CROSS_PLATFORM
#if !CLI_USER_GUIDE
using Avalonia.Input;
using ModifierKeys = Avalonia.Input.KeyModifiers;
#endif
#else
using System.Windows.Input;
#endif

namespace AudioQualityChecker.Services;

internal sealed record FileActionDefinition(string Id, string Label, string Group,
    string DefaultGesture = "", string BuiltInGesture = "", bool ReportSafe = false, bool WritesSource = false)
{
#if !CROSS_PLATFORM
    internal RoutedUICommand Command { get; } = new(Label, Id, typeof(FileActionShortcuts));
#endif
}

internal static class FileActionShortcuts
{
    internal const string OptionPrefix = "WpfShortcut.";
    internal static readonly IReadOnlyList<FileActionDefinition> Actions = new FileActionDefinition[]
    {
        new("PlayFile", "Play", "Library", BuiltInGesture: "Enter"),
        new("AddToQueue", "Add to Queue", "Library"),
        new("ToggleFavorite", "Toggle Favorite", "Favorites", ReportSafe: true),
        new("MoveFavoriteUp", "Move Up in Favorites", "Favorites", ReportSafe: true),
        new("MoveFavoriteDown", "Move Down in Favorites", "Favorites", ReportSafe: true),
        new("EditMetadata", "Edit Metadata", "Metadata", "Ctrl+E", WritesSource: true),
        new("OpenMetadataWorkspace", "Open Metadata Workspace", "Metadata", "Ctrl+Shift+M"),
        new("BatchEditTags", "Batch Edit Tags", "Metadata", WritesSource: true),
        new("BatchMetadata", "Batch Metadata Enrichment", "Metadata", WritesSource: true),
        new("PasteMetadata", "Paste Metadata", "Metadata", WritesSource: true),
        new("TransferFromFolder", "Transfer Metadata from Another Folder", "Metadata", WritesSource: true),
        new("WriteAnalysis", "Write Analysis to Files", "Metadata", WritesSource: true),
        new("StripMetadata", "Strip Metadata", "Metadata", WritesSource: true),
        new("RestoreBackup", "Restore from Backup", "Metadata", WritesSource: true),
        new("BatchRename", "Batch Rename", "Metadata", WritesSource: true),
        new("QuickRename", "Quick Rename", "Metadata", WritesSource: true),
        new("AutoRenameArtistTitle", "Rename to Artist - Title", "Metadata", WritesSource: true),
        new("AutoRenameTitleArtist", "Rename to Title - Artist", "Metadata", WritesSource: true),
        new("WriteReplayGain", "Write Replay Gain", "Metadata", WritesSource: true),
        new("WriteAlbumReplayGain", "Write Track and Album Replay Gain", "Metadata", WritesSource: true),
        new("ConvertFormat", "Convert Format", "Metadata"),
        new("CleanUpTags", "Clean Up Tags", "Metadata", WritesSource: true),
        new("AcoustIdIdentify", "Identify with AcoustID", "Analyze / Identify", WritesSource: true),
        new("ViewAiEvidence", "View AI Evidence", "Analyze / Identify", ReportSafe: true),
        new("ViewQualityDetails", "View Quality Details", "Analyze / Identify", ReportSafe: true),
#if !CROSS_PLATFORM
        new("VerifyIntegrity", "Verify Integrity", "Analyze / Identify"),
        new("ScanAudioDefects", "Scan for Audio Defects", "Analyze / Identify"),
        new("ReviewAudioDefects", "Review Audio Defects", "Analyze / Identify", ReportSafe: true),
#endif
        new("ViewTrueHdDetails", "View TrueHD Verification", "Analyze / Identify", ReportSafe: true),
        new("ViewImportedReportDetails", "View Imported Report Details", "Analyze / Identify", ReportSafe: true),
        new("ViewAiCapabilities", "AI Detection Capabilities", "Analyze / Identify", ReportSafe: true),
        new("VerifyWithOpenAi", "Verify with OpenAI", "Analyze / Identify"),
        new("CompareWaveforms", "Compare Waveforms", "Analyze / Identify"),
        new("CompareSpectrograms", "Compare Spectrograms", "Analyze / Identify"),
        new("FindDuplicates", "Find Duplicates", "Analyze / Identify"),
        new("AudioBaseline", "Audio Baseline", "Analyze / Identify"),
        new("CdRipChecker", "Check CD Rip Log", "Analyze / Identify"),
        new("FindSheetMusic", "Find Sheet Music", "Analyze / Identify"),
        new("ViewSpectrogram", "View Spectrogram", "Spectrogram", "Ctrl+Shift+V"),
        new("SaveSpectrogram", "Save Spectrogram", "Spectrogram", "Ctrl+Shift+S"),
        new("ViewAlbumCover", "View Album Cover", "Spectrogram"),
        new("CopyToFolder", "Copy to Folder", "File Operations"),
        new("MoveToFolder", "Move to Folder", "File Operations", WritesSource: true),
        new("SaveToPlaylist", "Save to Playlist", "File Operations", ReportSafe: true),
        new("OpenFileLocation", "Open File Location", "Library"),
        new("CopyPath", "Copy Path", "Library", ReportSafe: true),
        new("CopyFileName", "Copy File Name", "Library", ReportSafe: true),
        new("RemoveFromList", "Remove from List", "Library", BuiltInGesture: "Delete", ReportSafe: true)
    };
    internal static readonly IReadOnlyDictionary<string, FileActionDefinition> ById = Actions.ToDictionary(a => a.Id, StringComparer.Ordinal);

#if !CROSS_PLATFORM || !CLI_USER_GUIDE
    internal static bool TryNormalize(string value, out string canonical, out string error)
    {
        canonical = "";
        error = "";
        if (string.IsNullOrWhiteSpace(value)) return true;
        try
        {
#if CROSS_PLATFORM
            var gesture = KeyGesture.Parse(value.Trim());
            if (!IsAssignable(gesture.Key, gesture.KeyModifiers))
            {
                error = "Use Ctrl or Alt with a key, or a function key. Playback, search, navigation and system shortcuts are reserved.";
                return false;
            }
            canonical = gesture.ToString();
#else
            if (new KeyGestureConverter().ConvertFromInvariantString(value.Trim()) is not KeyGesture gesture
                || !IsAssignable(gesture.Key, gesture.Modifiers))
            {
                error = "Use Ctrl or Alt with a key, or a function key. Existing playback, search, navigation and Windows shortcuts are reserved.";
                return false;
            }
            canonical = new KeyGestureConverter().ConvertToInvariantString(gesture) ?? "";
#endif
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or FormatException)
        {
            error = "This shortcut is not valid.";
            return false;
        }
    }

    internal static bool IsAssignable(Key key, ModifierKeys modifiers)
    {
#if CROSS_PLATFORM
        return IsAssignable(key, modifiers, OperatingSystem.IsMacOS());
#else
        if ((modifiers & ModifierKeys.Windows) != 0 || key is Key.None or Key.System or Key.ImeProcessed or Key.DeadCharProcessed
            or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.Escape or Key.Tab or Key.Enter or Key.Delete or Key.Space
            or Key.Left or Key.Right or Key.Up or Key.Down or Key.Apps or Key.F10
            or Key.MediaPlayPause or Key.MediaNextTrack or Key.MediaPreviousTrack or Key.MediaStop)
            return false;
        if (key == Key.F && (modifiers & ModifierKeys.Control) != 0) return false;
        if (key == Key.F4 && (modifiers & ModifierKeys.Alt) != 0) return false;
        return (modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0 || key is >= Key.F1 and <= Key.F24;
#endif
    }

#if CROSS_PLATFORM
    internal static bool IsAssignable(Key key, ModifierKeys modifiers, bool macOsNative)
    {
        if ((modifiers & ModifierKeys.Meta) != 0 && !macOsNative || key is Key.None or Key.LeftCtrl or Key.RightCtrl
            or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin
            or Key.Escape or Key.Tab or Key.Enter or Key.Delete or Key.Space or Key.Left or Key.Right or Key.Up or Key.Down
            or Key.Apps or Key.F10 or Key.MediaPlayPause or Key.MediaNextTrack or Key.MediaPreviousTrack or Key.MediaStop)
            return false;
        if (key == Key.F && (modifiers & ModifierKeys.Control) != 0) return false;
        if (key == Key.F4 && (modifiers & ModifierKeys.Alt) != 0) return false;
        var commandModifiers = ModifierKeys.Control | ModifierKeys.Alt;
        if (macOsNative) commandModifiers |= ModifierKeys.Meta;
        return (modifiers & commandModifiers) != 0 || key is >= Key.F1 and <= Key.F24;
    }
#endif

#if CROSS_PLATFORM
    internal static string Display(string canonical) => canonical.Length == 0 ? "Not assigned" : KeyGesture.Parse(canonical).ToString();
#else
    internal static string Display(string canonical) => canonical.Length == 0 ? "Not assigned"
        : ((KeyGesture)new KeyGestureConverter().ConvertFromInvariantString(canonical)!).GetDisplayStringForCulture(CultureInfo.CurrentUICulture);
#endif

    internal static Dictionary<string, string> Resolve(IReadOnlyDictionary<string, string> overrides)
    {
        var valid = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var action in Actions)
            if (overrides.TryGetValue(action.Id, out string? value) && TryNormalize(value, out var normalized, out _)) valid[action.Id] = normalized;
        // Discard conflicting overrides together, so valid swaps work and recovery never depends on file order.
        while (true)
        {
            var bindings = Actions.ToDictionary(a => a.Id, a => valid.GetValueOrDefault(a.Id, a.DefaultGesture), StringComparer.Ordinal);
            var conflicts = bindings.Where(p => p.Value.Length > 0).GroupBy(p => p.Value, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1).SelectMany(g => g.Select(p => p.Key)).ToArray();
            if (conflicts.Length == 0) return bindings;
            foreach (string id in conflicts) valid.Remove(id);
        }
    }
#endif
}
