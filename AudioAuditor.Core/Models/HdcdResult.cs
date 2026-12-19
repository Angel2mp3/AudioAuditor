using System.Globalization;
using System.Text.Json.Serialization;

namespace AudioQualityChecker.Models;

/// <summary>Outcome of FFmpeg's HDCD decoder run in detect-only mode over a 16-bit CD-format file.</summary>
public sealed record HdcdResult
{
    public bool Detected { get; set; }
    /// <summary>FFmpeg's wording: "never enabled", "enabled intermittently", "enabled permanently" or similar.</summary>
    public string PeakExtend { get; set; } = "";
    public double MaxGainAdjustmentDb { get; set; }
    public bool TransientFilter { get; set; }
    public int DetectableErrors { get; set; }
    /// <summary>Set when the check could not run (for example, FFmpeg is not installed).</summary>
    public string NotCheckedReason { get; set; } = "";

    [JsonIgnore]
    public string Summary => NotCheckedReason.Length > 0 ? "Not checked"
        : !Detected ? "No"
        : PeakExtend.Length > 0 && !PeakExtend.StartsWith("never", StringComparison.OrdinalIgnoreCase)
            ? $"HDCD (peak extend: {PeakExtend.Replace("enabled ", "", StringComparison.OrdinalIgnoreCase)})"
            : "HDCD";

    [JsonIgnore]
    public string Details => NotCheckedReason.Length > 0 ? NotCheckedReason
        : !Detected ? "No HDCD control codes were found."
        : string.Join(Environment.NewLine,
            "HDCD control codes were found. Decoding restores the encoded dynamic range into a 24-bit file.",
            $"Peak extend: {(PeakExtend.Length > 0 ? PeakExtend : "unknown")}",
            $"Largest gain adjustment: {MaxGainAdjustmentDb.ToString("0.0", CultureInfo.InvariantCulture)} dB",
            $"Transient filter: {(TransientFilter ? "used" : "not used")}",
            $"Detectable code errors: {DetectableErrors}");
}
