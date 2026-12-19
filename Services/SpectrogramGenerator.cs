using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AudioQualityChecker.Models;
#if !CROSS_PLATFORM
using System.Windows.Media;
using System.Windows.Media.Imaging;
#endif
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NAudio.Vorbis;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Channel mode for spectrogram rendering.
    /// </summary>
    public enum SpectrogramChannel
    {
        /// <summary>Mono downmix (L+R)/2</summary>
        Mono,
        /// <summary>Left minus Right difference</summary>
        Difference,
        /// <summary>Left channel only; single-channel files use their only channel</summary>
        Left,
        /// <summary>Right channel only; single-channel files use their only channel</summary>
        Right
    }

    public enum SpectrogramWindowFunction
    {
        /// <summary>Kaiser, beta 14: the lowest floor beside a lowpass cliff. The default.</summary>
        Kaiser,
        BlackmanHarris,
        /// <summary>Narrowest peaks, but with the most leakage next to loud content.</summary>
        Hann
    }

    public enum SpectrogramColormap { Default, Magma, Inferno, Viridis, Grayscale }

    /// <summary>
    /// How a render looks. Levels are colored from <paramref name="FloorDb"/> to
    /// <paramref name="CeilingDb"/> in dBFS. <paramref name="RetainLevels"/> keeps
    /// <see cref="SpectrogramData.LevelsDb"/> so a caller can read values or recolor without another FFT.
    /// <paramref name="StartSeconds"/> and <paramref name="EndSeconds"/> limit the render to part of the
    /// file (0 end means the end of the file). <paramref name="Parallelism"/> is how many threads may run
    /// FFTs for this one render. <paramref name="Progress"/> receives 0-1 from the decoding thread.
    /// </summary>
    public sealed record SpectrogramOptions(
        SpectrogramWindowFunction Window = SpectrogramWindowFunction.Kaiser,
        SpectrogramColormap Colormap = SpectrogramColormap.Default,
        double FloorDb = SpectrogramMetadata.DefaultFloorDb,
        double CeilingDb = SpectrogramMetadata.DefaultCeilingDb,
        bool RetainLevels = false,
        double StartSeconds = 0,
        double EndSeconds = 0,
        int Parallelism = 1,
        IProgress<double>? Progress = null)
    {
        /// <summary>Limits the render to the file's own range when it is a virtual CUE track.</summary>
        public SpectrogramOptions ForFile(AudioFileInfo file) => file.IsCueVirtualTrack
            ? this with { StartSeconds = file.CueStartTime.TotalSeconds, EndSeconds = file.CueEndTime.TotalSeconds }
            : this;
    }

    /// <summary>Two renders' levels resampled onto one time and frequency grid.</summary>
    public sealed record AlignedLevels(float[] A, float[] B, int Width, int Height, double Start, double End, double LowHz, double HighHz);

    public sealed record SpectrogramData(byte[] Pixels, int Width, int Height, SpectrogramMetadata Metadata)
    {
        /// <summary>dBFS per pixel, row by row, when the render asked to retain levels.</summary>
        public float[]? LevelsDb { get; init; }
    }

    public sealed record SpectrogramMetadata(int SampleRate, long TotalFrames, long StartFrame, long FrameCount,
        int FftSize, bool LinearScale, SpectrogramChannel Channel, bool HighFidelity, bool MagmaColormap,
        double PeakMagnitudeDb, double FirstCenterFrame, double LastCenterFrame)
    {
        public const double DynamicRangeDb = 130;
        public const double DefaultFloorDb = -DynamicRangeDb;
        public const double DefaultCeilingDb = 0;
        public SpectrogramWindowFunction Window { get; init; } = SpectrogramWindowFunction.Kaiser;
        public SpectrogramColormap Colormap { get; init; } = MagmaColormap ? SpectrogramColormap.Magma : SpectrogramColormap.Default;
        public double FloorDb { get; init; } = DefaultFloorDb;
        public double CeilingDb { get; init; } = DefaultCeilingDb;
        /// <summary>The frame shown as time zero, which is the start of a CUE track rather than of its file.</summary>
        public double TimeOriginFrame { get; init; }
        public double MinimumFrequency => LinearScale ? 0 : Math.Min(20, MaximumFrequency / 2);
        public double MaximumFrequency => SampleRate / 2.0;
        public double BinSpacing => (double)SampleRate / FftSize;
        public bool IsSilent => double.IsNegativeInfinity(PeakMagnitudeDb);
        public double FrequencyAt(double fraction) => LinearScale ? fraction * MaximumFrequency
            : MinimumFrequency * Math.Pow(MaximumFrequency / MinimumFrequency, fraction);
        /// <summary>Inverse of <see cref="FrequencyAt"/>; 0 is the bottom of the image and 1 the top.</summary>
        public double FractionOf(double frequency) => LinearScale ? frequency / MaximumFrequency
            : Math.Log(frequency / MinimumFrequency) / Math.Log(MaximumFrequency / MinimumFrequency);
        public double TimeAt(double fraction) => (FirstCenterFrame + fraction * (LastCenterFrame - FirstCenterFrame) - TimeOriginFrame) / SampleRate;
        public double FractionAtTime(double seconds) => LastCenterFrame == FirstCenterFrame ? 0
            : (seconds * SampleRate + TimeOriginFrame - FirstCenterFrame) / (LastCenterFrame - FirstCenterFrame);
    }

    public static class SpectrogramGenerator
    {
        private const int FftSize = 4096;
        private const int FftSizeHQ = 16384; // High-Fidelity mode
        private const double KaiserBeta = 14;
        private const int ColorTableSize = 4096;
        // Windows held in memory per render never exceed this, whatever the channel count.
        private const long MaxBatchBytes = 64L * 1024 * 1024;
        private const int MinSeekSeconds = 5;

        /// <summary>
        /// Formats whose seek gives the same samples as decoding from the start. FLAC, MP3 and AAC
        /// would be 3-8x faster, but Windows' decoders land them on different samples, which changes
        /// the picture. <c>SpectrogramSeekTests</c> pins this.
        /// </summary>
        private static bool SeeksExactly(string filePath) =>
            Path.GetExtension(filePath).Equals(".wav", StringComparison.OrdinalIgnoreCase);

        /// <summary>The level gap that reaches full color in a level difference image.</summary>
        public const double DifferenceRangeDb = 30;

        // Color gradient: black → blue → purple → red → orange → yellow → white
        private static readonly (byte R, byte G, byte B)[] GradientColors =
        {
            (0,   0,   0  ),   // 0.00 — silence / black
            (5,   5,   50 ),   // 0.08
            (15,  15,  110),   // 0.18 — dark blue
            (55,  15,  150),   // 0.32 — purple
            (170, 25,  25 ),   // 0.48 — red
            (215, 115, 5  ),   // 0.62 — orange
            (250, 215, 45 ),   // 0.78 — yellow
            (255, 255, 255),   // 1.00 — white
        };
        private static readonly double[] GradientPos =
            { 0.00, 0.08, 0.18, 0.32, 0.48, 0.62, 0.78, 1.00 };

        // Magma perceptual gradient (Scientific / dark-to-light)
        private static readonly (byte R, byte G, byte B)[] MagmaColors =
        {
            (0,   0,   4  ),   // 0.00 — near black
            (28,  16,  68 ),   // 0.15 — deep purple
            (79,  18,  123),   // 0.30
            (129, 37,  129),   // 0.45
            (181, 54,  85 ),   // 0.55
            (229, 107, 44 ),   // 0.70
            (252, 180, 98 ),   // 0.85
            (252, 253, 191),   // 1.00 — light yellow
        };
        private static readonly double[] MagmaPos =
            { 0.00, 0.15, 0.30, 0.45, 0.55, 0.70, 0.85, 1.00 };

        // Inferno and Viridis by Nathaniel J. Smith, Stefan van der Walt and (Viridis) Eric Firing,
        // released under CC0. Stops sampled from the published 256-entry tables.
        private static readonly double[] TenthPos =
            { 0.0, 0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 0.9, 1.0 };
        private static readonly (byte R, byte G, byte B)[] InfernoColors =
        {
            (0, 0, 4), (24, 12, 60), (66, 10, 104), (106, 23, 110), (147, 38, 103), (188, 55, 84),
            (221, 81, 58), (243, 118, 27), (252, 165, 10), (246, 215, 70), (252, 255, 164),
        };
        private static readonly (byte R, byte G, byte B)[] ViridisColors =
        {
            (68, 1, 84), (72, 37, 118), (65, 68, 135), (53, 95, 141), (42, 120, 142), (33, 145, 140),
            (34, 168, 132), (66, 190, 113), (122, 209, 81), (189, 223, 38), (253, 231, 37),
        };
        private static readonly (byte R, byte G, byte B)[] GrayscaleColors = { (0, 0, 0), (255, 255, 255) };
        private static readonly double[] GrayscalePos = { 0.0, 1.0 };
        private static readonly ConcurrentDictionary<SpectrogramColormap, byte[]> ColorTables = new();

        /// <summary>
        /// Generates raw RGB24 pixel data for a spectrogram. Cross-platform.
        /// Returns pixels and dimensions, or null when decoding fails. Cancellation propagates.
        /// </summary>
        public static (byte[] pixels, int width, int height)? GenerateRawPixels(string filePath,
            int width = 1200, int height = 400, bool linearScale = false,
            SpectrogramChannel channel = SpectrogramChannel.Mono, double endZoomSeconds = 0,
            bool highFidelity = false, bool magmaColormap = false, CancellationToken ct = default)
        {
            try
            {
                var data = GenerateData(filePath, width, height, linearScale, channel, endZoomSeconds, highFidelity, magmaColormap, ct);
                return (data.Pixels, data.Width, data.Height);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"[SpectrogramGenerator] {ex}");
                return null;
            }
        }

        /// <summary>
        /// Generates raw RGB24 pixels with explicit options. Returns null when decoding fails.
        /// Cancellation propagates.
        /// </summary>
        public static (byte[] pixels, int width, int height)? GenerateRawPixels(string filePath, SpectrogramOptions options,
            int width = 1200, int height = 400, bool linearScale = false,
            SpectrogramChannel channel = SpectrogramChannel.Mono, double endZoomSeconds = 0,
            bool highFidelity = false, CancellationToken ct = default)
        {
            try
            {
                var data = GenerateData(filePath, options, width, height, linearScale, channel, endZoomSeconds, highFidelity, ct);
                return (data.Pixels, data.Width, data.Height);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"[SpectrogramGenerator] {ex}");
                return null;
            }
        }

        /// <summary>Renders peak levels in dBFS; failures and cancellation propagate to the caller.</summary>
        public static SpectrogramData GenerateData(string filePath, int width = 1200, int height = 400,
            bool linearScale = false, SpectrogramChannel channel = SpectrogramChannel.Mono,
            double endZoomSeconds = 0, bool highFidelity = false, bool magmaColormap = false,
            CancellationToken ct = default)
            => GenerateData(filePath, OptionsFor(magmaColormap), width, height, linearScale, channel, endZoomSeconds, highFidelity, ct);

        /// <summary>Renders peak levels in dBFS with explicit options; failures and cancellation propagate to the caller.</summary>
        public static SpectrogramData GenerateData(string filePath, SpectrogramOptions options, int width = 1200, int height = 400,
            bool linearScale = false, SpectrogramChannel channel = SpectrogramChannel.Mono,
            double endZoomSeconds = 0, bool highFidelity = false, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            SpectrogramData Render(bool allowSeek)
            {
                try { return GenerateDataCore(filePath, width, height, linearScale, channel, endZoomSeconds, highFidelity, options, ct, null, allowSeek); }
                catch (DecodedLengthChanged changed)
                {
                    // Some compressed readers estimate Length. Re-align the view to the observed end.
                    return GenerateDataCore(filePath, width, height, linearScale, channel, endZoomSeconds, highFidelity, options, ct, changed.Frames, allowSeek);
                }
            }
            try { return Render(allowSeek: true); }
            catch (SeekLandedPastEnd) { return Render(allowSeek: false); }
        }

        /// <summary>Repaints retained levels at a new range or colormap without another FFT.</summary>
        public static SpectrogramData Colorize(SpectrogramData data, double floorDb, double ceilingDb,
            SpectrogramColormap colormap, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(data);
            if (data.LevelsDb == null) throw new ArgumentException("The render did not retain its levels.", nameof(data));
            return data with
            {
                Pixels = Paint(data.LevelsDb, floorDb, ceilingDb, colormap, ct),
                Metadata = data.Metadata with
                {
                    FloorDb = floorDb,
                    CeilingDb = ceilingDb,
                    Colormap = colormap,
                    MagmaColormap = colormap == SpectrogramColormap.Magma
                }
            };
        }

        /// <summary>
        /// Repaints retained levels narrower by keeping the loudest value of the columns each new column
        /// covers. Scaling the image down instead averages a one-column click away.
        /// </summary>
        public static SpectrogramData MergeColumns(SpectrogramData data, int width, double floorDb, double ceilingDb,
            SpectrogramColormap colormap, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(data);
            if (data.LevelsDb == null) throw new ArgumentException("The render did not retain its levels.", nameof(data));
            if (width < 1 || width > data.Width) throw new ArgumentOutOfRangeException(nameof(width));
            float[] merged = new float[checked(width * data.Height)];
            Array.Fill(merged, float.NegativeInfinity);
            for (int row = 0; row < data.Height; row++)
            {
                ct.ThrowIfCancellationRequested();
                int source = row * data.Width, target = row * width;
                for (int col = 0; col < data.Width; col++)
                {
                    int index = target + (int)((long)col * width / data.Width);
                    if (data.LevelsDb[source + col] > merged[index]) merged[index] = data.LevelsDb[source + col];
                }
            }
            return Colorize(data with { Width = width, LevelsDb = merged }, floorDb, ceilingDb, colormap, ct);
        }

        /// <summary>
        /// Resamples two renders' retained levels onto the time and frequency range they share.
        /// Returns null when they share none.
        /// </summary>
        public static AlignedLevels? AlignLevels(SpectrogramData a, SpectrogramData b, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(a);
            ArgumentNullException.ThrowIfNull(b);
            if (a.LevelsDb == null || b.LevelsDb == null) throw new ArgumentException("Both renders must retain their levels.");
            SpectrogramMetadata ma = a.Metadata, mb = b.Metadata;
            double start = Math.Max(ma.TimeAt(0), mb.TimeAt(0)), end = Math.Min(ma.TimeAt(1), mb.TimeAt(1));
            double low = Math.Max(ma.MinimumFrequency, mb.MinimumFrequency), high = Math.Min(ma.MaximumFrequency, mb.MaximumFrequency);
            if (end <= start || high <= low) return null;
            int width = Math.Min(a.Width, b.Width), height = Math.Min(a.Height, b.Height);
            float[] Sample(SpectrogramData source)
            {
                var metadata = source.Metadata;
                var result = new float[checked(width * height)];
                double timeSpan = metadata.TimeAt(1) - metadata.TimeAt(0);
                for (int y = 0; y < height; y++)
                {
                    ct.ThrowIfCancellationRequested();
                    double fraction = height == 1 ? .5 : 1 - y / (height - 1.0);
                    double hz = ma.LinearScale ? low + fraction * (high - low) : low * Math.Pow(high / low, fraction);
                    int sourceY = Math.Clamp((int)Math.Round((1 - metadata.FractionOf(hz)) * (source.Height - 1)), 0, source.Height - 1);
                    for (int x = 0; x < width; x++)
                    {
                        double seconds = start + (width == 1 ? .5 : x / (width - 1.0)) * (end - start);
                        int sourceX = Math.Clamp((int)Math.Round((seconds - metadata.TimeAt(0)) / timeSpan * (source.Width - 1)), 0, source.Width - 1);
                        result[y * width + x] = source.LevelsDb![sourceY * source.Width + sourceX];
                    }
                }
                return result;
            }
            return new AlignedLevels(Sample(a), Sample(b), width, height, start, end, low, high);
        }

        /// <summary>
        /// Paints A minus B in dB as RGB24: black where they match, red where A is louder and blue where
        /// B is louder, full color at <see cref="DifferenceRangeDb"/>. Levels below
        /// <paramref name="floorDb"/> count as the floor, so silence stays a finite gap. B's pixel at
        /// (x, y) is compared with A's at (x + offsetX, y + offsetY); pixels without a partner are black.
        /// </summary>
        public static byte[] PaintLevelDifference(float[] a, float[] b, int width, int height, int offsetX, int offsetY,
            double floorDb, CancellationToken ct = default)
        {
            int count = checked(width * height);
            if (a.Length != count || b.Length != count)
                throw new ArgumentException("Comparison levels must share the same dimensions.");
            var result = new byte[checked(count * 3)];
            float floor = (float)floorDb;
            for (int y = 0; y < height; y++)
            {
                ct.ThrowIfCancellationRequested();
                int sourceY = y + offsetY;
                if (sourceY < 0 || sourceY >= height) continue;
                for (int x = 0; x < width; x++)
                {
                    int sourceX = x + offsetX;
                    if (sourceX < 0 || sourceX >= width) continue;
                    int target = y * width + x;
                    var (r, g, blue) = LevelDifferenceColor(Math.Max(a[sourceY * width + sourceX], floor) - Math.Max(b[target], floor));
                    result[target * 3] = r; result[target * 3 + 1] = g; result[target * 3 + 2] = blue;
                }
            }
            return result;
        }

        /// <summary>The color for a level gap. The square root keeps small gaps visible.</summary>
        public static (byte R, byte G, byte B) LevelDifferenceColor(double differenceDb)
        {
            double intensity = Math.Sqrt(Math.Min(1, Math.Abs(differenceDb) / DifferenceRangeDb));
            return differenceDb >= 0
                ? ((byte)(255 * intensity + .5), (byte)0, (byte)0)
                : ((byte)0, (byte)(115 * intensity + .5), (byte)(255 * intensity + .5));
        }

        private static SpectrogramOptions OptionsFor(bool magmaColormap)
            => new(Colormap: magmaColormap ? SpectrogramColormap.Magma : SpectrogramColormap.Default);

        /// <summary>The file holds less audio than its header claims, so only decoding can find the real end.</summary>
        private sealed class SeekLandedPastEnd() : IOException("The audio ended before the seek target.");

        private sealed class DecodedLengthChanged(long frames) : IOException("The decoder's duration estimate changed.")
        { public long Frames { get; } = frames; }

        private static SpectrogramData GenerateDataCore(string filePath, int width, int height,
            bool linearScale, SpectrogramChannel channel, double endZoomSeconds, bool highFidelity,
            SpectrogramOptions options, CancellationToken ct, long? decodedFrames, bool allowSeek)
        {
            if (width < 1 || height < 1 || width > 16000 || height > 4000 || (long)width * height > 32000000)
                throw new ArgumentOutOfRangeException(nameof(width), "Spectrogram dimensions exceed the supported image size.");
            if (!double.IsFinite(endZoomSeconds) || endZoomSeconds < 0)
                throw new ArgumentOutOfRangeException(nameof(endZoomSeconds));
            ValidateRange(options.FloorDb, options.CeilingDb);
            if (!double.IsFinite(options.StartSeconds) || options.StartSeconds < 0 || !double.IsFinite(options.EndSeconds) || options.EndSeconds < 0)
                throw new ArgumentOutOfRangeException(nameof(options), "The spectrogram time range is invalid.");
            ct.ThrowIfCancellationRequested();
            var (reader, samples, format) = AudioAnalyzer.OpenAudioFile(filePath, ct);
            using var ownedReader = reader;
            int sampleRate = format.SampleRate, channels = format.Channels;
            if (sampleRate < 2 || channels < 1 || channels > 256) throw new InvalidDataException("Unsupported audio format.");
            long totalFrames = decodedFrames ?? reader switch
            {
                WaveStream stream => stream.Length / stream.WaveFormat.BlockAlign,
                Analysis.NLayerMp3SampleProvider mpeg => mpeg.TotalFrames,
                _ => 0
            };
            if (totalFrames < 1) throw new InvalidDataException("The audio file contains no readable frames.");
            long trackStart = Math.Min(totalFrames, (long)Math.Round(options.StartSeconds * sampleRate));
            long trackEnd = options.EndSeconds > 0 ? Math.Min(totalFrames, (long)Math.Round(options.EndSeconds * sampleRate)) : totalFrames;
            long trackFrames = trackEnd - trackStart;
            if (trackFrames < 1) throw new InvalidDataException("The audio file contains no readable frames in this range.");
            long rangeFrames = endZoomSeconds > 0
                ? Math.Min(trackFrames, Math.Max(1, (long)Math.Min(endZoomSeconds * sampleRate, trackFrames))) : trackFrames;
            long rangeStart = trackEnd - rangeFrames, rangeEnd = trackEnd;
            int n = highFidelity ? FftSizeHQ : FftSize;
            int columns = (int)Math.Min(width, rangeFrames);
            float[] levels = new float[checked(columns * height)];
            var axis = new SpectrogramMetadata(sampleRate, totalFrames, rangeStart, rangeFrames, n,
                linearScale, channel, highFidelity, options.Colormap == SpectrogramColormap.Magma, double.NegativeInfinity,
                rangeStart, rangeEnd - 1)
            {
                Window = options.Window,
                Colormap = options.Colormap,
                FloorDb = options.FloorDb,
                CeilingDb = options.CeilingDb,
                TimeOriginFrame = trackStart
            };
            int bins = n / 2 + 1;
            int[] lowBins = new int[height], highBins = new int[height];
            // Rows narrower than the bin spacing blend their two neighbouring bins (weight -1 = no blend),
            // which keeps low frequencies on the log scale smooth instead of stepped.
            float[] blendWeights = new float[height];
            for (int row = 0; row < height; row++)
            {
                double lower = height == 1 ? axis.MinimumFrequency : axis.FrequencyAt(Math.Clamp(1 - (row + .5) / (height - 1), 0, 1));
                double upper = height == 1 ? axis.MaximumFrequency : axis.FrequencyAt(Math.Clamp(1 - (row - .5) / (height - 1), 0, 1));
                int lo = (int)Math.Ceiling(lower * n / sampleRate), hi = (int)Math.Floor(upper * n / sampleRate);
                blendWeights[row] = -1;
                if (lo > hi)
                {
                    double position = axis.FrequencyAt(height == 1 ? .5 : 1.0 - row / (height - 1.0)) * n / sampleRate;
                    lo = hi = (int)Math.Floor(position);
                    if (lo >= 0 && lo < bins - 1) blendWeights[row] = (float)(position - lo);
                }
                lowBins[row] = Math.Clamp(lo, 0, bins - 1);
                highBins[row] = Math.Clamp(hi, lowBins[row], bins - 1);
            }
            double[] window = BuildWindow(n, options.Window);
            double windowSum = 0;
            for (int i = 0; i < n; i++) windowSum += window[i];
            // A full-scale sine then reads 0 dBFS at any FFT size and with any window. DC and Nyquist
            // have no mirrored half, so they take a quarter of this power scale.
            double powerScale = 4 / (windowSum * windowSum);
            double[] real = ArrayPool<double>.Shared.Rent(n), imag = ArrayPool<double>.Shared.Rent(n);
            float[] power = new float[bins];
            float[] audio = new float[checked(n * channels)], discard = new float[4096 * channels];
            long currentFrame = 0, previousStart = long.MinValue;
            long? observedEnd = null;
            long framesPerColumn = Math.Max(1, rangeFrames / columns);
            // An estimate that was at most one column long costs one empty edge column at worst, so it
            // doesn't justify decoding the whole file again. End zoom always re-aligns because its range
            // is measured back from the true end.
            bool MustRealign() => decodedFrames == null && currentFrame > 0
                && (endZoomSeconds > 0 || totalFrames - currentFrame > framesPerColumn);
            int reportedPercent = -1;
            void ReportProgress(long frame)
            {
                if (options.Progress is not { } progress) return;
                int percent = (int)Math.Min(100, frame * 100 / rangeEnd);
                if (percent <= reportedPercent) return;
                reportedPercent = percent;
                progress.Report(percent / 100.0);
            }
            WindowSlot[]? batch = null;
            int batched = 0;
            int parallelism = Math.Max(1, options.Parallelism);
            void FlushBatch()
            {
                if (batched == 0) return;
                int count = batched;
                batched = 0;
                try
                {
                    Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct }, i =>
                    {
                        var slot = batch![i];
                        LoadWindow(slot.Audio, channels, channel, window, slot.Real, slot.Imag, n);
                        RealFftPower(slot.Real, slot.Imag, n, slot.Power, powerScale);
                    });
                }
                // A failed window reports the same exception type as a serial render would.
                catch (AggregateException failed) when (failed.InnerException != null)
                { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failed.InnerException).Throw(); }
                // Merging takes the maximum per pixel, so the result doesn't depend on thread timing.
                for (int i = 0; i < count; i++)
                {
                    var slot = batch![i];
                    MergeRows(slot.Power, lowBins, highBins, blendWeights, levels, columns, slot.FirstColumn, slot.LastColumn);
                    ReportProgress(slot.EndFrame);
                }
            }
            try
            {
                // Zoomed views and late CUE tracks start far into the file, and reading everything
                // before them is most of their cost. Formats that can't seek exactly decode from the
                // start instead, which is sample-exact on every decoder.
                WaveStream? seekable = allowSeek && SeeksExactly(filePath) && reader is AudioFileReader ? (WaveStream)reader : null;
                void SkipTo(long target)
                {
                    bool justSeeked = false;
                    if (seekable != null && target - currentFrame > sampleRate * MinSeekSeconds)
                    {
                        currentFrame = target - sampleRate;
                        seekable.Position = currentFrame * seekable.WaveFormat.BlockAlign;
                        justSeeked = true;
                        ReportProgress(currentFrame);
                    }
                    while (currentFrame < target)
                    {
                        ct.ThrowIfCancellationRequested();
                        int count = (int)Math.Min(4096, target - currentFrame) * channels;
                        int got = ReadSamples(samples, discard, 0, count, ct);
                        if (got == 0 && justSeeked) throw new SeekLandedPastEnd();
                        justSeeked = false;
                        if (got == 0)
                        {
                            if (MustRealign()) throw new DecodedLengthChanged(currentFrame);
                            if (currentFrame > rangeStart) { observedEnd = currentFrame; return; }
                            throw new EndOfStreamException("Audio ended before its declared duration.");
                        }
                        if (got % channels != 0) throw new InvalidDataException("The audio ends in a partial frame.");
                        currentFrame += got / channels;
                        ReportProgress(currentFrame);
                    }
                }
                void RenderWindow(long targetStart, int firstColumn, int lastColumn)
                {
                    ct.ThrowIfCancellationRequested();
                    long delta = previousStart == long.MinValue ? n : targetStart - previousStart;
                    if (delta < 0) throw new InvalidOperationException("Spectrogram windows must advance in time.");
                    if (delta >= n) Array.Clear(audio);
                    else
                    {
                        int moved = (int)delta * channels;
                        Array.Copy(audio, moved, audio, 0, audio.Length - moved);
                        Array.Clear(audio, audio.Length - moved, moved);
                    }
                    long readStart = Math.Max(Math.Max(rangeStart, targetStart), currentFrame);
                    long readEnd = Math.Min(rangeEnd, targetStart + n);
                    if (readEnd > readStart)
                    {
                        SkipTo(readStart);
                        int wanted = checked((int)(readEnd - readStart) * channels);
                        int got = ReadSamples(samples, audio, checked((int)(readStart - targetStart) * channels), wanted, ct);
                        if (got % channels != 0) throw new InvalidDataException("The audio ends in a partial frame.");
                        currentFrame += got / channels;
                        if (got != wanted)
                        {
                            if (currentFrame <= rangeStart) throw new InvalidDataException("The audio file contains no readable frames in this range.");
                            if (MustRealign()) throw new DecodedLengthChanged(currentFrame);
                            observedEnd = currentFrame;
                        }
                    }
                    previousStart = targetStart;
                    if (batch != null)
                    {
                        var slot = batch[batched++];
                        Array.Copy(audio, slot.Audio, audio.Length);
                        slot.FirstColumn = firstColumn;
                        slot.LastColumn = lastColumn;
                        slot.EndFrame = currentFrame;
                        if (batched == batch.Length) FlushBatch();
                        return;
                    }
                    LoadWindow(audio, channels, channel, window, real, imag, n);
                    RealFftPower(real, imag, n, power, powerScale);
                    MergeRows(power, lowBins, highBins, blendWeights, levels, columns, firstColumn, lastColumn);
                    ReportProgress(currentFrame);
                }
                // One window per column when columns are narrower than the overlap hop, otherwise
                // overlapping windows merged by peak so short events can't fall between columns.
                // Standard mode's half-window hop keeps the strip quick: a click exactly midway
                // between two Kaiser windows reads about 16 dB low. High-fidelity overlaps further.
                long maxHop = highFidelity ? n / 4 : n / 2;
                long hop = Math.Max(1, Math.Min(maxHop, rangeFrames / columns));
                if (parallelism > 1)
                {
                    long slotBytes = audio.Length * sizeof(float) + (long)n * sizeof(double) + bins * sizeof(float);
                    long batchSize = Math.Min(parallelism * 8L, MaxBatchBytes / slotBytes);
                    // A render shorter than one batch has nothing to gain from the threads.
                    if (batchSize >= 2 && rangeFrames / hop >= batchSize)
                    {
                        batch = new WindowSlot[batchSize];
                        for (int i = 0; i < batch.Length; i++) batch[i] = new WindowSlot(audio.Length, n, bins);
                    }
                }
                for (long center = 0; ; center = Math.Min(rangeFrames - 1, center + hop))
                {
                    int first = (int)Math.Clamp((center - hop / 2.0) * columns / rangeFrames, 0, columns - 1);
                    int last = (int)Math.Clamp(Math.Ceiling((center + hop / 2.0) * columns / rangeFrames) - 1, first, columns - 1);
                    RenderWindow(rangeStart + center - n / 2, first, last);
                    if (center == rangeFrames - 1) break;
                }
                FlushBatch();
            }
            finally { ArrayPool<double>.Shared.Return(real); ArrayPool<double>.Shared.Return(imag); }
            ct.ThrowIfCancellationRequested();
            ReportProgress(rangeEnd);
            // Levels were merged as power because the order is the same as dB and the logarithm is
            // only needed once per pixel rather than once per bin per window.
            double peak = double.NegativeInfinity;
            for (int i = 0; i < levels.Length; i++)
            {
                float level = levels[i] > 0 ? (float)(10 * Math.Log10(levels[i])) : float.NegativeInfinity;
                levels[i] = level;
                if (level > peak) peak = level;
            }
            return new SpectrogramData(Paint(levels, options.FloorDb, options.CeilingDb, options.Colormap, ct), columns, height, axis with
            {
                PeakMagnitudeDb = peak,
                TotalFrames = observedEnd ?? totalFrames,
                FrameCount = (observedEnd ?? rangeEnd) - rangeStart,
                LastCenterFrame = Math.Min(axis.LastCenterFrame, (observedEnd ?? rangeEnd) - 1)
            })
            { LevelsDb = options.RetainLevels ? levels : null };
        }

        /// <summary>One window's samples and scratch space while its batch waits for the FFT threads.</summary>
        private sealed class WindowSlot(int samples, int n, int bins)
        {
            public readonly float[] Audio = new float[samples];
            public readonly double[] Real = new double[n / 2], Imag = new double[n / 2];
            public readonly float[] Power = new float[bins];
            public int FirstColumn, LastColumn;
            public long EndFrame;
        }

        /// <summary>
        /// Mixes interleaved audio down to the chosen channel and applies the window, with even samples
        /// going to real and odd samples to imag for <see cref="RealFftPower"/>.
        /// </summary>
        private static void LoadWindow(float[] audio, int channels, SpectrogramChannel channel, double[] window, double[] real, double[] imag, int n)
        {
            double finiteCheck = 0;
            for (int i = 0, frame = 0; i < n; i++, frame += channels)
            {
                double value;
                if (channels == 1) value = audio[frame];
                else if (channel == SpectrogramChannel.Left) value = audio[frame];
                else if (channel == SpectrogramChannel.Right) value = audio[frame + 1];
                else if (channel == SpectrogramChannel.Difference) value = (double)audio[frame] - audio[frame + 1];
                else if (channels == 2) value = ((double)audio[frame] + audio[frame + 1]) / 2;
                else
                {
                    value = 0;
                    for (int ch = 0; ch < channels; ch++) value += audio[frame + ch];
                    value /= channels;
                }
                // Stays 0 for finite samples and turns NaN for the first infinity or NaN.
                finiteCheck += value * 0;
                if ((i & 1) == 0) real[i >> 1] = value * window[i];
                else imag[i >> 1] = value * window[i];
            }
            if (finiteCheck != 0) throw new InvalidDataException("The audio contains non-finite samples.");
        }

        private static void MergeRows(float[] power, int[] lowBins, int[] highBins, float[] blendWeights,
            float[] levels, int columns, int firstColumn, int lastColumn)
        {
            for (int row = 0; row < lowBins.Length; row++)
            {
                float value;
                int low = lowBins[row];
                if (blendWeights[row] >= 0) value = power[low] + (power[low + 1] - power[low]) * blendWeights[row];
                else
                {
                    value = power[low];
                    for (int bin = low + 1, high = highBins[row]; bin <= high; bin++)
                        if (power[bin] > value) value = power[bin];
                }
                int offset = row * columns;
                for (int col = offset + firstColumn, end = offset + lastColumn; col <= end; col++)
                    if (value > levels[col]) levels[col] = value;
            }
        }

        private static void ValidateRange(double floorDb, double ceilingDb)
        {
            if (!double.IsFinite(floorDb) || !double.IsFinite(ceilingDb) || ceilingDb <= floorDb)
                throw new ArgumentOutOfRangeException(nameof(floorDb), "The spectrogram level range is empty.");
        }

        private static byte[] Paint(float[] levels, double floorDb, double ceilingDb, SpectrogramColormap colormap, CancellationToken ct)
        {
            ValidateRange(floorDb, ceilingDb);
            byte[] table = ColorTables.GetOrAdd(colormap, map =>
            {
                var entries = new byte[ColorTableSize * 3];
                for (int i = 0; i < ColorTableSize; i++)
                {
                    var color = MapColor(i / (double)(ColorTableSize - 1), map);
                    entries[i * 3] = color.R; entries[i * 3 + 1] = color.G; entries[i * 3 + 2] = color.B;
                }
                return entries;
            });
            double scale = (ColorTableSize - 1) / (ceilingDb - floorDb);
            byte[] pixels = new byte[checked(levels.Length * 3)];
            for (int i = 0; i < levels.Length; i++)
            {
                if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                double position = (levels[i] - floorDb) * scale;
                int entry = position <= 0 ? 0 : position >= ColorTableSize - 1 ? ColorTableSize - 1 : (int)(position + .5);
                pixels[i * 3] = table[entry * 3]; pixels[i * 3 + 1] = table[entry * 3 + 1]; pixels[i * 3 + 2] = table[entry * 3 + 2];
            }
            return pixels;
        }

        private static int ReadSamples(ISampleProvider samples, float[] buffer, int offset, int count, CancellationToken ct)
        {
            int total = 0;
            while (total < count)
            {
                ct.ThrowIfCancellationRequested();
                int read = samples.Read(buffer, offset + total, count - total);
                if (read == 0) break;
                total += read;
            }
            return total;
        }

        private static double[] CreateWindow(int n, bool highFidelity)
            => BuildWindow(n, highFidelity ? SpectrogramWindowFunction.BlackmanHarris : SpectrogramWindowFunction.Hann);

        private static readonly Dictionary<(int Size, SpectrogramWindowFunction Function), double[]> WindowCache = new();

        private static double[] BuildWindow(int n, SpectrogramWindowFunction function)
        {
            lock (WindowCache)
            {
                var key = (n, function);
                if (WindowCache.TryGetValue(key, out var window)) return window;
                if (WindowCache.Count == 12) WindowCache.Clear();
                return WindowCache[key] = CalculateWindow(n, function);
            }
        }

        private static double[] CalculateWindow(int n, SpectrogramWindowFunction function)
        {
            var window = new double[n];
            double kaiserScale = BesselI0(KaiserBeta);
            for (int i = 0; i < n; i++)
            {
                double x = 2 * Math.PI * i / (n - 1);
                switch (function)
                {
                    case SpectrogramWindowFunction.BlackmanHarris:
                        window[i] = 0.35875 - 0.48829 * Math.Cos(x) + 0.14128 * Math.Cos(2 * x) - 0.01168 * Math.Cos(3 * x);
                        break;
                    case SpectrogramWindowFunction.Hann:
                        window[i] = .5 * (1 - Math.Cos(x));
                        break;
                    default:
                        double position = 2.0 * i / (n - 1) - 1;
                        window[i] = BesselI0(KaiserBeta * Math.Sqrt(Math.Max(0, 1 - position * position))) / kaiserScale;
                        break;
                }
            }
            return window;
        }

        /// <summary>Modified Bessel function of the first kind, order zero, by its power series.</summary>
        private static double BesselI0(double x)
        {
            double sum = 1, term = 1, quarterSquare = x * x / 4;
            for (int k = 1; term > sum * 1e-17; k++)
            {
                term *= quarterSquare / (k * (double)k);
                sum += term;
            }
            return sum;
        }

        public static (byte R, byte G, byte B) GetColor(double relativeLevel, bool magmaColormap = false)
            => MapColor(relativeLevel, magmaColormap ? SpectrogramColormap.Magma : SpectrogramColormap.Default);

        public static (byte R, byte G, byte B) GetColor(double relativeLevel, SpectrogramColormap colormap)
            => MapColor(relativeLevel, colormap);

