using AudioQualityChecker.Abstractions;

namespace AudioQualityChecker.Services;

/// <summary>How much scan time a check adds. Derived from <see cref="AnalysisCostTable"/> weights.</summary>
public enum CostTier
{
    /// <summary>Barely moves scan time.</summary>
    Quick,
    /// <summary>Noticeable on a big library.</summary>
    Moderate,
    /// <summary>Several times the cost of the always-on analysis.</summary>
    Slow,
    /// <summary>Reads every file end to end with strict checks.</summary>
    VerySlow,
    /// <summary>Depends on what is installed, so no honest single figure exists.</summary>
    Varies
}

/// <param name="Key">The same key the setup screen and the Analysis settings use for the check.</param>
/// <param name="SecondsPerAudioMinute">
/// Measured extra work per minute of audio on one worker, or null when it was not measured.
/// </param>
public sealed record CheckCost(string Key, string Label, CostTier Tier, double? SecondsPerAudioMinute, bool FullFilePass, string Note);

/// <param name="IncludesUnmeasured">True when an enabled check has no measured cost, so the figure is a lower bound.</param>
public sealed record ScanEstimate(TimeSpan Duration, bool IncludesUnmeasured);

/// <summary>
/// What each optional check costs, so the app can say so before a long scan. The weights are
/// measurements, not guesses: the real command-line scan path, one worker, nine lossless and AAC
/// files totalling 17.3 minutes of audio, each check switched on alone over the same baseline.
/// They come from a Debug build, which makes them an upper bound for the shipped app; ratios
/// between checks are what the tiers rest on. They describe one machine and one mix of files.
///
/// The local AI models are not given a figure: the detector pack on the measuring machine failed
/// its own file verification, so no model ran and nothing about model inference time was observed.
/// </summary>
public static class AnalysisCostTable
{
    /// <summary>Always-on analysis (decode, tags, spectrum, cutoff) with every optional check off.</summary>
    public const double BaseSecondsPerAudioMinute = 0.2;

    /// <summary>
    /// The full-file pass behind silence, dynamic range, true peak, LUFS and 8D is shared, so a
    /// second check that needs it costs less than its stand-alone figure.
    /// </summary>
    public const double SharedFullPassSecondsPerAudioMinute = 0.11;

    /// <summary>Offer to skip checks only when a scan is expected to run at least this long.</summary>
    public static readonly TimeSpan OfferThreshold = TimeSpan.FromMinutes(5);

    /// <summary>...and only when skipping saves at least this share of the time.</summary>
    public const double MinimumSavingShare = 0.3;

    /// <summary>Typical track length used when the real lengths are not known yet.</summary>
    public const double TypicalTrackMinutes = 3.5;

    public static CostTier TierFor(double secondsPerAudioMinute) => secondsPerAudioMinute switch
    {
        < 0.25 => CostTier.Quick,
        < 0.75 => CostTier.Moderate,
        < 1.4 => CostTier.Slow,
        _ => CostTier.VerySlow
    };

    public static string TierLabel(CostTier tier) => tier switch
    {
        CostTier.Quick => "Quick",
        CostTier.Moderate => "Moderate",
        CostTier.Slow => "Slow",
        CostTier.VerySlow => "Very slow",
        _ => "Varies"
    };

    private static CheckCost Measured(string key, string label, double seconds, bool fullPass, string note) =>
        new(key, label, TierFor(seconds), seconds, fullPass, note);

    public static readonly IReadOnlyList<CheckCost> All = new CheckCost[]
    {
        Measured("Clipping", "Clipping", 0.01, false, "Counts samples at the digital limit."),
        Measured("Fake Stereo", "Fake stereo", 0.01, false, "Compares the two channels."),
        Measured("MQA", "MQA signaling", 0.01, false, "Looks for MQA signaling."),
        Measured("Resolution", "Bit depth and hi-res", 0.02, false, "Too small to tell apart from run-to-run noise."),
        Measured("HDCD", "HDCD", 0.05, false, "Runs FFmpeg's HDCD filter on 16-bit CD-format files."),
        Measured("Silence", "Silence and gaps", 0.15, true, "Needs a pass over the whole file."),
        Measured("DR", "Dynamic range", 0.15, true, "Needs a pass over the whole file."),
        Measured("8D", "8D mix", 0.13, true, "Needs a pass over the whole file."),
        Measured("Experimental AI", "Experimental spectral AI", 0.15, false, "Spectral heuristics only; no models."),
        Measured("LUFS", "Integrated loudness (LUFS)", 0.38, true, "Needs a pass over the whole file."),
        Measured("True Peak", "True peak", 0.58, true, "Oversamples the whole file."),
        Measured("BPM", "BPM", 1.09, false, "Estimates tempo from the audio."),
        Measured("MDCT", "Deep transcode check (MDCT)", 1.2, false, "Runs on eligible lossless files only."),
        Measured("Integrity", "Deep integrity verification", 1.5, false, "Reads every file from start to finish."),
        Measured("Defects", "Audio defects", 1.8, false, "Scans the decoded waveform for defects."),
        new("AI", "Local AI provenance and watermarks", CostTier.Varies, null, false,
            "Depends on the models installed and the scan mode."),
    };

