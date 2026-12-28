using System;
using System.Globalization;

namespace AudioQualityChecker.Services
{
    /// <summary>Reads the player volume (0 to 100) that every desktop build stores in <c>options.txt</c>.</summary>
    public static class OptionsVolume
    {
        /// <summary>
        /// A stored volume that cannot be read must not turn into full volume: someone who listens at
        /// 10 would be blasted at the next start. Half is audible and safe to correct from.
        /// </summary>
        public const double Unreadable = 50;

        public static double Parse(string? stored) =>
            double.TryParse(stored, NumberStyles.Float, CultureInfo.InvariantCulture, out double volume) && double.IsFinite(volume)
                ? Math.Clamp(volume, 0, 100) : Unreadable;
    }
}
