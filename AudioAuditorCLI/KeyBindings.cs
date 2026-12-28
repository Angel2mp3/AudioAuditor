using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.CLI
{
    /// <summary>One rebindable action. <see cref="Context"/> is the screen it works on.</summary>
    internal sealed record KeyAction(string Id, string Context, string Label, string[] Defaults);

    /// <summary>
    /// Every key the interactive CLI reacts to, with the user's overrides from cli-keys.txt.
    /// Keys are compared as canonical strings ("Ctrl+R", "Shift+G", "PageDown", "/"), so a binding
    /// read from the file and a key read from the console match when they print the same.
    /// Enter, Esc and Ctrl+C are fixed everywhere, so a bad binding can never leave a screen
    /// impossible to leave.
    /// </summary>
    internal static class KeyBindings
    {
        internal const string Prompt = "Prompt", Scan = "Scan", Watch = "Watch", Search = "Search",
            Files = "Files", Browser = "Browser", Pager = "Pager", Picker = "Picker", Navigation = "Navigation", Columns = "Columns", Keys = "Keys";

        /// <summary>Screens in display order, with a short description for the editor.</summary>
        internal static readonly (string Context, string Title)[] Contexts =
        {
            (Prompt, "Command prompt"),
            (Scan, "While a scan runs"),
            (Watch, "While watching a folder"),
            (Search, "Search bar (typing)"),
            (Files, "File actions (search bar actions and the results browser)"),
            (Browser, "Results browser"),
            (Pager, "Details view in the results browser"),
            (Picker, "File and folder picker"),
            (Navigation, "Menus, settings and guided commands"),
            (Columns, "Column editor"),
            (Keys, "Key editor"),
        };

        /// <summary>Contexts that are live at the same moment: a key may not mean two things inside one group.</summary>
        static readonly string[][] ActiveTogether =
        {
            new[] { Prompt }, new[] { Scan }, new[] { Watch }, new[] { Search, Files }, new[] { Browser, Files }, new[] { Pager }, new[] { Picker },
            new[] { Navigation }, new[] { Columns }, new[] { Keys },
        };

        /// <summary>Contexts where plain keys type text, so they cannot be bound there.</summary>
        static readonly HashSet<string> TextContexts = new() { Prompt, Search, Navigation, Keys };

        internal static readonly KeyAction[] Actions =
        {
            new("prompt.help", Prompt, "Show prompt help", new[] { "F1" }),
            new("scan.help", Scan, "Show scan help", new[] { "F1", "?" }),
            new("watch.help", Watch, "Show watch help", new[] { "F1", "?" }),
            new("search.help", Search, "Show search help", new[] { "F1" }),
            new("pager.help", Pager, "Show detail-view help", new[] { "F1", "?" }),
            new("picker.help", Picker, "Show picker help", new[] { "F1", "?" }),
            new("navigation.help", Navigation, "Show actions for this screen", new[] { "F1" }),
            new("columns.help", Columns, "Show column editor help", new[] { "F1", "?" }),
            new("keys.help", Keys, "Show key editor help", new[] { "F1" }),
            new("prompt.menu", Prompt, "Search commands and actions", new[] { "F2" }),
            new("prompt.picker", Prompt, "Choose files and folders", new[] { "F4" }),
            new("picker.confirm", Picker, "Use selected targets", new[] { "Ctrl+Enter" }),
            new("browser.columns", Browser, "Choose result columns", new[] { "v" }),
            new("browser.detailsPane", Browser, "Toggle the details pane", new[] { "d" }),
            new("browser.help", Browser, "Show browser shortcuts", new[] { "?", "F1" }),
            new("browser.focusPane", Browser, "Switch list/details focus", new[] { "Tab" }),
            new("prompt.complete", Prompt, "Complete a command, flag or path", new[] { "Tab" }),
            new("prompt.historySearch", Prompt, "Search command history", new[] { "Ctrl+R" }),
            new("prompt.acceptSuggestion", Prompt, "Accept the grey suggestion", new[] { "Ctrl+F" }),
            new("prompt.historyPrevious", Prompt, "Previous command", new[] { "Up", "Ctrl+P" }),
            new("prompt.historyNext", Prompt, "Next command", new[] { "Down", "Ctrl+N" }),
            new("prompt.lineStart", Prompt, "Move to the start of the line", new[] { "Home", "Ctrl+A" }),
            new("prompt.lineEnd", Prompt, "Move to the end of the line", new[] { "End", "Ctrl+E" }),
            new("prompt.wordLeft", Prompt, "Move one word left", new[] { "Ctrl+Left", "Alt+B" }),
            new("prompt.wordRight", Prompt, "Move one word right", new[] { "Ctrl+Right", "Alt+F" }),
            new("prompt.deleteWordBack", Prompt, "Delete the word before the cursor", new[] { "Ctrl+W", "Ctrl+Backspace" }),
            new("prompt.deleteWordForward", Prompt, "Delete the word after the cursor", new[] { "Ctrl+Delete", "Alt+D" }),
            new("prompt.killToStart", Prompt, "Delete to the start of the line", new[] { "Ctrl+U" }),
            new("prompt.killToEnd", Prompt, "Delete to the end of the line", new[] { "Ctrl+K" }),
            new("prompt.exit", Prompt, "Leave AudioAuditor (on an empty line)", new[] { "Ctrl+D", "Ctrl+Z" }),

            new("scan.pause", Scan, "Pause or resume the scan", new[] { "p" }),
            new("scan.resume", Scan, "Resume the scan", new[] { "r" }),
            new("scan.stop", Scan, "Stop the scan", new[] { "s", "q" }),

            new("watch.search", Watch, "Search the files scanned so far", new[] { "/" }),
            new("watch.stop", Watch, "Stop watching", new[] { "q" }),

            new("search.up", Search, "Select the previous file", new[] { "Up" }),
            new("search.down", Search, "Select the next file", new[] { "Down" }),
            new("search.pageUp", Search, "Page up", new[] { "PageUp" }),
            new("search.pageDown", Search, "Page down", new[] { "PageDown" }),
            new("search.top", Search, "First file (empty query)", new[] { "Home" }),
            new("search.bottom", Search, "Last file (empty query)", new[] { "End" }),
            new("search.toggleActions", Search, "Switch between typing and file actions", new[] { "Tab" }),
            new("search.clearQuery", Search, "Clear the query", new[] { "Ctrl+U" }),

            new("files.open", Files, "Open the file", new[] { "o" }),
            new("files.reveal", Files, "Show the file in the file manager", new[] { "r" }),
            new("files.copyPath", Files, "Copy the file's path", new[] { "c" }),
            new("files.spectrogram", Files, "Render and open a spectrogram", new[] { "s" }),
            new("files.sort", Files, "Change the sort order", new[] { "t" }),

            new("browser.up", Browser, "Select the previous file", new[] { "Up", "k" }),
            new("browser.down", Browser, "Select the next file", new[] { "Down", "j" }),
            new("browser.pageUp", Browser, "Page up", new[] { "PageUp" }),
            new("browser.pageDown", Browser, "Page down", new[] { "PageDown" }),
            new("browser.top", Browser, "First file", new[] { "Home" }),
            new("browser.bottom", Browser, "Last file", new[] { "End" }),
            new("browser.filter", Browser, "Type a filter", new[] { "/" }),
            new("browser.flaggedOnly", Browser, "Show only flagged files", new[] { "f" }),
            new("browser.quit", Browser, "Close the browser", new[] { "q" }),

            new("pager.up", Pager, "Scroll up", new[] { "Up", "k" }),
            new("pager.down", Pager, "Scroll down", new[] { "Down", "j" }),
            new("pager.pageUp", Pager, "Page up", new[] { "PageUp", "b" }),
            new("pager.pageDown", Pager, "Page down", new[] { "PageDown", "Space" }),
            new("pager.top", Pager, "Top", new[] { "Home", "g" }),
            new("pager.bottom", Pager, "Bottom", new[] { "End", "Shift+G" }),
            new("pager.close", Pager, "Back to the list", new[] { "q" }),
        };

        internal static readonly Dictionary<string, KeyAction> ById = Actions.ToDictionary(a => a.Id);

        static readonly HashSet<string> Reserved = new() { "Enter", "Esc", "Ctrl+C" };
        static readonly HashSet<string> TextEditingKeys = new() { "Backspace", "Delete", "Left", "Right", "Space" };

        // ── Key names ────────────────────────────────

        static string? KeyName(ConsoleKey key) => key switch
        {
            ConsoleKey.Tab => "Tab",
            ConsoleKey.Enter => "Enter",
            ConsoleKey.Escape => "Esc",
            ConsoleKey.Backspace => "Backspace",
            ConsoleKey.Delete => "Delete",
            ConsoleKey.Insert => "Insert",
            ConsoleKey.Home => "Home",
            ConsoleKey.End => "End",
            ConsoleKey.PageUp => "PageUp",
            ConsoleKey.PageDown => "PageDown",
            ConsoleKey.LeftArrow => "Left",
            ConsoleKey.RightArrow => "Right",
            ConsoleKey.UpArrow => "Up",
            ConsoleKey.DownArrow => "Down",
            ConsoleKey.Spacebar => "Space",
            >= ConsoleKey.F1 and <= ConsoleKey.F24 => "F" + (key - ConsoleKey.F1 + 1),
            _ => null
        };

        static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["tab"] = "Tab", ["enter"] = "Enter", ["return"] = "Enter", ["esc"] = "Esc", ["escape"] = "Esc",
            ["backspace"] = "Backspace", ["bksp"] = "Backspace", ["delete"] = "Delete", ["del"] = "Delete",
            ["insert"] = "Insert", ["ins"] = "Insert", ["home"] = "Home", ["end"] = "End",
            ["pageup"] = "PageUp", ["pgup"] = "PageUp", ["pagedown"] = "PageDown", ["pgdn"] = "PageDown",
            ["left"] = "Left", ["leftarrow"] = "Left", ["right"] = "Right", ["rightarrow"] = "Right",
            ["up"] = "Up", ["uparrow"] = "Up", ["down"] = "Down", ["downarrow"] = "Down",
            ["space"] = "Space", ["spacebar"] = "Space",
        };

        static string Join(bool ctrl, bool alt, bool shift, string name) =>
            (ctrl ? "Ctrl+" : "") + (alt ? "Alt+" : "") + (shift ? "Shift+" : "") + name;

        /// <summary>The canonical name of a key as the console reported it.</summary>
        internal static string Format(ConsoleKeyInfo k)
        {
            bool ctrl = k.Modifiers.HasFlag(ConsoleModifiers.Control);
            bool alt = k.Modifiers.HasFlag(ConsoleModifiers.Alt);
            bool shift = k.Modifiers.HasFlag(ConsoleModifiers.Shift);
            if (KeyName(k.Key) is { } named) return Join(ctrl, alt, shift, named);
            if (k.Key is >= ConsoleKey.A and <= ConsoleKey.Z)
            {
                char letter = (char)('A' + (k.Key - ConsoleKey.A));
                if (!ctrl && !alt) return shift || char.IsUpper(k.KeyChar) ? "Shift+" + letter : char.ToLowerInvariant(letter).ToString();
                return Join(ctrl, alt, shift, letter.ToString());
            }
            if (k.Key is >= ConsoleKey.D0 and <= ConsoleKey.D9 && (ctrl || alt))
                return Join(ctrl, alt, shift, ((char)('0' + (k.Key - ConsoleKey.D0))).ToString());
            if (k.KeyChar != '\0' && !char.IsControl(k.KeyChar))
            {
                // Shift is already in the character ('?' rather than Shift+/), so it is not repeated.
                string ch = k.KeyChar.ToString();
                return ctrl || alt ? Join(ctrl, alt, false, ch) : ch;
            }
            return Join(ctrl, alt, shift, k.Key.ToString());
        }

        /// <summary>Canonical form of a key typed by a person ("ctrl+r", "pgdn", "G"), or null if it is not a key.</summary>
        internal static string? Parse(string spec)
        {
            spec = spec.Trim();
            if (spec.Length == 0) return null;
            string keyToken;
            string[] modTokens;
            if (spec == "+") { keyToken = "+"; modTokens = Array.Empty<string>(); }
            else if (spec.EndsWith("++", StringComparison.Ordinal))
            {
                keyToken = "+";
                modTokens = spec[..^2].Split('+');
            }
            else
            {
                var parts = spec.Split('+');
                keyToken = parts[^1].Trim();
                modTokens = parts[..^1];
            }
            bool ctrl = false, alt = false, shift = false;
            foreach (string raw in modTokens)
            {
                switch (raw.Trim().ToLowerInvariant())
                {
                    case "ctrl" or "control": ctrl = true; break;
                    case "alt" or "option": alt = true; break;
                    case "shift": shift = true; break;
                    default: return null;
                }
            }
            if (keyToken.Length == 0) return null;
            if (Aliases.TryGetValue(keyToken, out var alias)) return Join(ctrl, alt, shift, alias);
            if (keyToken.Length == 1)
            {
                char c = keyToken[0];
                if (char.IsControl(c)) return null;
                if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z')
                {
                    char upper = char.ToUpperInvariant(c);
                    if (ctrl || alt) return Join(ctrl, alt, shift, upper.ToString());
                    return shift || char.IsUpper(c) ? "Shift+" + upper : char.ToLowerInvariant(c).ToString();
                }
                if (char.IsDigit(c) && (ctrl || alt)) return Join(ctrl, alt, shift, c.ToString());
                if (shift) return null;
                return ctrl || alt ? Join(ctrl, alt, false, c.ToString()) : c.ToString();
            }
            if (keyToken.Length is 2 or 3 && (keyToken[0] is 'f' or 'F') && int.TryParse(keyToken[1..], out int fn) && fn is >= 1 and <= 24)
                return Join(ctrl, alt, shift, "F" + fn);
            if (Enum.TryParse<ConsoleKey>(keyToken, ignoreCase: true, out var key) && !int.TryParse(keyToken, out _))
                return Join(ctrl, alt, shift, KeyName(key) ?? key.ToString());
            return null;
        }

        /// <summary>A key that types a character in a text box: a letter, digit, symbol or Space without Ctrl/Alt.</summary>
        internal static bool TypesText(string canonical) =>
            canonical.Length == 1 || canonical == "Space"
            || canonical.Length == 7 && canonical.StartsWith("Shift+", StringComparison.Ordinal);

        /// <summary>Why <paramref name="canonical"/> cannot be bound to <paramref name="actionId"/>, or null when it can.</summary>
        internal static string? Validate(string actionId, string canonical)
        {
            if (!ById.TryGetValue(actionId, out var action)) return $"There is no action called {actionId}.";
            if (Reserved.Contains(canonical)) return $"{canonical} is fixed on every screen and cannot be rebound.";
            if (action.Context is Navigation or Columns or Keys or Picker
                && canonical is "Up" or "Down" or "PageUp" or "PageDown" or "Home" or "End" or "Left" or "Right" or "Space" or "Backspace")
                return $"{canonical} is a fixed navigation control on this screen.";
            if (TextContexts.Contains(action.Context) && (TypesText(canonical) || TextEditingKeys.Contains(canonical)))
                return $"{canonical} types or edits text on this screen. Choose a key with Ctrl or Alt, or a key such as F2.";
            return null;
        }

        // ── Current bindings ─────────────────────────

        static string? _path;
        static Dictionary<string, string[]>? _overrides;
        static Dictionary<(string Context, string Key), string>? _map;
        static List<string> _warnings = new();

        internal static string FilePath => _path ??= AppPaths.AppDataPath("cli-keys.txt");
        internal static bool DeferSave { get; set; }
        internal static Dictionary<string, string[]> Snapshot() => Overrides.ToDictionary(e => e.Key, e => e.Value.ToArray());
        internal static void Restore(Dictionary<string, string[]> values) { _overrides = values; _map = null; }
        internal static string? PersistDraft()
        {
            bool deferred = DeferSave;
            try { DeferSave = false; return Save(Snapshot()); }
            finally { DeferSave = deferred; }
        }

        /// <summary>Points the bindings at another file (tests) and drops what was loaded.</summary>
        internal static void UseFile(string? path)
        {
            _path = path;
            _overrides = null;
            _map = null;
            _warnings = new();
        }

        /// <summary>Problems found in cli-keys.txt on load; each line was ignored and its defaults kept.</summary>
        internal static IReadOnlyList<string> Warnings { get { _ = Overrides; return _warnings; } }

        static Dictionary<string, string[]> Overrides
        {
            get
            {
                if (_overrides != null) return _overrides;
                var warnings = new List<string>();
                IEnumerable<string> lines = Array.Empty<string>();
                try { if (File.Exists(FilePath)) lines = File.ReadAllLines(FilePath); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { warnings.Add($"Could not read {FilePath}: {e.Message}"); }
                _overrides = ParseLines(lines, warnings);
                _warnings = warnings;
                return _overrides;
            }
        }

        internal static IReadOnlyList<string> Current(string actionId) =>
            Overrides.TryGetValue(actionId, out var keys) ? keys : ById[actionId].Defaults;

        internal static bool IsDefault(string actionId) => Current(actionId).SequenceEqual(ById[actionId].Defaults);

        static Dictionary<(string, string), string> Map
        {
            get
            {
                if (_map != null) return _map;
                var map = new Dictionary<(string, string), string>();
                foreach (var action in Actions)
                    foreach (string key in Current(action.Id))
                        map.TryAdd((action.Context, key), action.Id);
                return _map = map;
            }
        }

        /// <summary>The action <paramref name="key"/> triggers on the given screens, or null.</summary>
        internal static string? Resolve(ConsoleKeyInfo key, params string[] contexts)
        {
            string spec = Format(key);
            string? hit = Find(spec, contexts);
            // Caps Lock or Shift on a single letter still triggers a plain-letter binding,
            // unless the shifted letter is bound to something of its own.
            if (hit == null && spec.Length == 7 && spec.StartsWith("Shift+", StringComparison.Ordinal) && char.IsLetter(spec[6]))
                hit = Find(char.ToLowerInvariant(spec[6]).ToString(), contexts);
            return hit;
        }

        static string? Find(string spec, string[] contexts)
        {
            foreach (string context in contexts)
                if (Map.TryGetValue((context, spec), out var id)) return id;
            return null;
        }

        internal static bool Is(ConsoleKeyInfo key, string actionId) =>
            Resolve(key, ById[actionId].Context) == actionId;

        /// <summary>The first key for an action, for hint lines; "unbound" when it has none.</summary>
        internal static string Hint(string actionId) => Current(actionId) is { Count: > 0 } keys ? keys[0] : "unbound";

        /// <summary>Every key for an action, as the editor and <c>keys list</c> show them.</summary>
        internal static string Describe(string actionId) => Current(actionId) is { Count: > 0 } keys ? string.Join(", ", keys) : "unbound";

        /// <summary>Other actions already using <paramref name="canonical"/> on a screen that is live together with this action's.</summary>
        internal static List<string> Conflicts(string actionId, string canonical)
        {
            string context = ById[actionId].Context;
            var shared = ActiveTogether.Where(g => g.Contains(context)).SelectMany(g => g).ToHashSet();
            return Actions.Where(a => a.Id != actionId && shared.Contains(a.Context) && Current(a.Id).Contains(canonical))
                .Select(a => a.Id).ToList();
        }

        /// <summary>Replaces an action's keys and saves. Returns an error message, or null on success.</summary>
        internal static string? Set(string actionId, IEnumerable<string> keys)
        {
            if (!ById.ContainsKey(actionId)) return $"There is no action called {actionId}. Use keys list to see them.";
            var canonical = new List<string>();
            foreach (string raw in keys)
            {
                if (Parse(raw) is not { } key) return $"\"{raw}\" is not a key name. For shifted punctuation, enter the character you type. Examples: Ctrl+R, Alt+D, F2, PageDown, q, /";
                if (Validate(actionId, key) is { } error) return error;
                if (!canonical.Contains(key)) canonical.Add(key);
            }
            var updated = new Dictionary<string, string[]>(Overrides);
            if (canonical.SequenceEqual(ById[actionId].Defaults)) updated.Remove(actionId);
            else updated[actionId] = canonical.ToArray();
            return Save(updated);
        }

        internal static string? Reset(string actionId)
        {
            if (!ById.ContainsKey(actionId)) return $"There is no action called {actionId}. Use keys list to see them.";
            var updated = new Dictionary<string, string[]>(Overrides);
            updated.Remove(actionId);
            return Save(updated);
        }

        internal static string? ResetAll() => Save(new Dictionary<string, string[]>());

        static string? Save(Dictionary<string, string[]> overrides)
        {
            if (DeferSave) { Restore(overrides); return null; }
            try
            {
                string path = FilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string temp = path + ".tmp";
                File.WriteAllLines(temp, FormatLines(overrides));
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return $"Could not save {FilePath}: {e.Message}";
            }
            _overrides = overrides;
            _map = null;
            return null;
        }

        // ── File format ──────────────────────────────

        /// <summary>
        /// Reads <c>action.id = Key, Key</c> lines. An empty value unbinds the action. Unknown actions,
        /// unreadable keys and keys an action may not use are reported and skipped; a line left with
        /// no usable key keeps the action's defaults.
        /// </summary>
        internal static Dictionary<string, string[]> ParseLines(IEnumerable<string> lines, List<string> warnings)
        {
            var result = new Dictionary<string, string[]>();
            int number = 0;
            foreach (string rawLine in lines)
            {
                number++;
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) { warnings.Add($"cli-keys.txt line {number}: expected action = key"); continue; }
                string id = line[..eq].Trim();
                if (!ById.ContainsKey(id)) { warnings.Add($"cli-keys.txt line {number}: unknown action \"{id}\""); continue; }
                string value = line[(eq + 1)..].Trim();
                if (value.Length == 0) { result[id] = Array.Empty<string>(); continue; }
                var keys = new List<string>();
                foreach (string part in SplitKeys(value))
                {
                    if (Parse(part) is not { } key) { warnings.Add($"cli-keys.txt line {number}: \"{part}\" is not a key name. For shifted punctuation, enter the character you type."); continue; }
                    if (Validate(id, key) is { } error) { warnings.Add($"cli-keys.txt line {number}: {error}"); continue; }
                    if (!keys.Contains(key)) keys.Add(key);
                }
                if (keys.Count > 0) result[id] = keys.ToArray();
            }
            return result;
        }

        /// <summary>
        /// Splits a list of keys on commas and spaces (no key name contains a space). A comma is the
        /// key itself when it starts a key or follows a modifier: ", q" is comma and q, "Ctrl+," is Ctrl+comma.
        /// </summary>
        internal static IEnumerable<string> SplitKeys(string value)
        {
            var parts = new List<string>();
            var current = new System.Text.StringBuilder();
            bool separatorOwed = false; // a key just ended, so the next comma separates rather than names a key
            void Flush()
            {
                if (current.Length == 0) return;
                parts.Add(current.ToString());
                current.Clear();
                separatorOwed = true;
            }
            foreach (char c in value)
            {
                if (char.IsWhiteSpace(c)) { Flush(); continue; }
                if (c == ',')
                {
                    if (current.Length > 0 && current[^1] != '+') { Flush(); separatorOwed = false; continue; }
                    if (current.Length == 0 && separatorOwed) { separatorOwed = false; continue; }
                    current.Append(c);   // the comma key itself, alone or after a modifier
                    Flush();
                    continue;
                }
                current.Append(c);
            }
            Flush();
            return parts;
        }

        internal static IEnumerable<string> FormatLines(Dictionary<string, string[]> overrides)
        {
            yield return "# AudioAuditor CLI key bindings. Change them with: audioauditor keys";
            yield return "# One line per action: action.id = Key, Key   (leave the value empty to unbind)";
            foreach (var action in Actions)
                if (overrides.TryGetValue(action.Id, out var keys))
                    yield return $"{action.Id} = {string.Join(", ", keys)}";
        }
    }
}
