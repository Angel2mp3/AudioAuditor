using System;
using System.Collections.Generic;
using System.Globalization;
#if !CROSS_PLATFORM
using System.Windows;
using System.Windows.Media;
#endif
using AudioQualityChecker.Services;

namespace AudioQualityChecker
{
#if !CROSS_PLATFORM
    /// <summary>The colormap and window choices offered in Settings and the large viewer.</summary>
    internal static class SpectrogramLookOptions
    {
        private static void Fill<T>(System.Windows.Controls.ComboBox combo, T selected, params (T Value, string Name)[] entries)
        {
            combo.Items.Clear();
            foreach (var (value, name) in entries)
            {
                combo.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = name, Tag = value });
                if (Equals(value, selected)) combo.SelectedIndex = combo.Items.Count - 1;
            }
        }

        /// <summary>The color choices, shared by the large viewer, Settings and the small strip's Look menu.</summary>
        public static readonly (SpectrogramColormap Value, string Name)[] ColormapChoices =
        {
            (SpectrogramColormap.Default, "Classic"), (SpectrogramColormap.Magma, "Magma"),
            (SpectrogramColormap.Inferno, "Inferno"), (SpectrogramColormap.Viridis, "Viridis"),
            (SpectrogramColormap.Grayscale, "Grayscale"),
        };

        /// <summary>The analysis-window choices, shared like <see cref="ColormapChoices"/>.</summary>
        public static readonly (SpectrogramWindowFunction Value, string Name)[] WindowChoices =
        {
            (SpectrogramWindowFunction.Kaiser, "Kaiser"),
            (SpectrogramWindowFunction.BlackmanHarris, "Blackman-Harris"),
            (SpectrogramWindowFunction.Hann, "Hann"),
        };

        public static void FillColormaps(System.Windows.Controls.ComboBox combo, SpectrogramColormap selected)
            => Fill(combo, selected, ColormapChoices);

        public static void FillWindows(System.Windows.Controls.ComboBox combo, SpectrogramWindowFunction selected)
            => Fill(combo, selected, WindowChoices);

        public static T Selected<T>(System.Windows.Controls.ComboBox combo, T fallback)
            => combo.SelectedItem is System.Windows.Controls.ComboBoxItem { Tag: T value } ? value : fallback;
    }
#endif

    /// <summary>
    /// Round-valued axes, the level legend and lossy-cutoff markers, shared by the large viewer and
    /// exported images so both show the same scale. The CLI links this file for the scale math and
    /// draws with its own graphics library.
    /// </summary>
    public static class SpectrogramAxes
    {
        /// <summary>Common lossy encoder lowpass points.</summary>
        internal static readonly double[] MarkerFrequencies = { 16000, 19000, 20000 };
        internal const double MinimumLabelGap = 16;
        internal const double TickLength = 4;

#if !CROSS_PLATFORM
        private static readonly Typeface LabelTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        private static readonly Pen MarkerPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(120, 255, 255, 255))), 1));
        private static readonly Brush MarkerBrush = Freeze(new SolidColorBrush(Color.FromArgb(180, 255, 255, 255)));
        private static readonly Brush CutoffBrush = Freeze(new SolidColorBrush(Color.FromRgb(0, 229, 255)));
        private static readonly Pen CutoffPen = Freeze(new Pen(CutoffBrush, 1.5) { DashStyle = DashStyles.Dash });
        private static readonly Brush CutoffLabelBackground = Freeze(new SolidColorBrush(Color.FromArgb(200, 0, 0, 0)));

        private static T Freeze<T>(T value) where T : Freezable { value.Freeze(); return value; }
