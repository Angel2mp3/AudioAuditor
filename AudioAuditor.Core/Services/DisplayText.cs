namespace AudioQualityChecker.Services;

public static class DisplayText
{
    public static string Count(int count, string singular, string? plural = null) =>
        $"{count:N0} {(count == 1 ? singular : plural ?? singular + "s")}";

    /// <summary>
    /// A level to one decimal place without a negative zero: a peak of -0.008 dB rounds to 0,
    /// and "-0.0 dB" reads like a measurement error.
    /// </summary>
    public static string Decibels(double value)
    {
        // Formatting decides the rounding, so only values that would print as -0.0 change.
        return (Math.Abs(value) < 0.05 ? 0.0 : value).ToString("F1");
    }
}