    public static CheckCost? Find(string key) =>
        All.FirstOrDefault(check => string.Equals(check.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>The checks the settings switch on, in table order.</summary>
    public static IReadOnlyList<CheckCost> Enabled(IAnalysisSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        bool IsOn(string key) => key switch
        {
            "Clipping" => settings.EnableClippingDetection,
            "Fake Stereo" => settings.EnableFakeStereoDetection,
            "MQA" => settings.EnableMqaDetection,
            "Resolution" => settings.EnableBitDepthAnalysis,
            "HDCD" => settings.EnableHdcdDetection,
            "Silence" => settings.EnableSilenceDetection,
            "DR" => settings.EnableDynamicRange,
            "8D" => settings.Enable8DDetection,
            "Experimental AI" => settings.EnableExperimentalAi,
            "LUFS" => settings.EnableLufs,
            "True Peak" => settings.EnableTruePeak,
            "BPM" => settings.EnableBpmDetection,
            "MDCT" => settings.EnableMdctAlignmentCheck,
            "Integrity" => settings.EnableIntegrityVerification,
            "Defects" => settings.EnableAudioDefects,
            "AI" => settings.EnableDefaultAiDetection,
            _ => false
        };
        return All.Where(check => IsOn(check.Key)).ToArray();
    }

    /// <summary>Checks that skipping would speed the scan up: everything above the Quick tier.</summary>
    public static IReadOnlyList<CheckCost> Skippable(IAnalysisSettings settings) =>
        Enabled(settings).Where(check => check.Tier != CostTier.Quick).ToArray();

    /// <summary>
    /// A copy of the settings with every non-Quick check off. Saved settings are not touched; this
    /// is for one scan. The checks it leaves on are the ones that cost almost nothing.
    /// </summary>
    public static AnalysisSettingsSnapshot WithoutSlowChecks(AnalysisSettingsSnapshot settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var skipped = Skippable(settings).Select(check => check.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return settings with
        {
            EnableLufs = settings.EnableLufs && !skipped.Contains("LUFS"),
            EnableTruePeak = settings.EnableTruePeak && !skipped.Contains("True Peak"),
            EnableBpmDetection = settings.EnableBpmDetection && !skipped.Contains("BPM"),
            EnableMdctAlignmentCheck = settings.EnableMdctAlignmentCheck && !skipped.Contains("MDCT"),
            EnableIntegrityVerification = settings.EnableIntegrityVerification && !skipped.Contains("Integrity"),
            EnableAudioDefects = settings.EnableAudioDefects && !skipped.Contains("Defects"),
            EnableDefaultAiDetection = settings.EnableDefaultAiDetection && !skipped.Contains("AI"),
        };
    }

    /// <summary>
    /// Rough scan time: work per audio minute summed over the enabled checks, spread across the
    /// workers. Scans are processor-bound, so this divides by the worker count; real scans also
    /// pay for disk, antivirus and the memory limit, which is why callers present it as a rough
    /// figure rather than a promise.
    /// </summary>
    public static ScanEstimate Estimate(int fileCount, IAnalysisSettings settings, int workers,
        double averageTrackMinutes = TypicalTrackMinutes)
    {
        if (fileCount <= 0) return new(TimeSpan.Zero, false);
        var enabled = Enabled(settings);
        double perMinute = BaseSecondsPerAudioMinute;
        int fullPassChecks = 0;
        bool unmeasured = false;
        foreach (var check in enabled)
        {
            if (check.SecondsPerAudioMinute is not { } seconds) { unmeasured = true; continue; }
            perMinute += seconds;
            if (check.FullFilePass) fullPassChecks++;
        }
        if (fullPassChecks > 1) perMinute -= SharedFullPassSecondsPerAudioMinute * (fullPassChecks - 1);
        double totalSeconds = perMinute * averageTrackMinutes * fileCount / Math.Max(1, workers);
        return new(TimeSpan.FromSeconds(totalSeconds), unmeasured);
    }

    /// <summary>True when the scan is long enough, and skipping saves enough, to be worth asking about.</summary>
    public static bool ShouldOfferSkip(int fileCount, AnalysisSettingsSnapshot settings, int workers)
    {
        if (Skippable(settings).Count == 0) return false;
        var full = Estimate(fileCount, settings, workers);
        if (full.Duration < OfferThreshold) return false;
        var reduced = Estimate(fileCount, WithoutSlowChecks(settings), workers);
        return (full.Duration - reduced.Duration).TotalSeconds >= full.Duration.TotalSeconds * MinimumSavingShare;
    }

    /// <summary>Plain wording for a rough duration.</summary>
    public static string Describe(TimeSpan duration)
    {
        double minutes = duration.TotalMinutes;
        if (minutes < 1) return "under a minute";
        if (minutes < 1.5) return "about a minute";
        if (minutes < 10) return $"about {Math.Round(minutes):0} minutes";
        if (minutes < 90) return $"about {Math.Round(minutes / 5) * 5:0} minutes";
        double hours = Math.Round(duration.TotalHours * 2) / 2;
        return hours == 1 ? "about 1 hour" : $"about {hours.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} hours";
    }
}