#endif

        /// <summary>Round frequencies inside the metadata's range, lowest first.</summary>
        public static IReadOnlyList<double> FrequencyTicks(SpectrogramMetadata metadata, int maxLinearTicks = 12)
        {
            var ticks = new List<double>();
            double min = metadata.MinimumFrequency, max = metadata.MaximumFrequency;
            if (metadata.LinearScale)
            {
                double step = RoundStep(max / Math.Max(1, maxLinearTicks));
                for (int i = 0; i * step <= max; i++) ticks.Add(i * step);
                return ticks;
            }
            for (double decade = 10; decade <= max; decade *= 10)
                foreach (double multiple in new double[] { 1, 2, 5 })
                {
                    double hz = decade * multiple;
                    if (hz >= min && hz <= max) ticks.Add(hz);
                }
            return ticks;
        }

        /// <summary>Round times between start and end, at a step that gives at most maxTicks labels.</summary>
        public static IReadOnlyList<double> TimeTicks(double start, double end, int maxTicks)
        {
            var ticks = new List<double>();
            if (!(end > start) || maxTicks < 1) return ticks;
            double step = TimeStep((end - start) / maxTicks);
            // The tolerance keeps decimal steps such as 0.1 from dropping a tick on floating-point error.
            double tolerance = step * 1e-9;
            for (double index = Math.Ceiling((start - tolerance) / step); index * step <= end + tolerance; index++) ticks.Add(index * step);
            return ticks;
        }

        internal static double RoundStep(double minimum)
        {
            double magnitude = Math.Pow(10, Math.Floor(Math.Log10(minimum)));
            foreach (double multiple in new double[] { 1, 2, 5, 10 })
                if (multiple * magnitude >= minimum) return multiple * magnitude;
            return 10 * magnitude;
        }

        private static double TimeStep(double minimum)
        {
            // Plain decimal steps below a second; clock-friendly steps from there up.
            if (minimum < 1) return RoundStep(minimum);
            foreach (double step in new double[] { 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200 })
                if (step >= minimum) return step;
            return Math.Ceiling(minimum / 3600) * 3600;
        }

        public static string FormatFrequency(double hz) => hz >= 1000
            ? (hz / 1000).ToString("0.##", CultureInfo.CurrentCulture) + " kHz"
            : hz.ToString("0", CultureInfo.CurrentCulture) + " Hz";

        /// <summary>m:ss or h:mm:ss, with as many decimals as the given precision needs.</summary>
        public static string FormatTime(double seconds, double precision = 1)
        {
            seconds = Math.Max(0, seconds);
            int decimals = precision >= 1 ? 0 : Math.Clamp((int)Math.Ceiling(-Math.Log10(precision)), 1, 3);
            double unit = Math.Pow(10, decimals);
            seconds = Math.Round(seconds * unit) / unit;
            int hours = (int)(seconds / 3600), minutes = (int)(seconds / 60) % 60;
            double remainder = seconds - hours * 3600 - minutes * 60;
            string format = decimals == 0 ? "00" : "00." + new string('0', decimals);
            string second = remainder.ToString(format, CultureInfo.CurrentCulture);
            return hours > 0 ? $"{hours}:{minutes:00}:{second}" : $"{minutes}:{second}";
        }

        public static string FormatLevel(float levelDb) => float.IsNegativeInfinity(levelDb)
            ? "no signal"
            : levelDb.ToString("0", CultureInfo.CurrentCulture) + " dBFS";

        /// <summary>The time, frequency and level under a point of the plot, given as 0-1 fractions from its top-left.</summary>
        public static (double Seconds, double Hertz, float LevelDb) ReadAt(SpectrogramData data, double xFraction, double yFraction)
        {
            int column = Math.Clamp((int)(xFraction * data.Width), 0, data.Width - 1);
            int row = Math.Clamp((int)(yFraction * data.Height), 0, data.Height - 1);
            double seconds = data.Metadata.TimeAt(data.Width > 1 ? column / (data.Width - 1.0) : 0);
            double hertz = data.Metadata.FrequencyAt(data.Height > 1 ? 1 - row / (data.Height - 1.0) : .5);
            float level = data.LevelsDb is { } levels ? levels[row * data.Width + column] : float.NegativeInfinity;
            return (seconds, hertz, level);
        }

        /// <summary>
        /// Names what the scan measured for this file, or null when there is nothing to show: not yet
        /// scanned, outside the plot, or within 1% of Nyquist where the top edge already says it.
        /// </summary>
        public static string? CutoffLabel(SpectrogramMetadata metadata, int cutoffHz, double cutoffDropDb)
        {
            if (cutoffHz <= metadata.MinimumFrequency || cutoffHz >= metadata.MaximumFrequency * .99) return null;
            return (cutoffDropDb > 0 ? "Detected cutoff " : "Highest content ") + FormatFrequency(cutoffHz);
        }

        /// <summary>A one-line description of how the image was analyzed, for tooltips.</summary>
        public static string Describe(SpectrogramMetadata metadata)
        {
            string window = metadata.Window switch
            {
                SpectrogramWindowFunction.BlackmanHarris => "Blackman-Harris",
                SpectrogramWindowFunction.Hann => "Hann",
                _ => "Kaiser"
            };
            return (metadata.IsSilent ? "No signal. " : "")
                + $"{metadata.FftSize:N0}-point FFT, {window} window, bin spacing {metadata.BinSpacing:N2} Hz. "
                + $"Colors show {metadata.FloorDb:0} to {metadata.CeilingDb:0} dBFS"
                + (metadata.IsSilent ? "." : $"; the loudest bin is {metadata.PeakMagnitudeDb:0.0} dBFS.");
        }

