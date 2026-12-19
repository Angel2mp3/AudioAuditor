using System.Collections.Generic;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioQualityChecker.Abstractions;

public enum PlaybackCrossfadeCurve
{
    Linear,
    EqualPower,
    Natural,
    Sequential,
    SmoothStep,
    FastFade,
    SlowBlend
}

public enum PlaybackLoopMode
{
    Off,
    All,
    One
}

public readonly record struct AppColor(byte A, byte R, byte G, byte B);

public sealed record PlaybarPalette(
    AppColor BackgroundColor,
    IReadOnlyList<AppColor> ProgressGradient,
    double AnimationSpeed);

public sealed record SilenceSettings(
    bool MinGapEnabled,
    double MinGapSeconds,
    bool SkipEdgesEnabled,
    double SkipEdgeSeconds);

public interface IAppearanceSettings
{
    string CurrentTheme { get; }
    string CurrentPlaybarTheme { get; }
    PlaybarPalette GetPlaybarPalette();
}

public interface IPlaybackSettings
{
    bool CrossfadeEnabled { get; }
    int CrossfadeDurationSeconds { get; }
    PlaybackCrossfadeCurve CrossfadeCurve { get; }
    bool CrossfadeOnManualSkip { get; }
    bool GaplessEnabled { get; }
    bool AudioNormalization { get; }
    bool EqualizerEnabled { get; }
    IReadOnlyList<float> EqualizerGains { get; }
    bool SpatialAudioEnabled { get; }
    /// <summary>Crossfeed level: 0 Light, 1 Medium, 2 Strong.</summary>
    int SpatialAudioStrength => 1;
    PlaybackLoopMode LoopMode { get; }
}

public interface IAnalysisSettings
{
    bool EnableAudioDefects => false;
    AudioDefectSensitivity AudioDefectSensitivity => AudioDefectSensitivity.Conservative;
    bool EnableIntegrityVerification => false;
    bool EnableBpmDetection { get; }
    bool EnableExperimentalAi { get; }
    bool EnableSilenceDetection { get; }
    bool EnableFakeStereoDetection { get; }
    bool EnableDynamicRange { get; }
    bool EnableTruePeak { get; }
    bool EnableLufs { get; }
    bool EnableClippingDetection { get; }
    bool EnableMqaDetection { get; }
    /// <summary>Measures how many declared bits and how much of a high sample rate carry audio.</summary>
    bool EnableBitDepthAnalysis => AudioAnalyzer.EnableBitDepthAnalysis;
    /// <summary>Runs FFmpeg's HDCD decoder in detect-only mode over 16-bit CD-format files.</summary>
    bool EnableHdcdDetection => AudioAnalyzer.EnableHdcdDetection;
    /// <summary>Detects "8D" mixes: a stereo image circling the listener. Needs a full-file pass.</summary>
    bool Enable8DDetection => AudioAnalyzer.Enable8DDetection;
    bool EnableDefaultAiDetection { get; }
    // Preserve the process default for implementations predating explicit AI mode settings.
    AiDetectionMode AiDetectionMode => AudioAnalyzer.DefaultAiDetectionMode;
    bool AlwaysFullAnalysis { get; }
    bool FrequencyCutoffAllowEnabled { get; }
    int FrequencyCutoffAllowHz { get; }
    /// <summary>
    /// Treats a steep standard-source wall in hi-res audio as Fake. False here matches a bare
    /// AnalysisSettingsSnapshot; the app and CLI settings forward the user's choice (on by default).
    /// </summary>
    bool FlagHiResUpsamplingAsFake => false;
    SilenceSettings Silence { get; }

    /// <summary>
    /// Opt-in MDCT frame-alignment check — the only test that can see a lossy source whose encoder
    /// ran with its lowpass disabled, since it reads quantisation structure rather than the spectrum.
    ///
    /// Default false, and defaulted here rather than declared abstract so the Avalonia port and the
    /// test stubs keep compiling without being touched. It costs a second or so per file and is
    /// gated further at the call site, so it stays off unless asked for.
    /// </summary>
    bool EnableMdctAlignmentCheck => false;
}

public interface ICredentialStore
{
    string? GetApiKey(string service);
    void SetApiKey(string service, string? key);
}

public interface IAppDataStore
{
    bool Exists(string relativePath);
    string? ReadText(string relativePath);
    void WriteText(string relativePath, string contents);
}
