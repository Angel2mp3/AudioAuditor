using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace AudioQualityChecker.Services
{
    internal enum ForwardResult
    {
        /// <summary>No responsive window received the message (none found, or aborted as hung).</summary>
        NotDelivered,
        /// <summary>The send timed out while the window was busy. Windows keeps the message queued,
        /// so the window will still handle it once it is free.</summary>
        Pending,
        /// <summary>The window processed the message but predates acknowledgments (an older running
        /// version). It loads the paths itself, so sending again would open them twice.</summary>
        ProcessedWithoutAcknowledgment,
        /// <summary>The main window validated the paths and scheduled them.</summary>
        Acknowledged
    }

    /// <summary>
    /// Hands "Open With" paths from a second launch to the running instance. Delivery only counts
    /// once the running main window confirms it, so a window that is still starting up, hidden in
    /// the tray, or briefly busy is retried instead of the paths being dropped silently.
    /// </summary>
    internal static class SingleInstanceForwarding
    {
        /// <summary>WM_COPYDATA result the main window returns after it has scheduled the paths.</summary>
        internal static readonly IntPtr Acknowledged = new(0x41414B);

        /// <summary>
        /// Identifies this launch's request (sent as WM_COPYDATA's wParam, which older versions
        /// ignore). A timed-out send stays queued, so a retry can arrive twice; the window uses this
        /// to open the paths only once.
        /// </summary>
        internal static readonly IntPtr RequestId = new(Random.Shared.Next(1, int.MaxValue));

        internal static bool Deliver(string[] paths, Func<IReadOnlyList<IntPtr>> findWindows,
            Func<IntPtr, string[], ForwardResult> send, TimeSpan budget, TimeSpan retryDelay, out IntPtr deliveredTo)
        {
            deliveredTo = IntPtr.Zero;
            if (paths.Length == 0) return true;
            var watch = Stopwatch.StartNew();
            IntPtr pending = IntPtr.Zero;
            while (true)
            {
                IntPtr legacy = IntPtr.Zero;
                foreach (IntPtr window in findWindows())
                {
                    var result = send(window, paths);
                    if (result == ForwardResult.Acknowledged) { deliveredTo = window; return true; }
                    if (result == ForwardResult.ProcessedWithoutAcknowledgment && legacy == IntPtr.Zero) legacy = window;
                    if (result == ForwardResult.Pending && pending == IntPtr.Zero) pending = window;
                }
                if (legacy != IntPtr.Zero) { deliveredTo = legacy; return true; }
                if (watch.Elapsed >= budget)
                {
                    // A queued message will still be handled, so it is not reported as a failure.
                    deliveredTo = pending;
                    return pending != IntPtr.Zero;
                }
                if (retryDelay > TimeSpan.Zero) Thread.Sleep(retryDelay);
            }
        }

        /// <summary>Remembers handled request IDs so a repeated delivery is acknowledged but ignored.</summary>
        internal sealed class HandledRequests
        {
            private readonly Queue<IntPtr> _order = new();
            private readonly HashSet<IntPtr> _seen = new();

            /// <summary>True the first time an ID is seen. A zero ID (older senders) is always new.</summary>
            internal bool TryAdd(IntPtr requestId)
            {
                if (requestId == IntPtr.Zero) return true;
                if (!_seen.Add(requestId)) return false;
                _order.Enqueue(requestId);
                if (_order.Count > 32) _seen.Remove(_order.Dequeue());
                return true;
            }
        }
    }
}
