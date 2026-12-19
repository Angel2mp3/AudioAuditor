using System;

namespace AudioQualityChecker.Services
{
    /// <summary>Now Playing element sizes, in device-independent pixels (fonts in points of the same unit).</summary>
    public readonly record struct NpAutoSizes(int Cover, int Title, int SubText, int Lyrics);

    /// <summary>
    /// Sizes for the Now Playing elements the user has left on automatic. They follow the window's
    /// height along one straight line through the two looks the fixed defaults were tuned for: the
    /// default 1360x700 window and a maximized 1080-unit-tall one. Values the user set with the
    /// layout sliders never pass through here.
    /// </summary>
    public static class NpAutoLayout
    {
        private const double SmallHeight = 700, LargeHeight = 1080;
        private static readonly NpAutoSizes Small = new(300, 24, 10, 18);
        private static readonly NpAutoSizes Large = new(420, 32, 12, 22);

        // The window's own minimum height, and 4K at 100% scaling. The top end keeps every size
        // inside the range of its layout slider.
        private const double MinHeight = 550, MaxHeight = 2160;

        // Leaves room for the cover glow inside the column on narrow, tall windows.
        private const double MaxCoverColumnShare = 0.85;

        public static NpAutoSizes Compute(double windowHeight, double columnWidth)
        {
            double t = (Math.Clamp(windowHeight, MinHeight, MaxHeight) - SmallHeight) / (LargeHeight - SmallHeight);
            int cover = Lerp(Small.Cover, Large.Cover, t);
            return new NpAutoSizes(
                Math.Min(cover, (int)(columnWidth * MaxCoverColumnShare)),
                Lerp(Small.Title, Large.Title, t),
                Lerp(Small.SubText, Large.SubText, t),
                Lerp(Small.Lyrics, Large.Lyrics, t));
        }

        private static int Lerp(int from, int to, double t) =>
            (int)Math.Round(from + (to - from) * t, MidpointRounding.AwayFromZero);
    }
}
