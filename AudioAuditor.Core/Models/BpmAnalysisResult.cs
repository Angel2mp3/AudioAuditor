using System.Text.Json.Serialization;

namespace AudioQualityChecker.Models;

[JsonConverter(typeof(JsonStringEnumConverter<BpmDetectionStatus>))]
public enum BpmDetectionStatus { NotChecked, Estimated, Uncertain, Unavailable, Error }

public sealed record BpmAnalysisResult(BpmDetectionStatus Status, double? Bpm = null,
    double? AlternateBpm = null, string Details = "");

[JsonConverter(typeof(JsonStringEnumConverter<AudioIntegrityStatus>))]
public enum AudioIntegrityStatus { NotChecked, Passed, Failed, Incomplete, Unavailable, Error }

public sealed record AudioIntegrityResult(AudioIntegrityStatus Status, string Checks = "", string Details = "");
