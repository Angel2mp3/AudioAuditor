using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace AudioQualityChecker.CLI
{
    partial class Program
    {
        // ═══════════════════════════════════════════
        //  keys: view and change key bindings
        // ═══════════════════════════════════════════

        const string KeysUsage = """
USAGE: audioauditor keys [list | set <action> <key>[, <key>] | reset [<action>]]

  keys                      Open the key editor (in a terminal); elsewhere the same as keys list
  keys list                 Show every action, its keys and its defaults
  keys set <action> <keys>  Bind keys to an action, e.g. keys set prompt.historySearch Ctrl+R, Alt+R
                            Use "none" to leave an action without a key
  keys reset [<action>]     Put one action, or every action, back to its default keys

OPTIONS:
  --json                    With list: print the bindings as JSON
  --force                   With set: take the key away from an action that already uses it

Key names: Ctrl+R, Alt+D, Shift+Tab, F2, PageDown, Home, Up, Space, or a single character such as q or /.
Enter, Esc and Ctrl+C always keep their meaning, and keys that type text cannot be bound on screens
where you type (the prompt and the search bar).
""";

        static int RunKeys(string[] args)
        {
            if (args.Contains("--help") || args.Contains("-h")) { Console.WriteLine(KeysUsage); return 0; }
            bool json = args.Contains("--json", StringComparer.OrdinalIgnoreCase);
            bool force = args.Contains("--force", StringComparer.OrdinalIgnoreCase);
            var rest = args.Where(a => !a.Equals("--json", StringComparison.OrdinalIgnoreCase) && !a.Equals("--force", StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (string warning in KeyBindings.Warnings) Console.Error.WriteLine(warning + " (ignored; defaults kept)");

            string sub = rest.Length > 0 ? rest[0].ToLowerInvariant() : "";
            switch (sub)
            {
                case "" when !json && CanUseLiveTerminal():
                    RunKeyEditor();
                    return 0;
                case "" or "list":
                    if (json) PrintKeysJson(); else PrintKeys();
                    return 0;
                case "set":
                    if (rest.Length < 3) return Error("Usage: keys set <action> <key>[, <key>]   (keys list shows the actions)");
                    return SetKeysCommand(rest[1], string.Join(' ', rest.Skip(2)), force);
                case "reset":
                    if (rest.Length == 1)
                    {
                        if (KeyBindings.ResetAll() is { } error) return Error(error);
                        Console.WriteLine("  Every key is back to its default.");
                        return 0;
                    }
                    if (!KeyBindings.ById.ContainsKey(rest[1])) return Error(UnknownActionMessage(rest[1]));
                    if (KeyBindings.Reset(rest[1]) is { } resetError) return Error(resetError);
                    Console.WriteLine($"  {rest[1]} is back to {KeyBindings.Describe(rest[1])}.");
                    return 0;
                default:
                    return Error($"Unknown keys command: {rest[0]}.\n{KeysUsage}");
            }
        }

        static string UnknownActionMessage(string id)
        {
            var close = KeyBindings.Actions.Where(a => a.Id.Contains(id, StringComparison.OrdinalIgnoreCase)
                || id.Contains(a.Id.Split('.')[^1], StringComparison.OrdinalIgnoreCase)).Select(a => a.Id).Take(5).ToList();
            return $"There is no action called {id}." + (close.Count > 0 ? $" Did you mean {string.Join(", ", close)}?" : " Use keys list to see them.");
        }

        static int SetKeysCommand(string id, string value, bool force)
        {
            if (!KeyBindings.ById.ContainsKey(id)) return Error(UnknownActionMessage(id));
            var keys = value.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) ? new List<string>() : KeyBindings.SplitKeys(value).ToList();
            foreach (string raw in keys)
            {
                if (KeyBindings.Parse(raw) is not { } key) return Error($"\"{raw}\" is not a key name. Examples: Ctrl+R, Alt+D, F2, PageDown, q, /");
                if (KeyBindings.Validate(id, key) is { } invalid) return Error(invalid);
                foreach (string other in KeyBindings.Conflicts(id, key))
                {
                    if (!force)
                        return Error($"{key} already does \"{KeyBindings.ById[other].Label}\" ({other}). Change that first, or add --force to move the key here.");
                    if (KeyBindings.Set(other, KeyBindings.Current(other).Where(k => k != key)) is { } moveError) return Error(moveError);
                    Console.WriteLine($"  Removed {key} from {other}.");
                }
            }
            if (KeyBindings.Set(id, keys) is { } error) return Error(error);
            Console.WriteLine($"  {id}: {KeyBindings.Describe(id)}");
            return 0;
        }

        static void PrintKeys()
        {
            int idWidth = KeyBindings.Actions.Max(a => a.Id.Length) + 2;
            foreach (var (context, title) in KeyBindings.Contexts)
            {
                Console.WriteLine();
                ColorWriteLine(ConsoleColor.Cyan, "  " + title);
                foreach (var action in KeyBindings.Actions.Where(a => a.Context == context))
                {
                    bool changed = !KeyBindings.IsDefault(action.Id);
                    Console.Write("    " + action.Id.PadRight(idWidth));
                    if (changed) SetColor(ConsoleColor.Yellow);
                    Console.Write(KeyBindings.Describe(action.Id).PadRight(24));
                    if (changed) ResetColor();
                    Console.WriteLine(action.Label + (changed ? $"  (default: {string.Join(", ", action.Defaults)})" : ""));
                }
            }
            Console.WriteLine();
            ColorWriteLine(ConsoleColor.DarkGray, $"  Change keys with: keys set <action> <key>   ·   keys reset [<action>]   ·   saved in {KeyBindings.FilePath}");
        }

        static void PrintKeysJson()
        {
            var rows = KeyBindings.Actions.Select(a => new
            {
                id = a.Id,
                screen = a.Context,
                label = a.Label,
                keys = KeyBindings.Current(a.Id),
                defaults = a.Defaults,
                changed = !KeyBindings.IsDefault(a.Id),
            });
            Console.WriteLine(JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
        }

        // ── Interactive editor ───────────────────────

        sealed record EditorRow(string? ActionId, string Text);

        static void RunKeyEditor()
        {
            using var navigationScreen = new NavigationScreen();
            int selected = 0, scroll = 0;
            string status = "", filter = "";
            bool filtering = false;
            bool treatCtrlC = Console.TreatControlCAsInput;
            Console.TreatControlCAsInput = true;
            Console.Out.Flush();
            try
            {
                while (true)
                {
                    var size = WindowSize();
                    int width = size.Width - 1;
                    var rows = KeyEditorRows(filter, width);
                    var choices = rows.Select((r, i) => (r, i)).Where(x => x.r.ActionId != null).Select(x => x.i).ToList();
                    selected = Math.Clamp(selected, 0, Math.Max(0, choices.Count - 1));
                    int listHeight = Math.Max(1, size.Height - 5);
                    int selectedLine = choices.Count > 0 ? choices[selected] : 0;
                    if (selectedLine < scroll + 1) scroll = Math.Max(0, selectedLine - 1);
                    if (selectedLine >= scroll + listHeight) scroll = selectedLine - listHeight + 1;
                    scroll = Math.Clamp(scroll, 0, Math.Max(0, rows.Count - listHeight));

                    var screen = new List<string>
                    {
                        Paint(ConsoleColor.Cyan, " Key bindings ") + Paint(ConsoleColor.DarkGray, KeyBindings.DeferSave ? "settings draft — session or defaults" : $"saved in {KeyBindings.FilePath}"),
                        Paint(ConsoleColor.DarkGray, filter.Length > 0 || filtering ? $" filter: {filter}" : " Changed keys are shown in yellow."),
                    };
                    for (int i = scroll; i < Math.Min(rows.Count, scroll + listHeight); i++)
                    {
                        var row = rows[i];
                        if (row.ActionId == null) { screen.Add(row.Text); continue; }
                        screen.Add(choices.Count > 0 && i == choices[selected]
                            ? $"\x1b[7m{TerminalFrame.Pad(TerminalFrame.Clip(StripColor(row.Text), width), width)}\x1b[0m"
                            : row.Text);
                    }
                    if (choices.Count == 0) screen.Add(Paint(ConsoleColor.DarkGray, "  No action matches the filter."));
                    while (screen.Count < listHeight + 2) screen.Add("");
                    screen.Add(status.Length > 0 ? Paint(ConsoleColor.Cyan, " " + status) : "");
                    screen.Add(filtering
                        ? Paint(ConsoleColor.Green, " Filter: ") + filter + "▏" + Paint(ConsoleColor.DarkGray, "   Enter or Esc done")
                        : Paint(ConsoleColor.DarkGray, ShortFooter(width, "keys.help", "Enter change · a add · d remove", "Esc done")));
                    DrawScreen(screen, width);

                    if (ReadKeyOrResize(size) is not { } key) continue;
                    if (KeyBindings.Is(key, "keys.help")) { ShowContextHelp(KeyBindings.Keys, "Up/Down: choose action\nEnter: change key\na: add key\nd: remove key\nr: reset selected action\nShift+R: reset all\n/: filter actions"); continue; }
                    bool ctrlC = key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.C;
                    if (filtering)
                    {
                        if (key.Key is ConsoleKey.Enter or ConsoleKey.Escape || ctrlC) filtering = false;
                        else if (key.Key == ConsoleKey.Backspace) { if (filter.Length > 0) filter = filter[..^1]; selected = 0; }
                        else if (!char.IsControl(key.KeyChar)) { filter += key.KeyChar; selected = 0; }
                        continue;
                    }
                    // The editor's own keys are fixed, so a mistake elsewhere can always be undone here.
                    string? id = choices.Count > 0 ? rows[choices[selected]].ActionId : null;
                    status = "";
                    switch (key.Key)
                    {
                        case ConsoleKey.Escape: return;
                        case ConsoleKey.UpArrow: selected--; continue;
                        case ConsoleKey.DownArrow: selected++; continue;
                        case ConsoleKey.PageUp: selected -= listHeight - 1; continue;
                        case ConsoleKey.PageDown: selected += listHeight - 1; continue;
                        case ConsoleKey.Home: selected = 0; continue;
                        case ConsoleKey.End: selected = int.MaxValue; continue;
                        case ConsoleKey.Enter when id != null: status = CaptureBinding(id, add: false, screen, width); continue;
                        case ConsoleKey.Delete when id != null: status = RemoveBinding(id, screen, width); continue;
                    }
                    if (ctrlC) return;
                    switch (key.KeyChar)
                    {
                        case 'q': return;
                        case 'a' when id != null: status = CaptureBinding(id, add: true, screen, width); break;
                        case 'd' when id != null: status = RemoveBinding(id, screen, width); break;
                        case 'r' when id != null:
                            status = KeyBindings.Reset(id) ?? $"{KeyBindings.ById[id].Label}: back to {KeyBindings.Describe(id)}";
                            break;
                        case 'R':
                            if (AskYes(screen, width, "Put every key back to its default? Press y to confirm, any other key to cancel."))
                                status = KeyBindings.ResetAll() ?? "Every key is back to its default.";
                            else status = "Nothing was changed.";
                            break;
                        case '/': filtering = true; break;
                        case 'j': selected++; break;
                        case 'k': selected--; break;
                    }
                }
            }
            finally
            {
                Console.Out.Flush();
                Console.TreatControlCAsInput = treatCtrlC;
            }
        }

        static string StripColor(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"\x1b\[[0-9;]*[A-Za-z]", "");

        static List<EditorRow> KeyEditorRows(string filter, int width)
        {
            var rows = new List<EditorRow>();
            int labelWidth = Math.Clamp(width - 40, 20, KeyBindings.Actions.Max(a => a.Label.Length) + 2);
            foreach (var (context, title) in KeyBindings.Contexts)
            {
                var actions = KeyBindings.Actions.Where(a => a.Context == context && (filter.Length == 0
                    || a.Label.Contains(filter, StringComparison.OrdinalIgnoreCase) || a.Id.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || KeyBindings.Describe(a.Id).Contains(filter, StringComparison.OrdinalIgnoreCase))).ToList();
                if (actions.Count == 0) continue;
                if (rows.Count > 0) rows.Add(new EditorRow(null, ""));
                rows.Add(new EditorRow(null, Paint(ConsoleColor.Cyan, "  " + title)));
                foreach (var action in actions)
                {
                    bool changed = !KeyBindings.IsDefault(action.Id);
                    string label = action.Label.Length <= labelWidth ? action.Label.PadRight(labelWidth) : action.Label[..(labelWidth - 1)] + "… ";
                    string keys = KeyBindings.Describe(action.Id);
                    rows.Add(new EditorRow(action.Id, "    " + label + (changed ? Paint(ConsoleColor.Yellow, keys) : keys)
                        + (changed ? Paint(ConsoleColor.DarkGray, $"   default {string.Join(", ", action.Defaults)}") : "")));
                }
            }
            return rows;
        }

        /// <summary>Draws the editor with a question in the status line and waits for one key.</summary>
        static ConsoleKeyInfo AskKey(List<string> screen, int width, string question)
        {
            var shown = new List<string>(screen);
            if (shown.Count >= 2) shown[^2] = Paint(ConsoleColor.Yellow, " " + question);
            DrawScreen(shown, width);
            return Console.ReadKey(intercept: true);
        }

        static bool AskYes(List<string> screen, int width, string question) =>
            AskKey(screen, width, question).KeyChar is 'y' or 'Y';

        /// <summary>Reads the next key pressed and binds it: as the action's first key, or added after its others.</summary>
        static string CaptureBinding(string id, bool add, List<string> screen, int width)
        {
            var action = KeyBindings.ById[id];
            var pressed = AskKey(screen, width, $"Press the key for \"{action.Label}\" (Esc cancels)");
            if (pressed.Key == ConsoleKey.Escape) return "Nothing was changed.";
            string key = KeyBindings.Format(pressed);
            if (KeyBindings.Validate(id, key) is { } invalid) return $"Terminal sent {key}. {invalid}";
            var current = KeyBindings.Current(id).ToList();
            if (current.Contains(key) && (add || current[0] == key)) return $"{key} already does this.";
            foreach (string other in KeyBindings.Conflicts(id, key))
            {
                if (!AskYes(screen, width, $"{key} already does \"{KeyBindings.ById[other].Label}\". Press y to move it here, any other key to cancel."))
                    return "Nothing was changed.";
                if (KeyBindings.Set(other, KeyBindings.Current(other).Where(k => k != key)) is { } moveError) return moveError;
            }
            current.Remove(key);
            if (add) current.Add(key);
            else if (current.Count > 0) current[0] = key;
            else current.Add(key);
            return KeyBindings.Set(id, current) ?? $"{action.Label}: {KeyBindings.Describe(id)}  (terminal sent {key})";
        }

        static string RemoveBinding(string id, List<string> screen, int width)
        {
            var current = KeyBindings.Current(id).ToList();
            if (current.Count == 0) return "This action has no key to remove.";
            string removed = current[0];
            if (current.Count > 1)
            {
                string choices = string.Join("   ", current.Select((k, i) => $"{i + 1} {k}"));
                var pressed = AskKey(screen, width, $"Remove which key? {choices}   (Esc cancels)");
                int index = pressed.KeyChar - '1';
                if (index < 0 || index >= current.Count) return "Nothing was changed.";
                removed = current[index];
            }
            current.Remove(removed);
            return KeyBindings.Set(id, current) ?? $"Removed {removed}. {KeyBindings.ById[id].Label}: {KeyBindings.Describe(id)}";
        }
    }
}
