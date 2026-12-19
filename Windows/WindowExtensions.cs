using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Media;

namespace AudioQualityChecker
{
    /// <summary>
    /// Small cross-window helpers shared by every borderless window in the app.
    /// </summary>
    public static class WindowExtensions
    {
        internal static double MenuHeight(Visual target)
        {
            var point = target.PointToScreen(new Point());
            var area = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)point.X, (int)point.Y)).WorkingArea;
            var transform = PresentationSource.FromVisual(target)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            return Math.Max(80, transform.Transform(new Vector(0, area.Height)).Y - 16);
        }

        internal static void ConstrainToWorkArea(this ContextMenu menu)
        {
            if (menu.PlacementTarget is Visual target) menu.MaxHeight = MenuHeight(target);
        }

        /// <summary>
        /// Starts a title-bar drag without risking the classic WPF crash.
        ///
        /// <see cref="Window.DragMove"/> re-reads the live mouse state and throws
        /// InvalidOperationException if the left button is no longer physically down. Because a
        /// MouseDown handler runs after the event has been queued, a fast click-drag-release can
        /// land here with the button already up. Checking <c>e.ChangedButton</c> does not help —
        /// that says which button changed, not whether it is still held — and even
        /// <c>e.LeftButton</c> is a snapshot taken when the event was raised.
        ///
        /// The live check skips the common case; the catch covers the remaining race.
        /// </summary>
        public static void SafeDragMove(this Window window)
        {
            if (Mouse.LeftButton != MouseButtonState.Pressed) return;
            try { window.DragMove(); }
            catch (InvalidOperationException) { /* button released mid-call — nothing to drag */ }
        }

        /// <summary>
        /// Lets the user drag the edges and corners of a borderless window. WindowStyle="None" with
        /// AllowsTransparency has no native resize border, so this answers WM_NCHITTEST instead.
        /// Call from the constructor, before the window has a handle.
        /// </summary>
        internal static void EnableEdgeResize(this Window window, double border = 6)
        {
            const int WM_NCHITTEST = 0x0084;
            const int HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14,
                HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;

            IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
            {
                if (msg != WM_NCHITTEST) return IntPtr.Zero;
                long packed = lParam.ToInt64();
                // Both words are signed: monitors left of or above the primary have negative coordinates.
                var point = window.PointFromScreen(new Point((short)(packed & 0xFFFF), (short)((packed >> 16) & 0xFFFF)));
                bool left = point.X <= border, right = point.X >= window.ActualWidth - border;
                bool top = point.Y <= border, bottom = point.Y >= window.ActualHeight - border;
                int hit = top && left ? HTTOPLEFT
                    : top && right ? HTTOPRIGHT
                    : bottom && left ? HTBOTTOMLEFT
                    : bottom && right ? HTBOTTOMRIGHT
                    : left ? HTLEFT
                    : right ? HTRIGHT
                    : top ? HTTOP
                    : bottom ? HTBOTTOM
                    : 0;
                if (hit == 0) return IntPtr.Zero;
                handled = true;
                return new IntPtr(hit);
            }

            window.SourceInitialized += (_, _) => (PresentationSource.FromVisual(window) as System.Windows.Interop.HwndSource)?.AddHook(Hook);
        }

        /// <summary>
        /// Observes a fire-and-forget task so a failure is logged instead of vanishing.
        ///
        /// Without this, exceptions surface only via TaskScheduler.UnobservedTaskException in
        /// App.xaml.cs, which marks them observed and returns — leaving the UI stuck in whatever
        /// loading state it was in with no indication anything went wrong.
        ///
        /// Pass <paramref name="onError"/> when the caller owns visible state that must be
        /// corrected (a status label, a spinner). It is invoked on the captured context.
        /// </summary>
        public static void Observe(this Task task, string operation, Action<Exception>? onError = null)
        {
            if (task.IsCompletedSuccessfully) return;
            _ = ObserveAsync(task, operation, onError);
        }

        private static async Task ObserveAsync(Task task, string operation, Action<Exception>? onError)
        {
            try
            {
                // Resume on the UI context only when a handler needs to touch UI state.
                await task.ConfigureAwait(continueOnCapturedContext: onError != null);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Debug.WriteLine($"{operation} failed: {ex}");
                if (Services.ThemeManager.CrashLoggingEnabled) Services.LocalCrashLogger.Write(ex, operation);
                if (onError == null) return;
                try { onError(ex); }
                catch (Exception inner)
                {
                    Debug.WriteLine($"{operation} error handler failed: {inner}");
                    if (Services.ThemeManager.CrashLoggingEnabled) Services.LocalCrashLogger.Write(inner, operation + " error handler");
                }
            }
        }
    }
}
