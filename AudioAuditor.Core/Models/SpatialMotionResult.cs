using System.Globalization;
using System.Text.Json.Serialization;

namespace AudioQualityChecker.Models;

/// <summary>
/// "8D audio": a stereo mix whose sound is panned around the listener in a steady, repeating
/// circle (usually with binaural processing), as in the "8D" versions of songs on YouTube. It is
/// not a codec or an immersive format; it is detected from how the left/right balance moves.
/// </summary>
public sealed record SpatialMotionResult
{
    public bool Detected { get; set; }
    /// <summary>Repeating rotation found, but weaker or shorter than a full 8D mix.</summary>
    public bool Possible { get; set; }
    /// <summary>Seconds for one full left-right-left cycle.</summary>
    public double PeriodSeconds { get; set; }
    /// <summary>Typical left/right balance swing either side of centre, in dB.</summary>
    public double SwingDb { get; set; }
    /// <summary>Normalized autocorrelation of the balance at the rotation period (0-1).</summary>
    public double Periodicity { get; set; }
    /// <summary>Fraction of the track where the balance is moving.</summary>
    public double Coverage { get; set; }
    public string NotCheckedReason { get; set; } = "";

    [JsonIgnore]
    public string Summary => NotCheckedReason.Length > 0 ? "Not checked"
        : Detected ? $"8D ({Seconds(PeriodSeconds)} s rotation)"
        : Possible ? "Possible 8D"
        : "No";

    [JsonIgnore]
    public string Details => NotCheckedReason.Length > 0 ? NotCheckedReason
        : string.Join(Environment.NewLine,
            Detected ? "The stereo image circles the listener steadily for most of the track, the signature of an \"8D\" mix."
            : Possible ? "Part of the track pans around in a repeating circle, but not steadily enough to call it an 8D mix."
            : "No steady circling of the stereo image was found.",
            PeriodSeconds > 0 ? $"Rotation period: {Seconds(PeriodSeconds)} s" : "Rotation period: none",
            $"Left/right swing: ±{SwingDb.ToString("0.0", CultureInfo.InvariantCulture)} dB",
            $"Repetition strength: {Periodicity.ToString("0.00", CultureInfo.InvariantCulture)}",
            $"Moving for {Coverage.ToString("0%", CultureInfo.InvariantCulture)} of the track");

    private static string Seconds(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
}
