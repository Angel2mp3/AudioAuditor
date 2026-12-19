using System.Globalization;
using System.Text.Json.Serialization;

namespace AudioQualityChecker.Models;

public enum BitDepthVerdict
{
    /// <summary>Not measured, silent, or the decode was not bit-exact.</summary>
    Inconclusive,
    /// <summary>Every sample leaves the low bits zero: fewer bits are used than the container declares.</summary>
    Padded,
    /// <summary>Almost every sample leaves the low 16-bit remainder zero; a handful (edits, fades) do not.</summary>
    LikelyPadded,
    /// <summary>The low bits are in use. That does not prove the original resolution.</summary>
    FullWidth,
}

public enum HiResVerdict
{
    NotApplicable,
    Inconclusive,
    /// <summary>A brick wall at 22.05 or 24 kHz inside a high-rate file.</summary>
    LikelyUpsampled,
    /// <summary>The spectrum fades out below ~24 kHz without a wall.</summary>
    NoUltrasonicContent,
    UltrasonicContent,
}

/// <summary>Measured evidence about how much of the declared bit depth and sample rate is actually used.</summary>
public sealed record ResolutionEvidence
{
    public int DeclaredBits { get; set; }
    /// <summary>Highest bit position that carries data, counted from the top. 0 when not measured.</summary>
    public int UsedBits { get; set; }
    public BitDepthVerdict BitDepth { get; set; }
    /// <summary>Share of non-zero samples whose bits below the 16-bit grid were set.</summary>
    public double LowBitSampleFraction { get; set; }
    public HiResVerdict HiRes { get; set; }
    /// <summary>Source rate the spectrum points to when <see cref="HiRes"/> is LikelyUpsampled; 0 when it could be 44.1 or 48 kHz.</summary>
    public int LikelySourceRateHz { get; set; }
    /// <summary>Steepest spectral edge above 10 kHz (high-rate files only), or 0 when none is deep enough.</summary>
    public int SpectralWallHz { get; set; }
    public double SpectralWallDropDb { get; set; }

    [JsonIgnore]
    public string Summary
    {
        get
        {
            var parts = new List<string>(2);
            switch (BitDepth)
            {
                case BitDepthVerdict.Padded: parts.Add($"{UsedBits} of {DeclaredBits} bits used"); break;
                case BitDepthVerdict.LikelyPadded: parts.Add($"~16 of {DeclaredBits} bits used"); break;
                case BitDepthVerdict.FullWidth: parts.Add($"{DeclaredBits}-bit in use"); break;
            }
            switch (HiRes)
            {
                case HiResVerdict.LikelyUpsampled:
                    parts.Add(LikelySourceRateHz > 0 ? $"likely upsampled from {Khz(LikelySourceRateHz)}" : "likely upsampled (44.1/48 kHz source)");
                    break;
                case HiResVerdict.NoUltrasonicContent: parts.Add("no content above 24 kHz"); break;
                case HiResVerdict.UltrasonicContent: parts.Add("content above 24 kHz"); break;
            }
            return parts.Count == 0 ? "-" : string.Join(", ", parts);
        }
    }

    [JsonIgnore]
    public string Details
    {
        get
        {
            var lines = new List<string>();
            switch (BitDepth)
            {
                case BitDepthVerdict.Padded:
                    lines.Add($"Every sample leaves the lowest {DeclaredBits - UsedBits} bits at zero, so only {UsedBits} of the declared {DeclaredBits} bits carry audio. This is consistent with {UsedBits}-bit audio stored in a {DeclaredBits}-bit file.");
                    break;
                case BitDepthVerdict.LikelyPadded:
                    lines.Add($"Only {LowBitSampleFraction.ToString("P3", CultureInfo.InvariantCulture)} of samples use bits below 16-bit precision. The audio is most likely 16-bit with a few processed passages (fades, edits).");
                    break;
                case BitDepthVerdict.FullWidth:
                    lines.Add($"All {DeclaredBits} bits are in use. Dither, gain changes and other processing fill the low bits, so this cannot confirm the original recording resolution.");
                    break;
                case BitDepthVerdict.Inconclusive when DeclaredBits > 16:
                    lines.Add("Bit usage could not be measured exactly for this file.");
                    break;
            }
            switch (HiRes)
            {
                case HiResVerdict.LikelyUpsampled:
                    lines.Add(LikelySourceRateHz > 0
                        ? $"The spectrum ends in a steep wall at about {Khz(SpectralWallHz)}, the limit of {Khz(LikelySourceRateHz)} audio. This points to an upsample from {Khz(LikelySourceRateHz)}."
                        : $"The spectrum ends in a steep wall at about {Khz(SpectralWallHz)}, far below this file's limit. This points to an upsample from a 44.1 or 48 kHz source; resamplers place this edge differently, so the exact source rate cannot be read from it.");
                    break;
                case HiResVerdict.NoUltrasonicContent:
                    lines.Add("There is no content above about 24 kHz. This is consistent with an upsample, but band-limited recordings and microphones produce the same picture.");
                    break;
                case HiResVerdict.UltrasonicContent:
                    lines.Add("There is content above 24 kHz. Ultrasonic noise from noise-shaping or dither looks similar, so this does not prove a high-resolution origin.");
                    break;
            }
            return string.Join(Environment.NewLine, lines);
        }
    }

    private static string Khz(int hz) => (hz / 1000.0).ToString("0.##", CultureInfo.InvariantCulture) + " kHz";
}
