using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AudioQualityChecker.Services;

public static partial class ThemeManager
{
    private static Dictionary<string, string> _shortcutOverrides = new(StringComparer.Ordinal);
    private static HashSet<string> _invalidShortcutIds = new(StringComparer.Ordinal);
    private static Dictionary<string, string> _fileShortcutBindings = FileActionShortcuts.Resolve(_shortcutOverrides);
    internal static event Action? FileShortcutsChanged;
    internal static string FileShortcut(string id) => _fileShortcutBindings.GetValueOrDefault(id, "");

    private static void LoadFileShortcuts()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(OptionsFile))
                foreach (string line in File.ReadLines(OptionsFile))
                {
                    int separator = line.IndexOf('=');
                    if (separator < 0 || !line.StartsWith(FileActionShortcuts.OptionPrefix, StringComparison.Ordinal)) continue;
                    string id = line[FileActionShortcuts.OptionPrefix.Length..separator];
                    if (FileActionShortcuts.ById.ContainsKey(id)) values[id] = line[(separator + 1)..];
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (CrashLoggingEnabled) LocalCrashLogger.Write(ex);
        }
        _fileShortcutBindings = FileActionShortcuts.Resolve(values);
        _shortcutOverrides = new(StringComparer.Ordinal);
        _invalidShortcutIds = new(StringComparer.Ordinal);
        foreach (var pair in values)
            if (FileActionShortcuts.TryNormalize(pair.Value, out string canonical, out _) && canonical == _fileShortcutBindings[pair.Key])
                _shortcutOverrides[pair.Key] = canonical;
            else _invalidShortcutIds.Add(pair.Key);
        FileShortcutsChanged?.Invoke();
    }

    internal static bool TrySetFileShortcut(string id, string? gesture, out string error)
    {
        error = "";
        if (!FileActionShortcuts.ById.TryGetValue(id, out var action)) { error = "Unknown file action."; return false; }
        if (!FileActionShortcuts.TryNormalize(gesture ?? action.DefaultGesture, out string canonical, out error)) return false;
        string? conflict = _fileShortcutBindings.FirstOrDefault(p => p.Key != id && canonical.Length > 0 && p.Value == canonical).Key;
        if (conflict != null)
        {
            error = $"{FileActionShortcuts.Display(canonical)} is already assigned to {FileActionShortcuts.ById[conflict].Label}. Clear or change that assignment first.";
            return false;
        }
        var updates = _invalidShortcutIds.ToDictionary(invalidId => FileActionShortcuts.OptionPrefix + invalidId, _ => (string?)null);
        updates[FileActionShortcuts.OptionPrefix + id] = gesture == null ? null : canonical;
        if (!SaveFileShortcutUpdates(updates, out error)) return false;
        _invalidShortcutIds.Clear();
        if (gesture == null) _shortcutOverrides.Remove(id); else _shortcutOverrides[id] = canonical;
        _fileShortcutBindings[id] = canonical;
        FileShortcutsChanged?.Invoke();
        return true;
    }

    internal static bool TryResetFileShortcuts(out string error)
    {
        var updates = FileActionShortcuts.Actions.ToDictionary(a => FileActionShortcuts.OptionPrefix + a.Id, _ => (string?)null);
        if (!SaveFileShortcutUpdates(updates, out error)) return false;
        _shortcutOverrides.Clear();
        _invalidShortcutIds.Clear();
        _fileShortcutBindings = FileActionShortcuts.Resolve(_shortcutOverrides);
        FileShortcutsChanged?.Invoke();
        return true;
    }

    private static bool SaveFileShortcutUpdates(Dictionary<string, string?> updates, out string error)
    {
        try { OptionsFileStore.Merge(OptionsFile, updates); error = ""; return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (CrashLoggingEnabled) LocalCrashLogger.Write(ex);
            error = "The shortcuts could not be saved. Check access to the settings folder and try again.";
            return false;
        }
    }
}
