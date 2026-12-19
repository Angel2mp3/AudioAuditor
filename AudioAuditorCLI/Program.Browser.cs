using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.CLI
{
    partial class Program
    {
        // ═══════════════════════════════════════════
        //  Full-screen results browser
        // ═══════════════════════════════════════════

        // The alternate screen keeps the terminal's scrollback as it was; leaving restores it.
        const string AltScreenOn = "\x1b[?1049h\x1b[?25l";
        const string AltScreenOff = "\x1b[?25h\x1b[?1049l";

        static int RunBrowse(string[] args)
        {
            using var namedOptions = UseNamedOptions("browse", ref args);
            if (args.Contains("--help")) { Console.WriteLine("browse [filter] [--view name]\nBrowse current results. " + KeyBindings.Describe("browser.help") + " opens contextual help."); return 0; }
            return RunBrowseCurrent(args);
        }

        static int RunBrowseCurrent(string[] args)
        {
            if (_sessionResults == null) { Console.WriteLine("  " + NoSessionMessage); return 1; }
            if (!CanUseLiveTerminal())
            {
                Console.WriteLine("  The results browser needs an interactive terminal. Use results or search instead.");
                return 1;
            }
            Browse(string.Join(' ', args));
            return 0;
        }

        static (int Width, int Height) WindowSize()
        {
            try { return (Math.Max(20, Console.WindowWidth), Math.Max(8, Console.WindowHeight)); }
            catch (Exception e) when (e is IOException or PlatformNotSupportedException) { return (100, 30); }
        }

        /// <summary>Waits for a key, returning null instead when the window is resized so the caller can redraw.</summary>
        static ConsoleKeyInfo? ReadKeyOrResize((int Width, int Height) drawnAt)
        {
            while (true)
            {
                if (Console.KeyAvailable) return Console.ReadKey(intercept: true);
                if (WindowSize() != drawnAt) return null;
                Thread.Sleep(40);
            }
        }

        /// <summary>Everything <paramref name="print"/> writes to the console, as text with its colour codes.</summary>
        static string CaptureOutput(Action print)
        {
            var previous = Console.Out;
            using var output = new StringWriter();
            try { Console.SetOut(output); print(); }
            finally { Console.SetOut(previous); }
            return output.ToString();
        }

        /// <summary>A full frame: every line cleared to its end, the rest of the screen cleared below.</summary>
        static void DrawScreen(IEnumerable<string> lines, int width)
        {
            var frame = lines.ToArray();
            int maxRows = WindowSize().Height - 1;
            if (frame.Length > maxRows) frame = frame.Take(maxRows - 1).Append(frame[^1]).ToArray();
            var sb = new StringBuilder("\x1b[H");
            foreach (string line in frame) sb.Append(TerminalFrame.Clip(line, width)).Append("\x1b[K\r\n");
            sb.Append("\x1b[J");
            TerminalFrame.Write(sb.ToString());
        }

        static void Browse(string initialFilter) => BrowseEnhanced(initialFilter);

        /// <summary>The same details <c>open</c> prints, in a scrollable view inside the browser.</summary>
        static void ShowDetailsPager(AudioFileInfo row)
        {
            var text = CaptureOutput(() => PrintDetailedInfo(row)).Replace("\t", "    ").Split('\n')
                .Select(l => l.TrimEnd('\r')).ToList();
            while (text.Count > 0 && text[0].Trim().Length == 0) text.RemoveAt(0);
            int top = 0;
            while (true)
            {
                var size = WindowSize();
                int width = size.Width - 1;
                int pageHeight = Math.Max(1, size.Height - 3);
                top = Math.Clamp(top, 0, Math.Max(0, text.Count - pageHeight));
                var screen = new List<string> { Paint(ConsoleColor.Cyan, " " + TerminalFrame.HumanText(row.FileName)) };
                screen.AddRange(text.Skip(top).Take(pageHeight));
                while (screen.Count < pageHeight + 1) screen.Add("");
                int last = Math.Min(text.Count, top + pageHeight);
                screen.Add(Paint(ConsoleColor.DarkGray, ShortFooter(width, "pager.help", $"{top + 1}-{last}/{text.Count} · {MoveHint("pager.up", "pager.down")} scroll")));
                DrawScreen(screen, width);

                if (ReadKeyOrResize(size) is not { } key) continue;
                if (KeyBindings.Is(key, "pager.help")) { ShowContextHelp(KeyBindings.Pager, "Enter: return to results"); continue; }
                if (key.Key is ConsoleKey.Escape or ConsoleKey.Enter
                    || (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.C)) return;
                switch (KeyBindings.Resolve(key, KeyBindings.Pager))
                {
                    case "pager.up": top--; break;
                    case "pager.down": top++; break;
                    case "pager.pageUp": top -= pageHeight - 1; break;
                    case "pager.pageDown": top += pageHeight - 1; break;
                    case "pager.top": top = 0; break;
                    case "pager.bottom": top = int.MaxValue / 2; break;
                    case "pager.close": return;
                }
            }
        }
    }
}
