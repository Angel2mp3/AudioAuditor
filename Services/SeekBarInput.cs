using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace AudioQualityChecker.Services;

internal static class SeekBarInput
{
    internal static bool TryKeyboardPosition(Key key, double current, double duration, out double seconds)
    {
        seconds = current;
        if (!double.IsFinite(duration) || duration <= 0) return false;
        double? requested = key switch
        {
            Key.Left or Key.Down => current - 5,
            Key.Right or Key.Up => current + 5,
            Key.PageDown => current - 30,
            Key.PageUp => current + 30,
            Key.Home => 0,
            Key.End => duration,
            _ => null
        };
        if (requested == null) return false;
        seconds = Math.Clamp(requested.Value, 0, duration);
        return true;
    }

    internal static double PositionSeconds(Slider slider, MouseEventArgs input, double duration)
    {
        var track = slider.Template.FindName("PART_Track", slider) as Track;
        double thumbWidth = track?.Thumb?.ActualWidth ?? 0;
        double width = track?.ActualWidth ?? slider.ActualWidth;
        double x = input.GetPosition(track ?? (IInputElement)slider).X;
        // Track.ValueFromPoint uses cached value/geometry that can lag a range or position change.
        double fraction = (x - thumbWidth / 2) / Math.Max(1, width - thumbWidth);
        if (slider.IsDirectionReversed != (slider.FlowDirection == FlowDirection.RightToLeft)) fraction = 1 - fraction;
        return double.IsFinite(fraction) ? Math.Clamp(fraction, 0, 1) * duration : 0;
    }
}
