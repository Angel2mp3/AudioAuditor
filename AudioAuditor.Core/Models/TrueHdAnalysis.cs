namespace AudioQualityChecker.Models;

public sealed record TrueHdSelection(int? TrackIndex, int Presentation);

public sealed record TrueHdTrack(int Index, string Codec, string Language, string Title)
{
    public override string ToString() => $"Track {Index}: {(!string.IsNullOrEmpty(Title) ? Title : (Codec ?? "TrueHD").ToUpperInvariant())}{(!string.IsNullOrEmpty(Language) ? " (" + Language + ")" : "")}";
}

public sealed class TrueHdAnalysis
{
    public string Codec { get; set; } = "TrueHD";
    public int? TrackIndex { get; set; }
    public List<TrueHdTrack> Tracks { get; set; } = new();
    public int RequestedPresentation { get; set; } = 3;
    public int EffectivePresentation { get; set; }
    public int SampleRate { get; set; }
    public int SourceBitsPerSample { get; set; } = 24;
    public int Channels { get; set; }
    public string[] ChannelLabels { get; set; } = Array.Empty<string>();
    public long SamplesPerChannel { get; set; }
    public long EncodedBytes { get; set; }
    public long AccessUnits { get; set; }
    public bool Complete { get; set; }
    public string Conformance { get; set; } = "NotPerformed";
    public string DecodedLossless { get; set; } = "NotPerformed";
    public long LosslessChecks { get; set; }
    public long LosslessFailures { get; set; }
    public string EvolutionPrimary { get; set; } = "NotPerformed";
    public string[] ChecksNotPerformed { get; set; } = Array.Empty<string>();
    public string[] Diagnostics { get; set; } = Array.Empty<string>();
    public Dictionary<string, long> RuleCounts { get; set; } = new();
    public long SuppressedDiagnostics { get; set; }
    public bool HasAtmosMetadata { get; set; }
    public long MetadataEvents { get; set; }
    public int MaximumObjects { get; set; }
    public DolbyAudioTrack? DolbyTrack { get; set; }
    internal TrueHdAnalysis Copy()
    {
        var copy = (TrueHdAnalysis)MemberwiseClone();
        copy.Tracks = new(Tracks);
        copy.ChannelLabels = (string[])ChannelLabels.Clone();
        copy.ChecksNotPerformed = (string[])ChecksNotPerformed.Clone();
        copy.Diagnostics = (string[])Diagnostics.Clone();
        copy.RuleCounts = new(RuleCounts);
        copy.DolbyTrack = DolbyTrack?.Copy();
        return copy;
    }
    public bool CanConvert => Complete && DecodedLossless != "Failed" && LosslessFailures == 0;
    public string Summary => $"{Codec}: {(Complete ? "complete" : "incomplete")}; conformance {Conformance}; decoded lossless {DecodedLossless}";
    public string Detail => string.Join(Environment.NewLine, new[]
    {
        Summary,
        $"Presentation: requested {RequestedPresentation}, effective {EffectivePresentation}; {Channels} channels at {SampleRate} Hz.",
        $"Encoded depth: {SourceBitsPerSample} bits; decoded PCM uses 24-bit samples.",
        $"Channel labels: {string.Join(", ", ChannelLabels)}",
        $"Decoded lossless checks: {LosslessChecks}; failures: {LosslessFailures}.",
        $"Evolution primary protection: {EvolutionPrimary}.",
        DolbyTrack?.Detail ?? "Atmos: unknown; this result has no current detection evidence.",
        HasAtmosMetadata || DolbyTrack?.AtmosStatus == AtmosDetectionStatus.Present ? "PCM playback and conversion do not render Atmos objects or preserve the encoded Atmos metadata." : "",
        Complete ? "" : "Recovered audio may contain gaps. Playback uses the recovered timeline; conversion is unavailable.",
        "Checks not performed: " + (ChecksNotPerformed.Length == 0 ? "none." : string.Join(", ", ChecksNotPerformed))
    }.Concat(Diagnostics).Where(s => s.Length > 0));
}
