using System.Diagnostics;

namespace AudioQualityChecker.Services;

public static partial class AudioAnalyzer
{
    internal static readonly AsyncLocal<bool> DetailedPhaseProfiling = new();
    internal sealed class PhaseTotals(string[] names, Action<AnalysisPhaseSample> observer) : IDisposable
    {
        private readonly long[] _ticks = new long[names.Length];
        internal static PhaseTotals? Start(params string[] names) => DetailedPhaseProfiling.Value && PhaseObserver.Value is { } observer ? new(names, observer) : null;
        internal long Timestamp() => Stopwatch.GetTimestamp();
        internal long Ticks(int slot) => _ticks[slot];
        internal void Add(int slot, long started, long exclude = 0) => _ticks[slot] += Math.Max(0, Stopwatch.GetTimestamp() - started - exclude);
        internal BlockScope Measure(int slot) => new(this, slot);
        public void Dispose()
        {
            for (int i = 0; i < names.Length; i++)
                try { observer(new(names[i], _ticks[i] * 1000d / Stopwatch.Frequency)); }
                catch { /* Diagnostics cannot fail analysis. */ }
        }
        internal readonly struct BlockScope(PhaseTotals owner, int slot) : IDisposable
        {
            private readonly long _started = Stopwatch.GetTimestamp();
            public void Dispose() => owner.Add(slot, _started);
        }
    }

    // Test-host profiling is opt-in and scoped to the caller's execution context; no telemetry.
    internal static readonly AsyncLocal<Action<AnalysisPhaseSample>?> PhaseObserver = new();
    internal readonly record struct AnalysisPhaseSample(string Phase, double Milliseconds);

    internal sealed class PhaseAttempt : IDisposable
    {
        private readonly Action<AnalysisPhaseSample> _observer;
        private readonly List<AnalysisPhaseSample> _samples = [];
        internal string Outcome { get; set; } = "skipped";

        private PhaseAttempt(Action<AnalysisPhaseSample> observer)
        {
            _observer = observer;
            PhaseObserver.Value = _samples.Add;
        }

        internal static PhaseAttempt? Start() => DetailedPhaseProfiling.Value && PhaseObserver.Value is { } observer
            ? new(observer) : null;

        public void Dispose()
        {
            PhaseObserver.Value = _observer;
            foreach (var sample in _samples)
                try { _observer(new($"sequential.{Outcome}.{sample.Phase}", sample.Milliseconds)); }
                catch { /* Diagnostics cannot affect fallback or cancellation. */ }
        }
    }

    private static AnalysisPhaseScope MeasurePhase(string phase) => new(phase, PhaseObserver.Value);

    private readonly struct AnalysisPhaseScope(string phase, Action<AnalysisPhaseSample>? observer) : IDisposable
    {
        private readonly long _started = observer == null ? 0 : Stopwatch.GetTimestamp();
        public void Dispose()
        {
            if (observer == null) return;
            try { observer(new(phase, Stopwatch.GetElapsedTime(_started).TotalMilliseconds)); }
            catch { /* Profiling must never turn a successful measurement into an analysis failure. */ }
        }
    }
}
