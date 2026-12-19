using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using AudioQualityChecker.Abstractions;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// The analysis settings the desktop app saves in options.txt, applied on top of a baseline
    /// snapshot so the CLI scans with the same checks the GUI uses. Key spelling and parsing match
    /// the WPF loader (ThemeManager.Persistence). Upload-based detectors (COSMIC, OpenAI provenance,
    /// Resemble) are deliberately not shared: the CLI asks for those per run.
    /// </summary>
    public static class SharedAnalysisPreferences
    {
        /// <summary>The options.txt keys this class reads.</summary>
        public static IReadOnlyList<string> Keys { get; } = new[]
        {
            "IntegrityVerificationEnabled", "BpmDetectionEnabled", "ExperimentalAiDetection",
            "SilenceDetectionEnabled", "FakeStereoDetectionEnabled", "DynamicRangeEnabled",
            "TruePeakEnabled", "LufsEnabled", "ClippingDetectionEnabled", "MqaDetectionEnabled",
            "BitDepthAnalysisEnabled", "HdcdDetectionEnabled", "EightDDetectionEnabled",
            "DefaultAiDetectionEnabled", "LocalAiDefaultOffMigrated", "AiDetectionMode",
            "AlwaysFullAnalysis", "FrequencyCutoffAllowEnabled", "FrequencyCutoffAllowHz",
            "MdctAlignmentCheckEnabled", "FlagHiResUpsamplingAsFake", HiResDefaultOnMarker,
            "SilenceMinGapEnabled", "SilenceMinGapSeconds", "SilenceSkipEdgesEnabled", "SilenceSkipEdgeSeconds",
            "ExportFormat",
        };

        /// <summary>Written next to FlagHiResUpsamplingAsFake once the setting defaults to on.</summary>
        public const string HiResDefaultOnMarker = "HiResUpsamplingDefaultOnMigrated";

        /// <summary>
        /// Resolves "Flag likely hi-res upsampling as FAKE". Builds from before the default changed wrote
        /// False whether or not anyone chose it, so a saved value only counts when the marker is present.
        /// </summary>
        public static bool HiResUpsamplingAsFake(IReadOnlyDictionary<string, string> values, bool fallback = true)
            => values.TryGetValue(HiResDefaultOnMarker, out var marker) && OptionsBool.Parse(marker, false)
                ? OptionsBool.Parse(values.TryGetValue("FlagHiResUpsamplingAsFake", out var saved) ? saved : null, fallback)
                : fallback;

        private static readonly string[] ExportFormats = { "csv", "txt", "pdf", "xlsx", "docx" };

        /// <summary>Reads options.txt into key/value pairs (last occurrence wins, like the WPF loader).</summary>
        public static IReadOnlyDictionary<string, string> Read(string optionsPath)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                if (!File.Exists(optionsPath)) return values;
                foreach (string line in File.ReadLines(optionsPath))
                {
                    int separator = line.IndexOf('=');
                    if (separator > 0) values[line[..separator].Trim()] = line[(separator + 1)..].Trim();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return values;
        }

        /// <summary>The saved export format, or null when none (or an unknown one) is saved.</summary>
        public static string? ExportFormat(IReadOnlyDictionary<string, string> values) =>
            values.TryGetValue("ExportFormat", out var format) && Array.IndexOf(ExportFormats, format) >= 0 ? format : null;

        /// <summary>Returns <paramref name="baseline"/> with every saved analysis setting applied.</summary>
        public static AnalysisSettingsSnapshot ApplyTo(AnalysisSettingsSnapshot baseline, IReadOnlyDictionary<string, string> values)
        {
            bool Flag(string key, bool current) => values.TryGetValue(key, out var v) ? OptionsBool.Parse(v, current) : current;
            double Seconds(string key, double current) =>
                values.TryGetValue(key, out var v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 ? d : current;

            var mode = baseline.AiDetectionMode;
            if (values.TryGetValue("AiDetectionMode", out var modeText) && Enum.TryParse<AiDetectionMode>(modeText, true, out var parsedMode))
                mode = parsedMode;
            int cutoffHz = baseline.FrequencyCutoffAllowHz;
            if (values.TryGetValue("FrequencyCutoffAllowHz", out var hzText)
                && int.TryParse(hzText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hz) && hz > 0)
                cutoffHz = hz;

            // The desktop app turns saved local AI detection off until the user has opted in again
            // under the current defaults (LocalAiDefaultOffMigrated). Follow the same rule.
            bool defaultAi = Flag("LocalAiDefaultOffMigrated", false)
                ? Flag("DefaultAiDetectionEnabled", baseline.EnableDefaultAiDetection)
                : baseline.EnableDefaultAiDetection;

            var silence = baseline.Silence;
            return baseline with
            {
                EnableIntegrityVerification = Flag("IntegrityVerificationEnabled", baseline.EnableIntegrityVerification),
                EnableBpmDetection = Flag("BpmDetectionEnabled", baseline.EnableBpmDetection),
                EnableExperimentalAi = Flag("ExperimentalAiDetection", baseline.EnableExperimentalAi),
                EnableSilenceDetection = Flag("SilenceDetectionEnabled", baseline.EnableSilenceDetection),
                EnableFakeStereoDetection = Flag("FakeStereoDetectionEnabled", baseline.EnableFakeStereoDetection),
                EnableDynamicRange = Flag("DynamicRangeEnabled", baseline.EnableDynamicRange),
                EnableTruePeak = Flag("TruePeakEnabled", baseline.EnableTruePeak),
                EnableLufs = Flag("LufsEnabled", baseline.EnableLufs),
                EnableClippingDetection = Flag("ClippingDetectionEnabled", baseline.EnableClippingDetection),
                EnableMqaDetection = Flag("MqaDetectionEnabled", baseline.EnableMqaDetection),
                EnableBitDepthAnalysis = Flag("BitDepthAnalysisEnabled", baseline.EnableBitDepthAnalysis),
                EnableHdcdDetection = Flag("HdcdDetectionEnabled", baseline.EnableHdcdDetection),
                Enable8DDetection = Flag("EightDDetectionEnabled", baseline.Enable8DDetection),
                EnableDefaultAiDetection = defaultAi,
                AiDetectionMode = mode,
                AlwaysFullAnalysis = Flag("AlwaysFullAnalysis", baseline.AlwaysFullAnalysis),
                FrequencyCutoffAllowEnabled = Flag("FrequencyCutoffAllowEnabled", baseline.FrequencyCutoffAllowEnabled),
                FrequencyCutoffAllowHz = cutoffHz,
                EnableMdctAlignmentCheck = Flag("MdctAlignmentCheckEnabled", baseline.EnableMdctAlignmentCheck),
                FlagHiResUpsamplingAsFake = HiResUpsamplingAsFake(values, baseline.FlagHiResUpsamplingAsFake),
                Silence = new SilenceSettings(
                    Flag("SilenceMinGapEnabled", silence.MinGapEnabled),
                    Seconds("SilenceMinGapSeconds", silence.MinGapSeconds),
                    Flag("SilenceSkipEdgesEnabled", silence.SkipEdgesEnabled),
                    Seconds("SilenceSkipEdgeSeconds", silence.SkipEdgeSeconds)),
            };
        }
    }
}
