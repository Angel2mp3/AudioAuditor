using System.Globalization;
using System.Text.Json.Serialization;

namespace AudioQualityChecker.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AudioDefectSensitivity { Conservative, Sensitive }
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AudioDefectKind { ClickPop, Dropout, StuckSamples, RepeatedAudio, AbruptCut }
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AudioDefectStatus { NotChecked, NoSuspectedDefects, SuspectedDefects, Incomplete, Unavailable, Error }

public sealed record AudioDefectFinding
{
    public AudioDefectKind Kind { get; init; }
    public double StartSeconds { get; init; }
    public double EndSeconds { get; init; }
    public int[] Channels { get; init; } = [];
    public string Evidence { get; init; } = "";
    public bool AtFileBoundary { get; init; }
    public string Label => Kind switch
    {
        AudioDefectKind.ClickPop => "Suspected click/pop",
        AudioDefectKind.Dropout => "Suspected dropout",
        AudioDefectKind.StuckSamples => "Suspected stuck samples",
        AudioDefectKind.RepeatedAudio => "Suspected repeated audio",
        _ => "Suspected abrupt cut"
    };
    public string TimeDisplay => TimeSpan.FromSeconds(StartSeconds).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);
    public string ChannelDisplay => string.Join(", ", Channels);
    public string DurationDisplay => ((EndSeconds - StartSeconds) * 1000).ToString("0.###", CultureInfo.InvariantCulture) + " ms";
}

public sealed record AudioDefectResult
{
    public AudioDefectStatus Status { get; init; }
    public AudioDefectSensitivity Sensitivity { get; init; }
    public int DetectorRevision { get; init; } = 1;
    public int SampleRate { get; init; }
    public int ChannelCount { get; init; }
    public double CoverageSeconds { get; init; }
    public AudioDefectFinding[] Findings { get; init; } = [];
    public Dictionary<AudioDefectKind, int> Counts { get; init; } = new();
    public int OmittedEvents { get; init; }
    public string Details { get; init; } = "";
    public long SourceLength { get; init; }
    public DateTime SourceLastWriteUtc { get; init; }
    public string StreamIdentity { get; init; } = "";
    public string Summary => Status switch
    {
        AudioDefectStatus.NoSuspectedDefects => "No suspected defects",
        AudioDefectStatus.SuspectedDefects => $"{Counts.Values.Sum()} suspected",
        AudioDefectStatus.NotChecked => "Not checked",
        _ => Status.ToString()
    };
    public AudioDefectResult Copy() => this with
    {
        Findings = Findings.Select(f => f with { Channels = (int[])f.Channels.Clone() }).ToArray(),
        Counts = new(Counts)
    };
}
