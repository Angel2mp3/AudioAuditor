using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AudioQualityChecker.CLI
{
    internal enum StatusRole { Plain, Accent, Ok, Warn, Bad, Dim, Info }

    /// <summary>A snapshot of a running scan, taken once per redraw.</summary>
    internal sealed record ScanStatusState(
        int Completed, int Total, string Spinner, string Word, string Eta, double FilesPerSecond,
        string Suffix, bool Paused, bool Stopping,
        int Real, int Fake, int Unknown, int Corrupt, int Optimized, int Ai, int Clipping, int Failed,
        IReadOnlyList<(string Name, double Seconds)> InFlight);

    /// <summary>
    /// The status block pinned under a scan's output: progress, live verdict counts, and the files
    /// being analysed right now. Pure text in, text out; <c>paint</c> adds colour, so the layout is
    /// measured on plain text and every line stays narrower than the window and never wraps.
    /// </summary>
    internal static class ScanStatusView
    {
        internal const string Partials = "▏▎▍▌▋▊▉";
        internal const int MaxWorkerRows = 6;
        internal const double SlowFileSeconds = 30;

        /// <summary>A bar <paramref name="cells"/> wide, filled in eighths of a cell.</summary>
        internal static (string Filled, string Track) Bar(double fraction, int cells)
        {
            if (cells <= 0) return ("", "");
            fraction = double.IsNaN(fraction) ? 0 : Math.Clamp(fraction, 0, 1);
            int eighths = (int)Math.Round(fraction * cells * 8);
            int full = eighths / 8, part = eighths % 8;
            var filled = new StringBuilder(new string('█', full));
            if (part > 0) filled.Append(Partials[part - 1]);
            int used = full + (part > 0 ? 1 : 0);
            return (filled.ToString(), new string('░', cells - used));
        }

        static int BarCells(int width) => width >= 90 ? 24 : width >= 64 ? 14 : width >= 50 ? 8 : 0;

        internal static string Rate(double filesPerSecond) =>
            filesPerSecond <= 0 ? ""
            : filesPerSecond >= 1 ? $"{filesPerSecond:0.0} files/s"
            : $"{1 / filesPerSecond:0.0} s/file";

        internal static string Elapsed(double seconds) =>
            seconds < 60 ? $"{(int)seconds}s" : $"{(int)seconds / 60}m {(int)seconds % 60:D2}s";

        /// <summary>
        /// Renders the block for a window <paramref name="width"/> columns wide and
        /// <paramref name="height"/> rows tall. It shrinks to the progress line alone when the window
        /// is too small to show more and still leave room for the scan's own output.
        /// </summary>
        internal static List<string> Render(ScanStatusState s, int width, int height, Func<StatusRole, string, string> paint)
        {
            int room = Math.Max(10, width - 1);
            int maxRows = Math.Max(1, height - 3);
            var lines = new List<string>();

            // Progress
            int pct = s.Total > 0 ? (int)((long)s.Completed * 100 / s.Total) : 0;
            var progress = new List<(StatusRole, string)>
            {
                (StatusRole.Plain, "  "),
                (s.Stopping ? StatusRole.Bad : s.Paused ? StatusRole.Warn : StatusRole.Accent, Program.Symbols(s.Spinner)),
                (StatusRole.Plain, " "),
            };
            int cells = BarCells(room);
            if (cells > 0)
            {
                var (filled, track) = Bar(s.Total > 0 ? (double)s.Completed / s.Total : 0, cells);
                progress.Add((s.Stopping ? StatusRole.Bad : s.Paused ? StatusRole.Warn : StatusRole.Accent, Program.Symbols(filled)));
                progress.Add((StatusRole.Dim, Program.Symbols(track)));
                progress.Add((StatusRole.Plain, " "));
            }
            progress.Add((StatusRole.Plain, $"{s.Completed:N0}/{s.Total:N0}"));
            progress.Add((StatusRole.Dim, $" {pct}%"));
            string rate = Rate(s.FilesPerSecond);
            if (rate.Length > 0 && !s.Paused && !s.Stopping) progress.Add((StatusRole.Dim, "  " + rate));
            if (s.Eta.Length > 0) progress.Add((StatusRole.Dim, s.Eta));
            if (s.Word.Length > 0) progress.Add((StatusRole.Info, Program.Symbols($"  {s.Word}…")));
            if (s.Suffix.Length > 0) progress.Add((s.Stopping ? StatusRole.Bad : StatusRole.Warn, s.Suffix));
            lines.Add(Compose(progress, room, paint));
            if (maxRows < 2 || room < 40) return lines;

            // Verdicts so far
            var counts = new List<(StatusRole, string)>
            {
                (StatusRole.Plain, "  "),
                (StatusRole.Ok, Program.Symbols($"✓ {s.Real:N0} real")),
                (StatusRole.Dim, Program.Symbols(" · ")),
                (s.Fake > 0 ? StatusRole.Bad : StatusRole.Dim, Program.Symbols($"✗ {s.Fake:N0} fake")),
            };
            void Add(int n, StatusRole role, string text)
            {
                if (n <= 0) return;
                counts.Add((StatusRole.Dim, Program.Symbols(" · ")));
                counts.Add((role, text));
            }
            // Most important first, so a narrow window cuts the least useful counts.
            Add(s.Failed, StatusRole.Bad, Program.Symbols($"✕ {s.Failed:N0} failed"));
            Add(s.Corrupt, StatusRole.Bad, Program.Symbols($"⚠ {s.Corrupt:N0} corrupt"));
            Add(s.Unknown, StatusRole.Warn, $"? {s.Unknown:N0} unknown");
            Add(s.Ai, StatusRole.Warn, $"AI {s.Ai:N0}");
            Add(s.Clipping, StatusRole.Warn, $"clipping {s.Clipping:N0}");
            Add(s.Optimized, StatusRole.Info, $"{s.Optimized:N0} optimized");
            lines.Add(Compose(counts, room, paint));

            // Files in progress, longest-running first: a stuck file rises to the top.
            int available = Math.Min(MaxWorkerRows, maxRows - 2);
            if (available <= 0 || s.InFlight.Count == 0) return lines;
            var running = s.InFlight.OrderByDescending(f => f.Seconds).ToList();
            int shown = running.Count <= available ? running.Count : Math.Max(0, available - 1);
            foreach (var (name, seconds) in running.Take(shown))
            {
                string time = Elapsed(seconds);
                int nameRoom = Math.Max(4, room - 4 - 2 - time.Length);
                string shownName = TerminalFrame.Clip(TerminalFrame.HumanText(name), nameRoom);
                lines.Add(Compose(new List<(StatusRole, string)>
                {
                    (StatusRole.Dim, Program.Symbols("  ↳ ")),
                    (StatusRole.Plain, shownName),
                    (seconds >= SlowFileSeconds ? StatusRole.Warn : StatusRole.Dim, "  " + time),
                }, room, paint));
            }
            if (shown < running.Count)
                lines.Add(Compose(new List<(StatusRole, string)> { (StatusRole.Dim, Program.Symbols($"  … {running.Count - shown:N0} more in progress")) }, room, paint));
            return lines;
        }

        /// <summary>Joins coloured segments, cutting the plain text at <paramref name="room"/> characters.</summary>
        internal static string Compose(List<(StatusRole Role, string Text)> segments, int room, Func<StatusRole, string, string> paint)
        {
            var sb = new StringBuilder();
            int used = 0;
            foreach (var (role, text) in segments)
            {
                if (text.Length == 0) continue;
                int cells = TerminalFrame.VisibleLength(text);
                if (used + cells > room)
                {
                    int remaining = room - used;
                    if (remaining > 0) sb.Append(paint(role, TerminalFrame.Clip(text, remaining)));
                    break;
                }
                sb.Append(paint(role, text));
                used += cells;
            }
            return sb.ToString();
        }
    }
}
