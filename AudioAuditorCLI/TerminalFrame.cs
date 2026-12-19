using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace AudioQualityChecker.CLI
{
    /// <summary>
    /// Writes a whole redraw at once. Inside synchronized-output markers (DEC mode 2026) a
    /// terminal that supports them — Windows Terminal, WezTerm, ghostty, kitty, iTerm2 — shows the
    /// finished frame instead of painting it line by line; terminals that do not know the mode
    /// ignore the markers. One write per frame also keeps a redraw from interleaving with other output.
    /// </summary>
    internal static class TerminalFrame
    {
        internal const string BeginSync = "\x1b[?2026h";
        internal const string EndSync = "\x1b[?2026l";

        internal static void Write(string frame)
        {
            try
            {
                Console.Out.Write(BeginSync + frame + EndSync);
                Console.Out.Flush();
            }
            catch (System.IO.IOException) { }
        }

        internal static string HumanText(string? text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (!text.Any(IsUnsafe)) return text;
            var clean = new StringBuilder(text.Length);
            foreach (char c in text.ReplaceLineEndings(" "))
                clean.Append(IsUnsafe(c) ? ' ' : c);
            return clean.ToString();
        }

        // Control characters can drive the terminal; bidirectional overrides and isolates can make
        // a name display as something it is not. Zero-width joiners stay, so emoji sequences and
        // scripts that need them are not damaged.
        static bool IsUnsafe(char c) => char.IsControl(c)
            || c is '\u2028' or '\u2029' or '\u061C' or '\u200E' or '\u200F'
            || c is >= '\u202A' and <= '\u202E'
            || c is >= '\u2066' and <= '\u2069';

        /// <summary>Display cells, excluding trusted ANSI escape sequences.</summary>
        internal static int VisibleLength(string text)
        {
            int length = 0;
            for (int i = 0; i < text.Length;)
            {
                length += Next(text, i, out int size);
                i += size;
            }
            return length;
        }

        internal static string Pad(string text, int width, bool right = false)
        {
            var spaces = new string(' ', Math.Max(0, width - VisibleLength(text)));
            return right ? spaces + text : text + spaces;
        }

        internal static int VisibleSubstringLength(string text, int start, int length)
        {
            int cells = 0;
            for (int i = start, end = start + length; i < end;)
            {
                cells += Next(text, i, out int size);
                i += size;
            }
            return cells;
        }

        /// <summary>
        /// Word-wraps one line to <paramref name="width"/> cells. Continuation lines line up under
        /// the value column ("Label:   value", "  command   description") or a bullet's text,
        /// so the terminal never breaks a word or loses the layout.
        /// </summary>
        internal static List<string> WrapHanging(string line, int width)
        {
            var lines = new List<string>();
            if (width < 20 || VisibleLength(line) <= width) { lines.Add(line); return lines; }
            int indent = line.Length - line.TrimStart(' ').Length;
            var column = System.Text.RegularExpressions.Regex.Match(line, @"^ *\S.*?\S? {2,}(?=\S)");
            var bullet = System.Text.RegularExpressions.Regex.Match(line, @"^ *[•\-*] (?=\S)");
            if (column.Success && column.Length <= width / 2) indent = column.Length;
            else if (bullet.Success) indent = bullet.Length;
            if (indent > width / 2) indent = 0;
            string pad = new(' ', indent), rest = line;
            while (VisibleLength(rest) > width)
            {
                int fit = PrefixLength(rest, width);
                int floor = lines.Count == 0 ? indent : pad.Length;
                int end = rest.LastIndexOf(' ', Math.Min(fit, rest.Length - 1));
                if (end <= floor) end = fit; // one word wider than the line: split it
                lines.Add(rest[..end].TrimEnd());
                rest = pad + rest[end..].TrimStart(' ');
            }
            lines.Add(rest);
            return lines;
        }

        internal static int PrefixLength(string text, int width)
        {
            if (width <= 0) return 0;
            int index = 0, cells = 0;
            while (index < text.Length)
            {
                int next = Next(text, index, out int size);
                if (cells + next > width) break;
                cells += next;
                index += size;
            }
            return index;
        }

        static int Next(string text, int index, out int size)
        {
            if (text[index] == '\x1b')
            {
                size = SkipEscape(text, index) - index + 1;
                return 0;
            }
            var tail = text.AsSpan(index);
            size = StringInfo.GetNextTextElementLength(tail);
            int width = 0;
            bool emojiPresentation = false;
            foreach (Rune rune in tail[..size].EnumerateRunes())
            {
                int value = rune.Value;
                if (value is 0xfe0f or 0x20e3) emojiPresentation = true;
                if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                    or UnicodeCategory.EnclosingMark or UnicodeCategory.Format or UnicodeCategory.Control)
                    continue;
                width = Math.Max(width, IsWide(value) ? 2 : 1);
            }
            return width > 0 && emojiPresentation ? 2 : width;
        }

        // Terminal convention for wide CJK and common emoji. Ambiguous-width characters use one cell.
        static bool IsWide(int value) => value is
            >= 0x1100 and <= 0x115f or 0x2329 or 0x232a or
            >= 0x2e80 and <= 0x303e or >= 0x3041 and <= 0xa4cf or
            >= 0xac00 and <= 0xd7a3 or >= 0xf900 and <= 0xfaff or
            >= 0xfe10 and <= 0xfe19 or >= 0xfe30 and <= 0xfe6f or
            >= 0xff01 and <= 0xff60 or >= 0xffe0 and <= 0xffe6 or
            >= 0x16fe0 and <= 0x18dff or >= 0x1aff0 and <= 0x1b2ff or
            >= 0x1f1e6 and <= 0x1f202 or >= 0x1f210 and <= 0x1f251 or
            >= 0x1f300 and <= 0x1faff or >= 0x20000 and <= 0x3fffd or
            0x231a or 0x231b or >= 0x23e9 and <= 0x23ec or 0x23f0 or 0x23f3 or
            0x25fd or 0x25fe or 0x2614 or 0x2615 or >= 0x2648 and <= 0x2653 or
            0x267f or 0x2693 or 0x26a1 or 0x26aa or 0x26ab or 0x26bd or 0x26be or
            0x26c4 or 0x26c5 or 0x26ce or 0x26d4 or 0x26ea or 0x26f2 or 0x26f3 or
            0x26f5 or 0x26fa or 0x26fd or 0x2705 or 0x270a or 0x270b or 0x2728 or
            0x274c or 0x274e or >= 0x2753 and <= 0x2755 or 0x2757 or
            >= 0x2795 and <= 0x2797 or 0x27b0 or 0x27bf or 0x2b1b or 0x2b1c or 0x2b50 or 0x2b55;

        /// <summary>Index of the last character of the escape sequence that starts at <paramref name="start"/>.</summary>
        static int SkipEscape(string text, int start)
        {
            int i = start + 1;
            if (i >= text.Length) return start;
            if (text[i] == '[')
            {
                // CSI: parameters, then one final byte in @..~
                for (i++; i < text.Length; i++)
                    if (text[i] is >= '@' and <= '~') return i;
                return text.Length - 1;
            }
            if (text[i] == ']')
            {
                // OSC: ends at BEL or ESC \
                for (i++; i < text.Length; i++)
                {
                    if (text[i] == '\a') return i;
                    if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '\\') return i + 1;
                }
                return text.Length - 1;
            }
            return i; // two-character escape such as ESC 7
        }

        /// <summary>
        /// Cuts <paramref name="text"/> to <paramref name="width"/> visible characters, keeping its
        /// colour codes and ending with a reset so a cut never leaks colour into the next line.
        /// </summary>
        internal static string Clip(string text, int width)
        {
            if (width <= 0) return "";
            if (VisibleLength(text) <= width) return text;
            var sb = new StringBuilder(text.Length);
            int visible = 0;
            bool styled = false;
            for (int i = 0; i < text.Length;)
            {
                int cells = Next(text, i, out int size);
                if (visible + cells > width - 1) break;
                styled |= text[i] == '\x1b';
                sb.Append(text, i, size);
                visible += cells;
                i += size;
            }
            sb.Append(Program.AsciiSymbols ? '.' : '…');
            if (styled) sb.Append("\x1b[0m");
            return sb.ToString();
        }

        /// <summary>Screen rows the lines take at <paramref name="width"/> columns (a line longer than the window wraps).</summary>
        internal static int RowsOccupied(IReadOnlyList<string> lines, int width)
        {
            if (width <= 0) return lines.Count;
            int rows = 0;
            foreach (string line in lines)
            {
                rows++;
                int used = 0;
                for (int i = 0; i < line.Length;)
                {
                    int cells = Math.Min(width, Next(line, i, out int size));
                    i += size;
                    if (cells > 0 && used + cells > width) { rows++; used = 0; }
                    used += cells;
                }
            }
            return rows;
        }

        /// <summary>Moves from the end of a frame that took <paramref name="rows"/> rows back to its first column and clears it.</summary>
        internal static string EraseUp(int rows) =>
            rows <= 0 ? "" : rows == 1 ? "\r\x1b[J" : $"\r\x1b[{rows - 1}A\x1b[J";
    }
}