#if !CROSS_PLATFORM
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<BitmapSource, SpectrogramMetadata> BitmapMetadata = new();
        public static SpectrogramMetadata? GetMetadata(BitmapSource bitmap) => BitmapMetadata.TryGetValue(bitmap, out var metadata) ? metadata : null;

        public static BitmapSource GenerateChecked(string filePath, int width = 1200, int height = 400,
            bool linearScale = false, SpectrogramChannel channel = SpectrogramChannel.Mono, double endZoomSeconds = 0,
            bool highFidelity = false, bool magmaColormap = false, CancellationToken ct = default)
            => GenerateChecked(filePath, OptionsFor(magmaColormap), width, height, linearScale, channel, endZoomSeconds, highFidelity, ct);

        public static BitmapSource GenerateChecked(string filePath, SpectrogramOptions options, int width = 1200, int height = 400,
            bool linearScale = false, SpectrogramChannel channel = SpectrogramChannel.Mono, double endZoomSeconds = 0,
            bool highFidelity = false, CancellationToken ct = default)
            => ToBitmap(GenerateData(filePath, options, width, height, linearScale, channel, endZoomSeconds, highFidelity, ct));

        /// <summary>Wraps a render in a frozen bitmap that <see cref="GetMetadata"/> can describe.</summary>
        public static BitmapSource ToBitmap(SpectrogramData data)
        {
            var bitmap = BitmapSource.Create(data.Width, data.Height, 96, 96, PixelFormats.Rgb24, null, data.Pixels, data.Width * 3);
            bitmap.Freeze();
            BitmapMetadata.Add(bitmap, data.Metadata);
            return bitmap;
        }

        public static BitmapSource? Generate(string filePath, int width = 1200, int height = 400,
            bool linearScale = false, SpectrogramChannel channel = SpectrogramChannel.Mono, double endZoomSeconds = 0,
            bool highFidelity = false, bool magmaColormap = false, CancellationToken ct = default)
        {
            try { return GenerateChecked(filePath, width, height, linearScale, channel, endZoomSeconds, highFidelity, magmaColormap, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { System.Diagnostics.Debug.WriteLine($"[SpectrogramGenerator] {ex}"); return null; }
        }
#endif


        private static (byte R, byte G, byte B) MapColor(double t, SpectrogramColormap colormap)
        {
            t = Math.Clamp(t, 0, 1);

            var (colors, pos) = colormap switch
            {
                SpectrogramColormap.Magma => (MagmaColors, MagmaPos),
                SpectrogramColormap.Inferno => (InfernoColors, TenthPos),
                SpectrogramColormap.Viridis => (ViridisColors, TenthPos),
                SpectrogramColormap.Grayscale => (GrayscaleColors, GrayscalePos),
                _ => (GradientColors, GradientPos)
            };

            for (int i = 0; i < pos.Length - 1; i++)
            {
                if (t <= pos[i + 1])
                {
                    double seg = (t - pos[i]) / (pos[i + 1] - pos[i]);
                    seg = Math.Clamp(seg, 0, 1);

                    var c0 = colors[i];
                    var c1 = colors[i + 1];
                    return (
                        (byte)(c0.R + (c1.R - c0.R) * seg),
                        (byte)(c0.G + (c1.G - c0.G) * seg),
                        (byte)(c0.B + (c1.B - c0.B) * seg)
                    );
                }
            }

            var last = colors[^1];
            return (last.R, last.G, last.B);
        }

        // ═══════════════════════════════════════════════════════
        //  FFT (Cooley-Tukey radix-2, forward only)
        // ═══════════════════════════════════════════════════════

        /// <summary>
        /// In-place radix-2 FFT over the first <paramref name="n"/> elements. <paramref name="n"/>
        /// is explicit rather than taken from real.Length because the buffers come from
        /// ArrayPool.Rent, which guarantees only *at least* the requested size — using .Length
        /// would run the transform over uncleared tail garbage with a non-power-of-two length,
        /// which ReverseBits silently turns into a wrong result instead of an exception.
        /// </summary>
        private static readonly ConcurrentDictionary<int, (double[] Cos, double[] Sin, int[] Reversed)> Twiddles = new();

        private static (double[] Cos, double[] Sin, int[] Reversed) TwiddlesFor(int n) => Twiddles.GetOrAdd(n, size =>
        {
            var cos = new double[size / 2];
            var sin = new double[size / 2];
            for (int i = 0; i < cos.Length; i++)
            { double angle = -2 * Math.PI * i / size; cos[i] = Math.Cos(angle); sin[i] = Math.Sin(angle); }
            int bits = (int)Math.Log2(size);
            var reversed = new int[size];
            for (int i = 0; i < size; i++) reversed[i] = ReverseBits(i, bits);
            return (cos, sin, reversed);
        });

        /// <summary>
        /// Power spectrum of n real samples using one complex FFT of length n/2, which is about half the
        /// work of transforming them directly. On entry real and imag hold the even and odd samples; both
        /// are overwritten. Bins 0 to n/2 are scaled by <paramref name="scale"/>, and DC and Nyquist by a
        /// quarter of it because they have no mirrored half.
        /// </summary>
        private static void RealFftPower(double[] real, double[] imag, int n, float[] power, double scale)
        {
            int half = n / 2;
            FFT(real, imag, half);
            var (cos, sin, _) = TwiddlesFor(n);
            for (int k = 1; k < half; k++)
            {
                int mirror = half - k;
                double evenRe = (real[k] + real[mirror]) / 2, evenIm = (imag[k] - imag[mirror]) / 2;
                double oddRe = (imag[k] + imag[mirror]) / 2, oddIm = (real[mirror] - real[k]) / 2;
                double re = evenRe + oddRe * cos[k] - oddIm * sin[k];
                double im = evenIm + oddRe * sin[k] + oddIm * cos[k];
                power[k] = (float)((re * re + im * im) * scale);
            }
            double dc = real[0] + imag[0], nyquist = real[0] - imag[0];
            power[0] = (float)(dc * dc * scale * .25);
            power[half] = (float)(nyquist * nyquist * scale * .25);
        }

        private static void FFT(double[] real, double[] imag, int n)
        {
            if (n < 2 || (n & (n - 1)) != 0 || real.Length < n || imag.Length < n)
                throw new ArgumentOutOfRangeException(nameof(n));
            var (twiddleCos, twiddleSin, reversed) = TwiddlesFor(n);

            for (int i = 0; i < n; i++)
            {
                int j = reversed[i];
                if (j > i)
                {
                    (real[i], real[j]) = (real[j], real[i]);
                    (imag[i], imag[j]) = (imag[j], imag[i]);
                }
            }

            for (int size = 2; size <= n; size *= 2)
            {
                int half = size / 2;
                int step = n / size;

                for (int i = 0; i < n; i += size)
                {
                    for (int j = 0; j < half; j++)
                    {
                        double cos = twiddleCos[step * j];
                        double sin = twiddleSin[step * j];
                        int e = i + j, o = i + j + half;
                        double tr = real[o] * cos - imag[o] * sin;
                        double ti = real[o] * sin + imag[o] * cos;
                        real[o] = real[e] - tr;
                        imag[o] = imag[e] - ti;
                        real[e] += tr;
                        imag[e] += ti;
                    }
                }
            }
        }

        private static int ReverseBits(int v, int bits)
        {
            int r = 0;
            for (int i = 0; i < bits; i++) { r = (r << 1) | (v & 1); v >>= 1; }
            return r;
        }
    }
}
