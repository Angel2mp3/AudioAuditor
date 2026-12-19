using System;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class SpectrogramCompareWindow
{
    internal static (BitmapSource A, BitmapSource B, string Range)? AlignComparison(BitmapSource a, BitmapSource b)
    {
        var ma = SpectrogramGenerator.GetMetadata(a)!;
        var mb = SpectrogramGenerator.GetMetadata(b)!;
        double start = Math.Max(ma.TimeAt(0), mb.TimeAt(0)), end = Math.Min(ma.TimeAt(1), mb.TimeAt(1));
        double low = Math.Max(ma.MinimumFrequency, mb.MinimumFrequency), high = Math.Min(ma.MaximumFrequency, mb.MaximumFrequency);
        if (end <= start || high <= low) return null;
        int width = Math.Min(a.PixelWidth, b.PixelWidth), height = Math.Min(a.PixelHeight, b.PixelHeight);
        BitmapSource Align(BitmapSource image, SpectrogramMetadata metadata)
        {
            double x0 = (start - metadata.TimeAt(0)) / (metadata.TimeAt(1) - metadata.TimeAt(0));
            double x1 = (end - metadata.TimeAt(0)) / (metadata.TimeAt(1) - metadata.TimeAt(0));
            double Position(double hz) => metadata.LinearScale ? 1 - hz / metadata.MaximumFrequency
                : 1 - Math.Log(hz / metadata.MinimumFrequency) / Math.Log(metadata.MaximumFrequency / metadata.MinimumFrequency);
            double y0 = Position(high), y1 = Position(low);
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
            {
                drawing.PushClip(new RectangleGeometry(new Rect(0, 0, width, height)));
                drawing.DrawImage(image, new Rect(-x0 * width / (x1 - x0), -y0 * height / (y1 - y0),
                    width / (x1 - x0), height / (y1 - y0)));
                drawing.Pop();
            }
            var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            target.Render(visual);
            var rgb = new FormatConvertedBitmap(target, PixelFormats.Rgb24, null, 0);
            rgb.Freeze();
            return rgb;
        }
        return (Align(a, ma), Align(b, mb), $"Common range: {start:N2}-{end:N2} s, {low:N0}-{high:N0} Hz");
    }
}
