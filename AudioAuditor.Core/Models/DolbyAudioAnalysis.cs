namespace AudioQualityChecker.Models;

public enum AtmosDetectionStatus { Unknown, NotObserved, Present }
[Flags]
// DTS:X shares the Atmos status fields: both mean "object-based immersive extension signaled".
public enum AtmosEvidence { None = 0, ObjectPresentation = 1, Oamd = 2, Eac3Joc = 4, DtsX = 8, DtsXImax = 16 }

public sealed class DolbyAudioTrack
{
    public string Codec { get; set; } = "";
    public int? TrackIndex { get; set; }
    public bool DefaultTrack { get; set; }
    public int Channels { get; set; }
    public string[] ChannelLabels { get; set; } = [];
    public bool LayoutVaries { get; set; }
    public AtmosDetectionStatus AtmosStatus { get; set; }
    public AtmosEvidence Evidence { get; set; }
    public string Coverage { get; set; } = "Not checked.";
    public long OamdPayloads { get; set; }
    public int MaximumObjects { get; set; }
    public string[] AvailablePresentations { get; set; } = [];
    /// <summary>Layout wording for natively immersive codecs (IAMF, MPEG-H), e.g. "7.1.4" or "ambisonics order 3".</summary>
    public string Description { get; set; } = "";
    public DolbyAudioTrack Copy()
    {
        var copy = (DolbyAudioTrack)MemberwiseClone();
        copy.ChannelLabels = (string[])ChannelLabels.Clone();
        copy.AvailablePresentations = (string[])AvailablePresentations.Clone();
        return copy;
    }

    public string Layout
    {
        get
        {
            if (LayoutVaries) return "layout varies";
            var labels = new HashSet<string>(ChannelLabels, StringComparer.Ordinal);
            if (labels.Count == Channels && ChannelLabels.Length == Channels)
            {
                if (labels.SetEquals(["C"])) return "1.0";
                if (labels.SetEquals(["L", "R"])) return "2.0";
                if (labels.SetEquals(["L", "R", "C", "LFE", "Ls", "Rs"]) ||
                    labels.SetEquals(["L", "R", "C", "LFE", "Lb", "Rb"])) return "5.1";
                if (labels.SetEquals(["L", "R", "C", "LFE", "Ls", "Rs", "Lb", "Rb"])) return "7.1";
            }
            return Channels > 0 ? $"{Channels} ch (layout unknown)" : "layout unknown";
        }
    }

    public bool IsDts => Codec.StartsWith("DTS", StringComparison.Ordinal);
    /// <summary>IAMF and MPEG-H are immersive formats in their own right, not an extension riding on a core codec.</summary>
    public bool IsNativeImmersive => Codec.StartsWith("IAMF", StringComparison.Ordinal) || Codec.StartsWith("MPEG-H", StringComparison.Ordinal);
    public string ImmersiveName => IsNativeImmersive ? Codec : Evidence.HasFlag(AtmosEvidence.DtsXImax) ? "DTS:X IMAX Enhanced" : IsDts ? "DTS:X" : "Atmos";
    public string Display => IsNativeImmersive ? $"{Codec} {(Description.Length > 0 ? Description : Layout)}" :
        $"{Codec} {Layout}" + (AtmosStatus == AtmosDetectionStatus.Present ? " + " + ImmersiveName :
        AtmosStatus == AtmosDetectionStatus.Unknown ? $" ({ImmersiveName} unknown)" : "");
    private string EvidenceDescription => Evidence == AtmosEvidence.None ? "none" : string.Join("; ", new[]
    {
        Evidence.HasFlag(AtmosEvidence.ObjectPresentation) ? "TrueHD object presentation signaled" : "",
        Evidence.HasFlag(AtmosEvidence.Oamd) ? "object audio metadata parsed" : "",
        Evidence.HasFlag(AtmosEvidence.Eac3Joc) ? "E-AC-3 Atmos extension signaled" : "",
        Evidence.HasFlag(AtmosEvidence.DtsXImax) ? "DTS:X IMAX Enhanced extension signaled" :
            Evidence.HasFlag(AtmosEvidence.DtsX) ? "DTS:X extension signaled" : ""
    }.Where(s => s.Length > 0));
    public string Detail => IsNativeImmersive ? string.Join(Environment.NewLine, new[]
    {
        Display,
        TrackIndex is { } stream ? $"Container audio stream: {stream}." : "",
        $"Coverage: {Coverage}",
        AvailablePresentations.Length == 0 ? "" : "Mix presentations for: " + string.Join("; ", AvailablePresentations) + ".",
        $"Source signaling does not establish {Codec} rendering by the playback device."
    }.Where(s => s.Length > 0)) : string.Join(Environment.NewLine,
        Display,
        TrackIndex is { } index ? $"Container audio stream: {index}." : "Elementary audio stream.",
        $"{ImmersiveName}: {(AtmosStatus == AtmosDetectionStatus.NotObserved ? "not observed" : AtmosStatus.ToString().ToLowerInvariant())}.",
        $"Evidence: {EvidenceDescription}.",
        $"Coverage: {Coverage}",
        $"Channel labels: {(ChannelLabels.Length == 0 ? "unknown" : string.Join(", ", ChannelLabels))}.",
        AvailablePresentations.Length == 0 ? "" : "Available channel presentations: " + string.Join("; ", AvailablePresentations) + ".",
        OamdPayloads > 0 ? $"Parsed OAMD payloads: {OamdPayloads}; up to {MaximumObjects} metadata objects/signals." :
            Codec == "Dolby Digital Plus" ? "OAMD payload parsing: not performed for Dolby Digital Plus." :
            Codec is "TrueHD" or "MLP" ? "Parsed OAMD payloads: none observed." : "",
        $"Source signaling does not establish {ImmersiveName} rendering by the playback device.");
}

public sealed class DolbyAudioAnalysis
{
    // 3: IAMF and MPEG-H 3D Audio are identified.
    public const int CurrentRevision = 3;
    // Missing revisions in older reports must not become current detection evidence.
    public int DetectorRevision { get; set; }
    public List<DolbyAudioTrack> Tracks { get; set; } = [];
    public int DisplayTrack { get; set; }
    public int AudioStreamCount { get; set; }
    public string UnavailableReason { get; set; } = "";
    public bool VerifiedToolsUnavailable { get; set; }
    public DolbyAudioAnalysis Copy()
    {
        var copy = (DolbyAudioAnalysis)MemberwiseClone();
        copy.Tracks = Tracks.Select(t => t.Copy()).ToList();
        return copy;
    }
    public DolbyAudioTrack? Selected => DisplayTrack >= 0 && DisplayTrack < Tracks.Count ? Tracks[DisplayTrack] : null;
    public string Display => Selected is not { } track ? (UnavailableReason.Length > 0 ? "Surround format unknown" : "-") : DetectorRevision != CurrentRevision ?
        $"{track.Codec} ({track.ImmersiveName} unknown)" : track.Display + (AudioStreamCount > 1 && track.TrackIndex is { } index ? $" (track {index})" : "");
    public string Detail => DetectorRevision != CurrentRevision ? "Surround format evidence is outdated. Refresh this file to check its immersive format signaling." :
        string.Join(Environment.NewLine + Environment.NewLine, Tracks.Select(t => t.Detail).Append(UnavailableReason).Where(s => s.Length > 0));
}
