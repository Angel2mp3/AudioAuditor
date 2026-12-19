using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace AudioQualityChecker;

internal static class WindowWorkArea
{
    internal static Rect ToLogical(Rect pixels, double scaleX, double scaleY) =>
        new(pixels.X / scaleX, pixels.Y / scaleY, pixels.Width / scaleX, pixels.Height / scaleY);

    internal static Rect For(Visual target)
    {
        var window = Window.GetWindow(target) ?? target as Window;
        var handle = window == null ? IntPtr.Zero : new WindowInteropHelper(window).Handle;
        var screen = System.Windows.Forms.Screen.FromHandle(handle);
        var area = screen.WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(target);
        return ToLogical(new Rect(area.X, area.Y, area.Width, area.Height), dpi.DpiScaleX, dpi.DpiScaleY);
    }

    internal static Rect Fit(Rect desired, Rect work, double margin)
    {
        double insetX = Math.Min(margin, Math.Max(0, (work.Width - 1) / 2));
        double insetY = Math.Min(margin, Math.Max(0, (work.Height - 1) / 2));
        work.Inflate(-insetX, -insetY);
        double width = Math.Min(desired.Width, work.Width), height = Math.Min(desired.Height, work.Height);
        // Right - width can land a rounding step below Left (141.5999… vs 141.6), and Math.Clamp
        // throws when min > max.
        return new Rect(Math.Clamp(desired.X, work.Left, Math.Max(work.Left, work.Right - width)),
            Math.Clamp(desired.Y, work.Top, Math.Max(work.Top, work.Bottom - height)), width, height);
    }

    // Capture design limits before legacy primary-monitor caps run in the constructor.
    internal static void Attach(Window window, double margin = 12, bool minimumOnly = false)
    {
        var minimum = new Size(window.MinWidth, window.MinHeight);
        var maximum = new Size(window.MaxWidth, window.MaxHeight);
        double preferredWidth = window.Width, preferredHeight = window.Height;
        bool ready = false, applying = false, fittedOpening = false;
        Rect? lastArea = null;

        void Apply(bool opening)
        {
            if (applying || window.WindowState == WindowState.Minimized) return;
            applying = true;
            try
            {
                var area = For(opening && window.Owner != null ? window.Owner : window);
                lastArea = area;
                var available = Fit(area, area, margin).Size;
                // Clear old minima first so a smaller monitor never conflicts with a new maximum.
                window.MinWidth = 0; window.MinHeight = 0;
                if (!minimumOnly)
                {
                    window.MaxWidth = Math.Min(maximum.Width, available.Width);
                    window.MaxHeight = Math.Min(maximum.Height, available.Height);
                }
                window.MinWidth = Math.Min(minimum.Width, Math.Min(window.MaxWidth, available.Width));
                window.MinHeight = Math.Min(minimum.Height, Math.Min(window.MaxHeight, available.Height));
                if (minimumOnly && !fittedOpening && window.WindowState == WindowState.Normal)
                {
                    if (!double.IsNaN(window.Width)) window.Width = Math.Min(window.Width, available.Width);
                    if (!double.IsNaN(window.Height)) window.Height = Math.Min(window.Height, available.Height);
                    if (ready)
                    {
                        var bounds = Fit(new Rect(window.Left, window.Top, window.ActualWidth, window.ActualHeight), area, margin);
                        window.Left = bounds.Left;
                        window.Top = bounds.Top;
                        fittedOpening = true;
                    }
                }
                if (minimumOnly) return;

                double width = opening && !double.IsNaN(preferredWidth) ? preferredWidth : window.Width;
                double height = opening && !double.IsNaN(preferredHeight) ? preferredHeight : window.Height;
                if (!double.IsNaN(width)) window.Width = Math.Clamp(width, window.MinWidth, window.MaxWidth);
                if (!double.IsNaN(height)) window.Height = Math.Clamp(height, window.MinHeight, window.MaxHeight);
                if (!ready || window.WindowState != WindowState.Normal) return;
                var fitted = Fit(new Rect(window.Left, window.Top, window.ActualWidth, window.ActualHeight), area, margin);
                window.Left = fitted.Left; window.Top = fitted.Top;
            }
            finally { applying = false; }
        }

        window.SourceInitialized += (_, _) => Apply(opening: true);
        window.ContentRendered += (_, _) => { ready = true; Apply(opening: false); };
        window.LocationChanged += (_, _) =>
        {
            if (ready && !applying && lastArea != For(window)) Apply(opening: false);
        };
        window.DpiChanged += (_, _) => window.Dispatcher.InvokeAsync(() => Apply(opening: false), DispatcherPriority.Loaded);
    }
}
