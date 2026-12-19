using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Threading;

namespace AudioQualityChecker;

/// <summary>Coalesces expensive previews while retaining the latest value in each affected area.</summary>
internal sealed class VisualPreviewScheduler
{
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, Action> _pending = new();
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private long _lastApplied = -75;
    internal VisualPreviewScheduler(Dispatcher dispatcher)
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(75) };
        _timer.Tick += (_, _) => Flush();
    }
    internal void Request(string area, Action preview)
    {
        _pending[area] = preview;
        if (_elapsed.ElapsedMilliseconds - _lastApplied >= 75) Flush();
        else if (!_timer.IsEnabled)
        {
            _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, 75 - (_elapsed.ElapsedMilliseconds - _lastApplied)));
            _timer.Start();
        }
    }
    internal void Flush()
    {
        _timer.Stop();
        if (_pending.Count == 0) return;
        var actions = new List<Action>(_pending.Values);
        _pending.Clear();
        _lastApplied = _elapsed.ElapsedMilliseconds;
        foreach (var action in actions) action();
    }
}
