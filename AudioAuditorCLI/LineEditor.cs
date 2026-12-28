using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace AudioQualityChecker.CLI
{
    /// <summary>How the prompt colours one word.</summary>
    internal enum TokenKind { Plain, Command, UnknownCommand, Flag, UnknownFlag, MissingPath, Ghost, Label }

    /// <summary>
    /// Prompt line editing for interactive mode: cursor keys, history, Tab completion of commands,
    /// flags and paths, a grey suggestion from history, Ctrl+R history search and word editing.
    /// Keys go through <see cref="KeyBindings"/>, so all of them can be changed with <c>keys</c>.
    /// When input or output is redirected (scripts, tests) it is a plain <see cref="Console.ReadLine"/>,
    /// so piped sessions behave exactly as before.
    /// </summary>
    internal sealed class LineEditor
    {
        const string Esc = "\x1b";
        const int MaxHistory = 500;

        private readonly List<string> _history = new();
        private readonly string? _historyPath;
        private readonly IReadOnlyList<string> _commands;

        internal LineEditor(string? historyPath, IReadOnlyList<string> commands)
        {
            _historyPath = historyPath;
            _commands = commands;
            if (historyPath == null) return;
            try { if (File.Exists(historyPath)) _history.AddRange(File.ReadAllLines(historyPath).Where(l => l.Length > 0).TakeLast(MaxHistory)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        /// <summary>Whether a first word is a command, aliases included. Defaults to the command list.</summary>
        internal Func<string, bool>? IsCommand { get; set; }

        /// <summary>The flags a command accepts, or null when it has no option table (nothing is marked unknown then).</summary>
        internal Func<string, IReadOnlyCollection<string>?>? OptionsFor { get; set; }

        /// <summary>A one-line description of a command's flag, for the double-Tab listing.</summary>
        internal Func<string, string, string?>? FlagHelp { get; set; }

        /// <summary>The opening colour escape for each kind of word; null or "" draws it plain.</summary>
        internal Func<TokenKind, string>? Colorize { get; set; }

        internal Func<string, string, int, (string Text, int Cursor)?>? Navigate { get; set; }
        internal string? InitialText { get; set; }
        internal bool SubmitNavigation { get; set; }
        internal bool Suggestions { get; set; } = true;
        internal Action? Help { get; set; }
        internal bool EscapeCancels { get; set; }

        internal IReadOnlyList<string> History => _history;

        /// <summary>Command lines carrying a credential are never written to history.</summary>
        internal static bool IsSensitive(string line) =>
            Program.SplitInteractiveInput(line).Any(token =>
                token.StartsWith("--", StringComparison.Ordinal)
                && (token.Contains("key", StringComparison.OrdinalIgnoreCase) || token.Contains("token", StringComparison.OrdinalIgnoreCase)
                    || token.Contains("secret", StringComparison.OrdinalIgnoreCase) || token.Contains("password", StringComparison.OrdinalIgnoreCase)));

        internal void Remember(string line)
        {
            if (line.Length == 0 || IsSensitive(line) || (_history.Count > 0 && _history[^1] == line)) return;
            _history.Add(line);
            if (_history.Count > MaxHistory) _history.RemoveRange(0, _history.Count - MaxHistory);
            Save();
        }

        internal void ClearHistory()
        {
            _history.Clear();
            try { if (_historyPath != null && File.Exists(_historyPath)) File.Delete(_historyPath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        private void Save()
        {
            if (_historyPath == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_historyPath)!);
                File.WriteAllLines(_historyPath, _history);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        // ── Editing helpers (pure, unit-tested) ─────

        /// <summary>The rest of the newest history entry that starts with <paramref name="line"/>, or null.</summary>
        internal static string? Suggest(IReadOnlyList<string> history, string line)
        {
            if (line.Length == 0) return null;
            for (int i = history.Count - 1; i >= 0; i--)
                if (history[i].Length > line.Length && history[i].StartsWith(line, StringComparison.Ordinal))
                    return history[i][line.Length..];
            return null;
        }

        /// <summary>Index of the newest history entry before <paramref name="before"/> containing <paramref name="query"/>, skipping <paramref name="skip"/>; -1 when none.</summary>
        internal static int FindInHistory(IReadOnlyList<string> history, string query, int before, string? skip = null)
        {
            for (int i = Math.Min(before, history.Count) - 1; i >= 0; i--)
                if (history[i].Contains(query, StringComparison.OrdinalIgnoreCase) && history[i] != skip)
                    return i;
            return -1;
        }

        // Words end at spaces and path separators, so Ctrl+W takes one folder off a path at a time.
        static bool IsWordBoundary(char c) => c is ' ' or '\\' or '/';

        internal static int WordLeft(string line, int cursor)
        {
            int i = Math.Clamp(cursor, 0, line.Length);
            while (i > 0 && IsWordBoundary(line[i - 1])) i--;
            while (i > 0 && !IsWordBoundary(line[i - 1])) i--;
            return i;
        }

        internal static int WordRight(string line, int cursor)
        {
            int i = Math.Clamp(cursor, 0, line.Length);
            while (i < line.Length && IsWordBoundary(line[i])) i++;
            while (i < line.Length && !IsWordBoundary(line[i])) i++;
            return i;
        }

        /// <summary>Words split on spaces outside quotes. End is exclusive; Text has the quotes removed.</summary>
        internal static List<(int Start, int End, string Text)> Tokenize(string line)
        {
            var tokens = new List<(int, int, string)>();
            int i = 0;
            while (i < line.Length)
            {
                while (i < line.Length && line[i] == ' ') i++;
                if (i >= line.Length) break;
                int start = i;
                bool quoted = false;
                var text = new StringBuilder();
                while (i < line.Length && (quoted || line[i] != ' '))
                {
                    if (line[i] == '"') quoted = !quoted;
                    else text.Append(line[i]);
                    i++;
                }
                tokens.Add((start, i, text.ToString()));
            }
            return tokens;
        }

        /// <summary>A word that is meant as a file or folder: it has a separator, a drive, or starts with . or ~.</summary>
        internal static bool LooksLikePath(string text) =>
            text.Length > 0
            && (text.Contains('\\') || text.Contains('/') || text.StartsWith('.') || text.StartsWith('~')
                || (text.Length >= 2 && text[1] == ':' && char.IsLetter(text[0])))
            // query syntax such as folder:live/2019 is not a path
            && !(text.IndexOf(':') > 1);

        /// <summary>
        /// One kind per character of <paramref name="line"/>. The word under the cursor is never shown as
        /// an error, since it is still being typed. Network paths are never checked, so a slow share
        /// cannot stall typing.
        /// </summary>
        internal static TokenKind[] Classify(string line, int cursor, bool pathsOnly, Func<string, bool> isCommand,
            IReadOnlyList<string> commands, Func<string, IReadOnlyCollection<string>?>? optionsFor, Func<string, bool> pathExists)
        {
            var kinds = new TokenKind[line.Length];
            var tokens = Tokenize(line);
            string command = tokens.Count > 0 ? tokens[0].Text : "";
            IReadOnlyCollection<string>? options = !pathsOnly && tokens.Count > 1 ? optionsFor?.Invoke(command) : null;
            bool afterFlag = false;
            for (int t = 0; t < tokens.Count; t++)
            {
                var (start, end, text) = tokens[t];
                bool underCursor = cursor >= start && cursor <= end;
                TokenKind kind;
                if (!pathsOnly && t == 0)
                {
                    kind = isCommand(text) ? TokenKind.Command
                        : underCursor && commands.Any(c => c.StartsWith(text, StringComparison.OrdinalIgnoreCase)) ? TokenKind.Plain
                        : LooksLikePath(text) || pathExists(text) ? PathKind(text, underCursor, pathExists)
                        : underCursor ? TokenKind.Plain
                        : TokenKind.UnknownCommand;
                }
                else if (!pathsOnly && text.StartsWith('-') && text.Length > 1)
                {
                    bool shortFlag = text.Length == 2 && text[1] != '-';
                    kind = options == null || shortFlag ? TokenKind.Plain
                        : options.Contains(text, StringComparer.OrdinalIgnoreCase) ? TokenKind.Flag
                        : underCursor && options.Any(o => o.StartsWith(text, StringComparison.OrdinalIgnoreCase)) ? TokenKind.Plain
                        : TokenKind.UnknownFlag;
                    afterFlag = true;
                    Fill(kinds, start, end, kind);
                    continue;
                }
                else kind = afterFlag ? TokenKind.Plain : PathKind(text, underCursor, pathExists);
                afterFlag = false;
                Fill(kinds, start, end, kind);
            }
            return kinds;
        }

        static TokenKind PathKind(string text, bool underCursor, Func<string, bool> pathExists)
        {
            if (underCursor || !LooksLikePath(text) || text.StartsWith(@"\\", StringComparison.Ordinal) || text.StartsWith("//", StringComparison.Ordinal))
                return TokenKind.Plain;
            return pathExists(text) ? TokenKind.Plain : TokenKind.MissingPath;
        }

        static void Fill(TokenKind[] kinds, int start, int end, TokenKind kind)
        {
            for (int i = start; i < end && i < kinds.Length; i++) kinds[i] = kind;
        }

        static bool PathExists(string text)
        {
            try
            {
                string path = text.StartsWith('~') && !OperatingSystem.IsWindows()
                    ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + text[1..] : text;
                return File.Exists(path) || Directory.Exists(path);
            }
            catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException) { return false; }
        }

        // ── Reading a line ──────────────────────────

        /// <summary>
        /// Reads one line. <paramref name="prompt"/> may contain colour codes;
        /// <paramref name="promptWidth"/> is its visible width. With <paramref name="pathsOnly"/>
        /// the first word completes as a path rather than a command. Returns null at end of input.
        /// </summary>
        internal string? ReadLine(string prompt, int promptWidth, bool live, bool pathsOnly = false)
        {
            if (!live)
            {
                Console.Write(StripAnsi(prompt));
                return Console.ReadLine();
            }

            var buffer = new StringBuilder(InitialText ?? "");
            InitialText = null;
            int cursor = buffer.Length, start = 0, historyIndex = _history.Count;
            string pending = "";
            bool lastWasTab = false;
            // Ctrl+R state: null when not searching.
            string? searchQuery = null;
            int searchMatch = -1;
            string savedBuffer = "";
            var pathCache = new Dictionary<string, bool>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            bool CachedExists(string text)
            {
                if (!pathCache.TryGetValue(text, out bool exists)) pathCache[text] = exists = PathExists(text);
                return exists;
            }

            bool treatCtrlC = Console.TreatControlCAsInput;
            Console.TreatControlCAsInput = true;
            try
            {
                while (true)
                {
                    string? ghost = Suggestions && searchQuery == null && cursor == buffer.Length ? Suggest(_history, buffer.ToString()) : null;
                    if (searchQuery != null) RenderSearch(searchQuery, searchMatch >= 0 ? _history[searchMatch] : null);
                    else Render(prompt, promptWidth, buffer, cursor, ref start, pathsOnly, ghost, CachedExists);

                    var key = Console.ReadKey(intercept: true);
                    bool control = key.Modifiers.HasFlag(ConsoleModifiers.Control);
                    string? action = KeyBindings.Resolve(key, KeyBindings.Prompt);
                    if (action == "prompt.help") { Help?.Invoke(); continue; }

                    if (searchQuery != null)
                    {
                        // Inside Ctrl+R: typing narrows, the search key steps to older matches,
                        // Enter runs the match, Esc puts the line back, anything else edits the match.
                        string? match = searchMatch >= 0 ? _history[searchMatch] : null;
                        if (key.Key == ConsoleKey.Escape || (control && key.Key == ConsoleKey.C))
                        {
                            searchQuery = null;
                            buffer.Clear().Append(savedBuffer);
                            cursor = buffer.Length;
                            continue;
                        }
                        if (key.Key == ConsoleKey.Enter)
                        {
                            buffer.Clear().Append(match ?? savedBuffer);
                            searchQuery = null;
                            Render(prompt, promptWidth, buffer, buffer.Length, ref start, pathsOnly, null, CachedExists);
                            Console.WriteLine();
                            return buffer.ToString();
                        }
                        if (action == "prompt.historySearch")
                        {
                            if (match != null)
                            {
                                int older = FindInHistory(_history, searchQuery, searchMatch, skip: match);
                                if (older >= 0) searchMatch = older;
                            }
                            continue;
                        }
                        if (key.Key == ConsoleKey.Backspace)
                        {
                            if (searchQuery.Length > 0) searchQuery = searchQuery[..^1];
                            searchMatch = FindInHistory(_history, searchQuery, _history.Count);
                            continue;
                        }
                        if (!char.IsControl(key.KeyChar))
                        {
                            searchQuery += key.KeyChar;
                            searchMatch = FindInHistory(_history, searchQuery, _history.Count);
                            continue;
                        }
                        // Any other key takes the match into the line for editing.
                        buffer.Clear().Append(match ?? savedBuffer);
                        cursor = buffer.Length;
                        searchQuery = null;
                        continue;
                    }

                    bool tab = action == "prompt.complete";
                    string line = buffer.ToString();
                    switch (action)
                    {
                        case "prompt.menu":
                        case "prompt.picker":
                            if (!pathsOnly && Navigate?.Invoke(action, line, cursor) is { } navigation)
                            {
                                buffer.Clear().Append(navigation.Text); cursor = navigation.Cursor;
                                if (SubmitNavigation)
                                {
                                    SubmitNavigation = false;
                                    Console.WriteLine();
                                    return navigation.Text;
                                }
                            }
                            break;
                        case "prompt.complete":
                            Complete(buffer, ref cursor, pathsOnly, listCandidates: lastWasTab);
                            break;
                        case "prompt.historySearch":
                            savedBuffer = line;
                            searchQuery = "";
                            searchMatch = _history.Count > 0 ? _history.Count - 1 : -1;
                            break;
                        case "prompt.acceptSuggestion":
                            if (ghost != null) { buffer.Append(ghost); cursor = buffer.Length; }
                            else if (cursor < buffer.Length) cursor++;
                            break;
                        case "prompt.historyPrevious":
                        case "prompt.historyNext":
                            if (historyIndex == _history.Count) pending = line;
                            historyIndex = Math.Clamp(historyIndex + (action == "prompt.historyPrevious" ? -1 : 1), 0, _history.Count);
                            buffer.Clear().Append(historyIndex == _history.Count ? pending : _history[historyIndex]);
                            cursor = buffer.Length;
                            break;
                        case "prompt.lineStart": cursor = 0; break;
                        case "prompt.lineEnd":
                            if (cursor == buffer.Length && ghost != null) buffer.Append(ghost);
                            cursor = buffer.Length;
                            break;
                        case "prompt.wordLeft": cursor = WordLeft(line, cursor); break;
                        case "prompt.wordRight": cursor = WordRight(line, cursor); break;
                        case "prompt.deleteWordBack":
                        {
                            int from = WordLeft(line, cursor);
                            buffer.Remove(from, cursor - from);
                            cursor = from;
                            break;
                        }
                        case "prompt.deleteWordForward":
                        {
                            int to = WordRight(line, cursor);
                            buffer.Remove(cursor, to - cursor);
                            break;
                        }
                        case "prompt.killToStart": buffer.Remove(0, cursor); cursor = 0; break;
                        case "prompt.killToEnd": buffer.Length = cursor; break;
                        case "prompt.exit":
                            if (buffer.Length == 0) { Console.WriteLine(); return null; }
                            break;
                        default:
                            // Fixed keys: Enter, Esc, Ctrl+C and plain text editing.
                            switch (key.Key)
                            {
                                case ConsoleKey.Enter:
                                    Render(prompt, promptWidth, buffer, cursor, ref start, pathsOnly, null, CachedExists);
                                    Console.WriteLine();
                                    return buffer.ToString();
                                case ConsoleKey.LeftArrow when !control:
                                    if (cursor > 0) cursor = PreviousTextElement(buffer.ToString(), cursor);
                                    break;
                                case ConsoleKey.RightArrow when !control:
                                    if (cursor < buffer.Length) cursor = NextTextElement(buffer.ToString(), cursor);
                                    else if (ghost != null) { buffer.Append(ghost); cursor = buffer.Length; }
                                    break;
                                case ConsoleKey.Backspace when !control:
                                    if (cursor > 0)
                                    {
                                        int previous = PreviousTextElement(buffer.ToString(), cursor);
                                        buffer.Remove(previous, cursor - previous); cursor = previous;
                                    }
                                    break;
                                case ConsoleKey.Delete when !control:
                                    if (cursor < buffer.Length)
                                    {
                                        int next = NextTextElement(buffer.ToString(), cursor);
                                        buffer.Remove(cursor, next - cursor);
                                    }
                                    break;
                                case ConsoleKey.Escape: if (EscapeCancels) return null; buffer.Clear(); cursor = 0; break;
                                default:
                                    if (control && key.Key == ConsoleKey.C)
                                    {
                                        if (buffer.Length == 0) { Console.WriteLine(); return null; }
                                        buffer.Clear(); cursor = 0;
                                        break;
                                    }
                                    // AltGr characters arrive as Ctrl+Alt with a printable KeyChar, so only the character decides.
                                    if (!char.IsControl(key.KeyChar)) buffer.Insert(cursor++, key.KeyChar);
                                    break;
                            }
                            break;
                    }
                    lastWasTab = tab;
                }
            }
            finally { Console.TreatControlCAsInput = treatCtrlC; }
        }

        string Color(TokenKind kind) => Colorize?.Invoke(kind) ?? "";

        private static int PreviousTextElement(string text, int index)
        {
            int previous = 0;
            for (int i = 0; i < index;)
            {
                previous = i;
                i += StringInfo.GetNextTextElementLength(text.AsSpan(i));
            }
            return previous;
        }

        private static int NextTextElement(string text, int index) => index >= text.Length
            ? text.Length : index + StringInfo.GetNextTextElementLength(text.AsSpan(index));

        /// <summary>Redraws the prompt line, scrolling horizontally so the cursor stays visible.</summary>
        private void Render(string prompt, int promptWidth, StringBuilder buffer, int cursor, ref int start, bool pathsOnly,
            string? ghost, Func<string, bool> pathExists)
        {
            int width;
            try { width = Math.Max(promptWidth + 10, Console.WindowWidth - 1); } catch (IOException) { width = 120; }
            int room = width - promptWidth;
            string line = buffer.ToString();
            if (cursor < start) start = cursor;
            start = Math.Clamp(start, 0, Math.Max(0, buffer.Length));
            int startCells = TerminalFrame.VisibleSubstringLength(line, 0, start);
            int cursorCells = TerminalFrame.VisibleSubstringLength(line, 0, cursor);
            while (cursorCells - startCells > room - 1 && start < cursor)
            {
                start = NextTextElement(line, start);
                startCells = TerminalFrame.VisibleSubstringLength(line, 0, start);
            }
            int visibleLength = TerminalFrame.PrefixLength(line[start..], room);
            int shownCells = TerminalFrame.VisibleSubstringLength(line, start, visibleLength);

            var sb = new StringBuilder();
            sb.Append('\r').Append(prompt);
            bool colour = Colorize != null;
            var kinds = colour
                ? Classify(line, cursor, pathsOnly, IsCommand ?? (c => _commands.Contains(c, StringComparer.OrdinalIgnoreCase)), _commands, OptionsFor, pathExists)
                : Array.Empty<TokenKind>();
            TokenKind current = TokenKind.Plain;
            for (int i = start; i < start + visibleLength; i++)
            {
                if (colour && kinds[i] != current)
                {
                    if (current != TokenKind.Plain) sb.Append(Esc).Append("[0m");
                    current = kinds[i];
                    if (current != TokenKind.Plain) sb.Append(Color(current));
                }
                sb.Append(line[i]);
            }
            if (current != TokenKind.Plain) sb.Append(Esc).Append("[0m");
            int spare = room - shownCells - 1;
            if (ghost != null && start + visibleLength == line.Length && spare > 0)
            {
                string shown = ghost[..TerminalFrame.PrefixLength(ghost, spare)];
                string dim = Color(TokenKind.Ghost);
                sb.Append(dim.Length > 0 ? dim + shown + Esc + "[0m" : shown);
            }
            int cursorOffset = TerminalFrame.VisibleSubstringLength(line, start, cursor - start);
            sb.Append(Esc).Append("[K").Append(Esc).Append('[').Append(promptWidth + cursorOffset + 1).Append('G');
            TerminalFrame.Write(sb.ToString());
        }

        private void RenderSearch(string query, string? match)
        {
            int width;
            try { width = Math.Max(30, Console.WindowWidth - 1); } catch (IOException) { width = 120; }
            string label = match == null && query.Length > 0 ? $"(history, no match) '{query}': " : $"(history) '{query}': ";
            string text = match ?? "";
            int labelCells = TerminalFrame.VisibleLength(label);
            int room = Math.Max(0, width - labelCells);
            if (TerminalFrame.VisibleLength(text) > room) text = TerminalFrame.Clip(text, room);
            string dim = Color(TokenKind.Label);
            string shownLabel = dim.Length > 0 ? dim + label + Esc + "[0m" : label;
            TerminalFrame.Write($"\r{shownLabel}{text}{Esc}[K{Esc}[{Math.Min(width, labelCells - 2) }G");
        }

        private static string StripAnsi(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"\x1b\[[0-9;]*[A-Za-z]", "");

        // ── Completion ───────────────────────────────

        /// <summary>The word under the cursor: its start index, whether it was quoted, and its unquoted text.</summary>
        internal static (int Start, int Index, string Text) CurrentWord(string line, int cursor)
        {
            int index = 0, start = 0;
            bool inQuotes = false, inWord = false;
            for (int i = 0; i < cursor; i++)
            {
                char c = line[i];
                if (c == '"') { if (!inWord) { inWord = true; start = i; } inQuotes = !inQuotes; }
                else if (c == ' ' && !inQuotes) { if (inWord) { index++; inWord = false; } }
                else if (!inWord) { inWord = true; start = i; }
            }
            if (!inWord) start = cursor;
            return (start, index, line[start..cursor].Replace("\"", ""));
        }

        private static string ExpandHome(string text) => text.StartsWith('~') && !OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + text[1..] : text;

        internal static List<string> PathCandidates(string text)
        {
            var result = new List<string>();
            try
            {
                string expanded = ExpandHome(text);
                bool endsWithSeparator = expanded.EndsWith(Path.DirectorySeparatorChar) || expanded.EndsWith(Path.AltDirectorySeparatorChar);
                string dirPart = endsWithSeparator ? expanded : Path.GetDirectoryName(expanded) ?? "";
                string prefix = endsWithSeparator ? "" : Path.GetFileName(expanded);
                string searchDir = dirPart.Length == 0 ? Directory.GetCurrentDirectory() : Path.GetFullPath(dirPart);
                if (!Directory.Exists(searchDir)) return result;
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                string typedDir = endsWithSeparator ? text : text[..(text.Length - prefix.Length)];
                foreach (string dir in Directory.EnumerateDirectories(searchDir))
                {
                    string name = Path.GetFileName(dir);
                    if (name.StartsWith(prefix, comparison) && (prefix.StartsWith('.') || !name.StartsWith('.')))
                        result.Add(typedDir + name + Path.DirectorySeparatorChar);
                }
                foreach (string file in Directory.EnumerateFiles(searchDir))
                {
                    string name = Path.GetFileName(file);
                    if (name.StartsWith(prefix, comparison) && (prefix.StartsWith('.') || !name.StartsWith('.')))
                        result.Add(typedDir + name);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        internal static string CommonPrefix(IReadOnlyList<string> values)
        {
            if (values.Count == 0) return "";
            string first = values[0];
            int length = first.Length;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (string value in values.Skip(1))
            {
                length = Math.Min(length, value.Length);
                while (length > 0 && !string.Equals(first[..length], value[..length], comparison)) length--;
            }
            return first[..length];
        }

        /// <summary>
        /// The word Tab completes. A path may have unquoted spaces, because commands accept it that way, and a
        /// folder followed by a space still means that folder rather than a new word in the current directory.
        /// </summary>
        private static (int Start, int Index, string Text) CompletionWord(string line, int cursor, bool pathsOnly)
        {
            var word = CurrentWord(line, cursor);
            bool finished = cursor == line.Length && line.EndsWith(' ');
            var last = finished ? CurrentWord(line, line.TrimEnd(' ').Length) : word;
            bool startsWithPath = pathsOnly || (!line.Contains('"') && line.TrimStart().Split(' ')[0] is var first && HasSeparator(first));
            string typed = line[..cursor];
            if (typed.Contains('"'))
                return finished && (last.Index > 0 || pathsOnly) && IsFinishedFolder(last.Text) ? last with { Text = last.Text + Path.DirectorySeparatorChar } : word;

            var starts = Enumerable.Range(0, cursor).Where(i => typed[i] != ' ' && (i == 0 || typed[i - 1] == ' ')).Skip(startsWithPath ? 0 : 1).ToList();
            if (finished)
                foreach (int start in starts)
                    if (typed[start..].TrimEnd(' ') is var folder && IsFinishedFolder(folder))
                        return (start, 1, folder + Path.DirectorySeparatorChar);
            if (typed.EndsWith(' ') && cursor < line.Length) return word; // between two words
            foreach (int start in starts)
                if (typed[start..] is var path && path.Contains(' ') && !path.StartsWith('-') && PathCandidates(path).Count > 0)
                    return (start, 1, path);
            return word;
        }

        private static bool HasSeparator(string text) => text.Contains('/') || text.Contains(Path.DirectorySeparatorChar);

        private static bool IsFinishedFolder(string text) =>
            text.Length > 0 && !Path.EndsInDirectorySeparator(text) && Directory.Exists(ExpandHome(text));

        private void Complete(StringBuilder buffer, ref int cursor, bool pathsOnly, bool listCandidates)
        {
            string line = buffer.ToString();
            var (start, index, text) = CompletionWord(line, cursor, pathsOnly);
            bool openFolder = line.EndsWith(' ') && start < cursor && Path.EndsInDirectorySeparator(text);
            bool command = index == 0 && !pathsOnly && !HasSeparator(text);
            string commandWord = Tokenize(line) is { Count: > 0 } tokens ? tokens[0].Text : "";
            bool flag = !command && !pathsOnly && text.StartsWith('-') && OptionsFor?.Invoke(commandWord) is not null;
            var candidates = openFolder ? [text] : command
                ? _commands.Where(c => c.StartsWith(text, StringComparison.OrdinalIgnoreCase)).ToList()
                : flag
                    ? OptionsFor!(commandWord)!.Where(o => o.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                        .Distinct().OrderBy(o => o, StringComparer.Ordinal).ToList()
                    : PathCandidates(text);
            if (candidates.Count == 0) return;

            if (listCandidates && candidates.Count > 1)
            {
                Console.WriteLine();
                int width;
                try { width = Math.Max(40, Console.WindowWidth - 1); } catch (IOException) { width = 100; }
                if (flag)
                {
                    // One flag per line with what it does, taken from the command's help screen.
                    int column = Math.Min(candidates.Max(c => c.Length) + 3, width / 2);
                    foreach (string option in candidates)
                    {
                        string? help = FlagHelp?.Invoke(commandWord, option);
                        string row = "  " + option.PadRight(column) + (help ?? "");
                        Console.WriteLine(row.Length <= width ? row : row[..(width - 1)] + "…");
                    }
                    return;
                }
                int rows;
                try { rows = Math.Max(5, Console.WindowHeight - 4); } catch (IOException) { rows = 20; }
                var names = candidates.Select(c => command ? c : Path.GetFileName(c.TrimEnd(Path.DirectorySeparatorChar)) + (c.EndsWith(Path.DirectorySeparatorChar) ? Path.DirectorySeparatorChar : "")).Take(200).ToList();
                int cell = Math.Min(names.Max(n => n.Length) + 2, width);
                int perLine = Math.Max(1, width / cell);
                // Keep the list on one screen, so the command being typed stays in view.
                if (names.Count > rows * perLine) names.RemoveRange(rows * perLine, names.Count - rows * perLine);
                for (int i = 0; i < names.Count; i++)
                {
                    Console.Write(names[i].PadRight(cell));
                    if ((i + 1) % perLine == 0 || i == names.Count - 1) Console.WriteLine();
                }
                if (candidates.Count > names.Count) Console.WriteLine($"… and {candidates.Count - names.Count} more");
                return;
            }

            string completion = candidates.Count == 1 ? candidates[0] : CommonPrefix(candidates);
            if (completion.Length < text.Length) return;
            bool finished = candidates.Count == 1 && !completion.EndsWith(Path.DirectorySeparatorChar);
            string replacement = !command && !flag && completion.Contains(' ') ? "\"" + completion + (finished ? "\"" : "") : completion;
            if (finished || (command && candidates.Count == 1)) replacement += " ";
            buffer.Remove(start, cursor - start).Insert(start, replacement);
            cursor = start + replacement.Length;
        }
    }
}
