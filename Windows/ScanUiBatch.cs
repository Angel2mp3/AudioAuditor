using System;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace AudioQualityChecker;

internal static class ScanUiBatch
{
    // Only the dispatcher consumes this queue. Peek retains a row if publication fails.
    internal static int Drain<T>(ConcurrentQueue<T> queue, Action<T> publish, Action<T>? afterDequeue = null)
    {
        var watch = Stopwatch.StartNew();
        int count = 0;
        while (count < 100 && (count == 0 || watch.Elapsed.TotalMilliseconds < 8) && queue.TryPeek(out var row))
        {
            publish(row);
            queue.TryDequeue(out _);
            afterDequeue?.Invoke(row);
            count++;
        }
        return count;
    }
}