#if !CROSS_PLATFORM
        public static FormattedText Label(string text, double size, Brush brush, double pixelsPerDip)
            => new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, LabelTypeface, size, brush, pixelsPerDip);

        /// <summary>Draws labels right-aligned against the right edge of <paramref name="area"/>, which spans the plot's height.</summary>
        public static void DrawFrequencyAxis(DrawingContext dc, SpectrogramMetadata metadata, Rect area, Brush brush, double pixelsPerDip)
        {
            // The equalizer can squeeze the plot to nothing; a label would then spill over it.
            if (area.Height < MinimumLabelGap) return;
            var pen = Freeze(new Pen(brush, 1));
            int linearTicks = Math.Max(2, (int)(area.Height / (MinimumLabelGap * 2)));
            double lastLabelY = double.PositiveInfinity;
            foreach (double hz in FrequencyTicks(metadata, linearTicks))
            {
                double y = area.Bottom - metadata.FractionOf(hz) * area.Height;
                dc.DrawLine(pen, new Point(area.Right - TickLength, y), new Point(area.Right, y));
                if (lastLabelY - y < MinimumLabelGap) continue;
                var text = Label(FormatFrequency(hz), 11, brush, pixelsPerDip);
                dc.DrawText(text, new Point(area.Right - TickLength - 3 - text.Width,
                    Math.Clamp(y - text.Height / 2, area.Top, Math.Max(area.Top, area.Bottom - text.Height))));
                lastLabelY = y;
            }
        }

        /// <summary>The width a frequency axis needs for its widest label, so its gutter wastes no space.</summary>
        public static double FrequencyAxisWidth(SpectrogramMetadata metadata, double pixelsPerDip)
        {
            double widest = 0;
            foreach (double hz in FrequencyTicks(metadata, 24))
                widest = Math.Max(widest, Label(FormatFrequency(hz), 11, Brushes.Black, pixelsPerDip).Width);
            return Math.Ceiling(widest) + TickLength + 3 + 3;
        }

        /// <summary>Draws time labels below the top edge of <paramref name="area"/>, which spans the plot's width.</summary>
        public static void DrawTimeAxis(DrawingContext dc, Rect area, double startSeconds, double endSeconds, Brush brush, double pixelsPerDip)
        {
            if (!(endSeconds > startSeconds)) return;
            var pen = Freeze(new Pen(brush, 1));
            var ticks = TimeTicks(startSeconds, endSeconds, Math.Max(1, (int)(area.Width / 80)));
            double precision = ticks.Count > 1 ? ticks[1] - ticks[0] : endSeconds - startSeconds;
            foreach (double seconds in ticks)
            {
                double x = area.Left + (seconds - startSeconds) / (endSeconds - startSeconds) * area.Width;
                dc.DrawLine(pen, new Point(x, area.Top), new Point(x, area.Top + TickLength));
                var text = Label(FormatTime(seconds, precision), 11, brush, pixelsPerDip);
                dc.DrawText(text, new Point(Math.Clamp(x - text.Width / 2, area.Left, Math.Max(area.Left, area.Right - text.Width)), area.Top + TickLength));
            }
        }

        /// <summary>Draws the colormap strip at the left of <paramref name="area"/> with dB labels beside it.</summary>
        public static void DrawLegend(DrawingContext dc, SpectrogramMetadata metadata, Rect area, Brush brush, double pixelsPerDip)
        {
            const double stripWidth = 8;
            // One image rather than a rectangle per row, which leaves seams at fractional display scaling.
            int rows = Math.Max(1, (int)area.Height);
            var strip = new byte[rows * 3];
            for (int row = 0; row < rows; row++)
            {
                var color = SpectrogramGenerator.GetColor(1 - row / Math.Max(1.0, rows - 1), metadata.Colormap);
                strip[row * 3] = color.R; strip[row * 3 + 1] = color.G; strip[row * 3 + 2] = color.B;
            }
            dc.DrawImage(Freeze(System.Windows.Media.Imaging.BitmapSource.Create(1, rows, 96, 96, PixelFormats.Rgb24, null, strip, 3)),
                new Rect(area.Left, area.Top, stripWidth, rows));
            double range = metadata.CeilingDb - metadata.FloorDb;
            double step = RoundStep(range / Math.Max(1, Math.Min(6, (int)(area.Height / 40))));
            var labels = new List<double> { metadata.CeilingDb };
            for (double level = (Math.Ceiling(metadata.CeilingDb / step) - 1) * step; level > metadata.FloorDb; level -= step)
                labels.Add(level);
            labels.Add(metadata.FloorDb);
            double lastY = double.NegativeInfinity;
            foreach (double level in labels)
            {
                double y = area.Top + (metadata.CeilingDb - level) / range * Math.Max(0, area.Height - 1);
                var text = Label(level.ToString("0", CultureInfo.CurrentCulture), 9, brush, pixelsPerDip);
                double top = Math.Clamp(y - text.Height / 2, area.Top, Math.Max(area.Top, area.Bottom - text.Height));
                if (level != metadata.FloorDb && top - lastY < text.Height) continue;
                dc.DrawText(text, new Point(area.Left + stripWidth + 2, top));
                lastY = top;
            }
        }

        /// <summary>Draws lines at the common lossy cutoffs below Nyquist across <paramref name="plot"/>.</summary>
        public static void DrawMarkers(DrawingContext dc, SpectrogramMetadata metadata, Rect plot, double pixelsPerDip)
        {
            // Near the top of a log scale these lines sit closer than a label is tall, so labels that
            // would overlap the previous one move left beside it.
            double right = plot.Right - 2, lastY = double.PositiveInfinity;
            foreach (double hz in MarkerFrequencies)
            {
                if (hz >= metadata.MaximumFrequency) continue;
                double y = plot.Bottom - metadata.FractionOf(hz) * plot.Height;
                dc.DrawLine(MarkerPen, new Point(plot.Left, y), new Point(plot.Right, y));
                var text = Label($"{hz / 1000:0}k", 9, MarkerBrush, pixelsPerDip);
                right = lastY - y < text.Height ? right : plot.Right - 2;
                dc.DrawText(text, new Point(right - text.Width, y - text.Height - 1));
                right -= text.Width + 4;
                lastY = y;
            }
        }

        /// <summary>
        /// Draws the scan's measured frequency across <paramref name="plot"/>, labelled on the left so it
        /// can't collide with the marker labels on the right.
        /// </summary>
        public static void DrawCutoff(DrawingContext dc, SpectrogramMetadata metadata, Rect plot, int cutoffHz, double cutoffDropDb, double pixelsPerDip)
        {
            if (CutoffLabel(metadata, cutoffHz, cutoffDropDb) is not { } label) return;
            double y = plot.Bottom - metadata.FractionOf(cutoffHz) * plot.Height;
            dc.DrawLine(CutoffPen, new Point(plot.Left, y), new Point(plot.Right, y));
            var text = Label(label, 11, CutoffBrush, pixelsPerDip);
            double top = y - text.Height - 4 >= plot.Top ? y - text.Height - 4 : y + 2;
            dc.DrawRoundedRectangle(CutoffLabelBackground, null, new Rect(plot.Left + 4, top, text.Width + 8, text.Height + 2), 3, 3);
            dc.DrawText(text, new Point(plot.Left + 8, top + 1));
        }
#endif
    }
}
