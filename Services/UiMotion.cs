using System;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Short one-shot UI transitions: button hover fades, window/view fade-ins and the theme-switch
    /// crossfade. Everything here animates Opacity or a RenderTransform only (composited on the GPU),
    /// runs for a fraction of a second and uses FillBehavior.Stop, so no animation clock stays
    /// attached afterwards and nothing runs while the UI is idle.
    /// </summary>
    public static class UiMotion
    {
        private static readonly IEasingFunction Ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        /// <summary>
        /// True when transitions should play: the user setting is on, Reduce Motion and Battery Saver
        /// allow motion, and WPF is hardware-rendering (on software rendering / RDP every fade frame
        /// costs CPU, so transitions are skipped there).
        /// </summary>
        public static bool Active =>
            ThemeManager.SmoothTransitionsEnabled
            && AnimationPolicy.IsMotionAllowed(AnimationArea.UiTransitions)
            && RenderOptions.ProcessRenderMode != RenderMode.SoftwareOnly
            && ThemeManager.GetRenderTier() >= 2;

        /// <summary>Fades <paramref name="element"/> in, optionally from a slight scale or vertical offset.</summary>
        public static void FadeIn(UIElement? element, double fromScale = 1, double fromY = 0, int ms = 160)
        {
            if (element == null || !Active) return;

            var duration = TimeSpan.FromMilliseconds(ms);
            element.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, duration) { EasingFunction = Ease, FillBehavior = FillBehavior.Stop });

            // Only borrow RenderTransform when nobody else uses it, and hand it back afterwards.
            if ((fromScale == 1 && fromY == 0) || element.RenderTransform != Transform.Identity)
                return;

            var group = new TransformGroup();
            var scale = new ScaleTransform(1, 1);
            var shift = new TranslateTransform();
            group.Children.Add(scale);
            group.Children.Add(shift);
            element.RenderTransformOrigin = new Point(0.5, 0.5);
            element.RenderTransform = group;

            var finish = new DoubleAnimation(fromY, 0, duration) { EasingFunction = Ease, FillBehavior = FillBehavior.Stop };
            finish.Completed += (_, _) =>
            {
                if (element.RenderTransform == group)
                    element.RenderTransform = Transform.Identity;
            };
            if (fromScale != 1)
            {
                var s = new DoubleAnimation(fromScale, 1, duration) { EasingFunction = Ease, FillBehavior = FillBehavior.Stop };
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, s);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, s);
            }
            shift.BeginAnimation(TranslateTransform.YProperty, finish);
        }

        /// <summary>Class handler for Window.Loaded: every window and dialog fades in on open and out on close.</summary>
        public static void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            if (sender is not Window window || window is GhostWindow || !ReferenceEquals(e.OriginalSource, window)) return;
            FadeIn(window.Content as UIElement, fromY: 6);
            window.Closing -= Window_Closing;
            window.Closing += Window_Closing;
        }

        // ── Window close fade ──────────────────────────────────────────────
        //
        // Closing is never cancelled and re-issued: several windows confirm unsaved edits in their
        // Closing handlers, and a second Close() would ask twice. Instead a borderless snapshot of the
        // window is placed directly beneath it, the real window closes exactly as before, and the
        // snapshot fades out. If something cancels the close, the snapshot is discarded unseen.

        private static void Window_Closing(object? sender, CancelEventArgs e)
        {
            if (sender is not Window window || e.Cancel || !Active) return;
            var app = Application.Current;
            // Layered windows only: DWM already animates ordinary ones, and the main window's close ends the app.
            if (app == null || app.Dispatcher.HasShutdownStarted || ReferenceEquals(window, app.MainWindow)
                || !window.AllowsTransparency || !window.IsVisible || window.WindowState != WindowState.Normal)
                return;
            if (window.Content is not FrameworkElement root || root.ActualWidth < 1 || root.ActualHeight < 1) return;

            GhostWindow? ghost = null;
            try
            {
                var image = Snapshot(root);
                Point origin = root.TranslatePoint(new Point(0, 0), window);
                ghost = new GhostWindow(image, root.ActualWidth, root.ActualHeight)
                {
                    Left = window.Left + origin.X,
                    Top = window.Top + origin.Y,
                    Topmost = window.Topmost,
                };
                if (window.Owner is { IsVisible: true } owner) ghost.Owner = owner;
                ghost.Show();

                IntPtr ghostHandle = new WindowInteropHelper(ghost).Handle;
                IntPtr handle = new WindowInteropHelper(window).Handle;
                SetWindowPos(ghostHandle, handle, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
                // Let the snapshot reach the screen before the real window goes, so nothing blinks.
                ghost.Dispatcher.Invoke(DispatcherPriority.Render, new Action(() => { }));

                bool closed = false;
                EventHandler? onClosed = null;
                onClosed = (_, _) =>
                {
                    window.Closed -= onClosed;
                    closed = true;
                    if (!ghost.IsVisible) return;
                    _closeFade = ghost;
                    ghost.Closed += (_, _) => { if (ReferenceEquals(_closeFade, ghost)) _closeFade = null; };
                    var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(150))
                    { EasingFunction = Ease, FillBehavior = FillBehavior.HoldEnd };
                    fade.Completed += (_, _) => ghost.Close();
                    ghost.BeginAnimation(UIElement.OpacityProperty, fade);
                };
                window.Closed += onClosed;

                // A later Closing handler (or a "discard changes?" answer) may keep the window open.
                window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (closed) return;
                    window.Closed -= onClosed;
                    ghost.Close();
                }));
            }
            catch
            {
                // No snapshot: the window simply closes without the fade.
                ghost?.Close();
            }
        }

        private static GhostWindow? _closeFade;

        /// <summary>
        /// Runs <paramref name="action"/> once the window that just closed has faded out, or right away
        /// when no fade is playing. Work that holds the UI thread for several frames belongs here,
        /// because the fade is drawn by that same thread.
        /// </summary>
        public static void AfterCloseFade(Action action)
        {
            if (_closeFade is { IsVisible: true } ghost)
                ghost.Closed += (_, _) => action();
            else
                action();
        }

        private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoActivate = 0x0010;

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        private sealed class GhostWindow : Window
        {
            public GhostWindow(ImageSource image, double width, double height)
            {
                WindowStyle = WindowStyle.None;
                AllowsTransparency = true;
                Background = Brushes.Transparent;
                ResizeMode = ResizeMode.NoResize;
                ShowInTaskbar = false;
                ShowActivated = false;
                Focusable = false;
                IsHitTestVisible = false;
                WindowStartupLocation = WindowStartupLocation.Manual;
                Width = width;
                Height = height;
                Content = new Image { Source = image, Stretch = Stretch.Fill };
            }
        }

        // ── View crossfade ─────────────────────────────────────────────────

        /// <summary>
        /// Runs <paramref name="apply"/> (a view swap) behind a snapshot of <paramref name="window"/>,
        /// then fades the snapshot out, so the old view dissolves into the new one.
        /// </summary>
        public static void Crossfade(Window window, Action apply, int ms = 200)
            => Crossfade(new[] { window }, apply, ms);

        // ── Button hover fade ──────────────────────────────────────────────

        /// <summary>
        /// Set on a Button (normally from its Style). Fades the template part named "hover" in and out
        /// with the pointer. Templates without that part are left alone.
        /// </summary>
        public static readonly DependencyProperty HoverFadeProperty =
            DependencyProperty.RegisterAttached("HoverFade", typeof(bool), typeof(UiMotion),
                new PropertyMetadata(false, OnHoverFadeChanged));

        public static bool GetHoverFade(DependencyObject d) => (bool)d.GetValue(HoverFadeProperty);
        public static void SetHoverFade(DependencyObject d, bool value) => d.SetValue(HoverFadeProperty, value);

        private static void OnHoverFadeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not Control control) return;
            // Handlers live on the control itself, so they share its lifetime: nothing to unhook.
            control.MouseEnter -= Hover_Changed;
            control.MouseLeave -= Hover_Changed;
            control.IsEnabledChanged -= Enabled_Changed;
            if (e.NewValue is true)
            {
                control.MouseEnter += Hover_Changed;
                control.MouseLeave += Hover_Changed;
                control.IsEnabledChanged += Enabled_Changed;
            }
        }

        private static void Hover_Changed(object sender, MouseEventArgs e) => UpdateHover((Control)sender);
        private static void Enabled_Changed(object sender, DependencyPropertyChangedEventArgs e) => UpdateHover((Control)sender);

        private static void UpdateHover(Control control)
        {
            if (control.Template?.FindName("hover", control) is not UIElement layer) return;
            double target = control.IsMouseOver && control.IsEnabled ? 1 : 0;

            if (!Active)
            {
                layer.BeginAnimation(UIElement.OpacityProperty, null);
                layer.Opacity = target;
                return;
            }

            // The base value is set first so the element rests at the target once the
            // FillBehavior.Stop animation ends; the animation starts from the current visual value.
            double from = layer.Opacity;
            layer.BeginAnimation(UIElement.OpacityProperty, null);
            layer.Opacity = target;
            layer.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(from, target, TimeSpan.FromMilliseconds(target > 0 ? 120 : 160))
                { EasingFunction = Ease, FillBehavior = FillBehavior.Stop });
        }

        // ── Theme crossfade ────────────────────────────────────────────────

        /// <summary>
        /// Runs <paramref name="apply"/> (a theme change) behind a snapshot of every visible window,
        /// then fades the snapshot out, so the old look dissolves into the new one.
        /// </summary>
        public static void CrossfadeThemeChange(Action apply)
        {
            if (!Active || Application.Current == null) { apply(); return; }
            Crossfade(Application.Current.Windows.Cast<Window>().Where(w => w is not GhostWindow).ToList(), apply, 220);
        }

        private static void Crossfade(IEnumerable<Window> windows, Action apply, int ms)
        {
            if (!Active)
            {
                apply();
                return;
            }

            var overlays = new List<(AdornerLayer Layer, SnapshotAdorner Adorner)>();
            foreach (Window window in windows)
            {
                try
                {
                    if (!window.IsVisible || window.WindowState == WindowState.Minimized) continue;
                    if (window.Content is not FrameworkElement root || root.ActualWidth < 1 || root.ActualHeight < 1) continue;
                    var layer = AdornerLayer.GetAdornerLayer(root);
                    if (layer == null) continue;
                    var adorner = new SnapshotAdorner(root, Snapshot(root));
                    layer.Add(adorner);
                    overlays.Add((layer, adorner));
                }
                catch
                {
                    // A window that cannot be snapshotted simply switches without the fade.
                }
            }

            apply();

            foreach (var (layer, adorner) in overlays)
            {
                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(ms))
                { EasingFunction = Ease, FillBehavior = FillBehavior.HoldEnd };
                fade.Completed += (_, _) => layer.Remove(adorner);
                adorner.BeginAnimation(UIElement.OpacityProperty, fade);
            }
        }

        /// <summary>Renders <paramref name="root"/> at device resolution into a frozen bitmap.</summary>
        private static BitmapSource Snapshot(FrameworkElement root)
        {
            var dpi = VisualTreeHelper.GetDpi(root);
            var bitmap = new RenderTargetBitmap(
                (int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX),
                (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            // Drawn through a VisualBrush so any offset of the root inside the window doesn't shift the snapshot.
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
                dc.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }

        private sealed class SnapshotAdorner : Adorner
        {
            private readonly ImageSource _image;

            public SnapshotAdorner(UIElement adorned, ImageSource image) : base(adorned)
            {
                _image = image;
                IsHitTestVisible = false;
            }

            protected override void OnRender(DrawingContext dc) =>
                dc.DrawImage(_image, new Rect(AdornedElement.RenderSize));
        }
    }
}
