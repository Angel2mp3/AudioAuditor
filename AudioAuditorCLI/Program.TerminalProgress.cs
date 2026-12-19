namespace AudioQualityChecker.CLI;

partial class Program
{
    /// <summary>OSC 9;4 states (ConEmu; Windows Terminal 1.6+ shows them on the tab and the taskbar).</summary>
    internal enum TerminalProgressState { Hidden = 0, Normal = 1, Error = 2, Indeterminate = 3, Warning = 4 }

    static string TerminalProgressSequence(TerminalProgressState state, int percent) =>
        $"\x1b]9;4;{(int)state};{Math.Clamp(percent, 0, 100)}\x07";

    /// <summary>
    /// Only terminals known to understand OSC 9;4. Others are left alone: a terminal that does not
    /// parse the sequence can print it as text in the middle of the progress line.
    /// </summary>
    static bool TerminalSupportsProgress(Func<string, string?> env) =>
        env("WT_SESSION") != null
        || env("ConEmuPID") != null
        || env("TERM_PROGRAM") is "WezTerm" or "ghostty";

    /// <summary>Writes a state only when it changes, and clears it on dispose so an aborted scan never leaves the ring up.</summary>
    sealed class TerminalProgress : IDisposable
    {
        private readonly bool _enabled;
        private TerminalProgressState _state = TerminalProgressState.Hidden;
        private int _percent = -1;

        public TerminalProgress(bool enabled) => _enabled = enabled;

        public void Report(TerminalProgressState state, int percent)
        {
            if (!_enabled) return;
            lock (this)
            {
                if (state == _state && percent == _percent) return;
                _state = state;
                _percent = percent;
                try { Console.Out.Write(TerminalProgressSequence(state, percent)); Console.Out.Flush(); }
                catch (IOException) { }
            }
        }

        public void Dispose() => Report(TerminalProgressState.Hidden, 0);
    }
}
