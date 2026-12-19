using System.Text.Json;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

internal static class DolbyAudioService
{
    internal static bool IsCandidate(string path) => TrueHdAudio.IsRaw(path) ||
        Path.GetExtension(path).ToLowerInvariant() is ".ac3" or ".eac3" or ".ec3" or ".ac4" or ".dts" or ".dtshd" or ".mkv" or ".mka" or
            ".mp4" or ".m4a" or ".m4b" or ".m4r" or ".m2ts" or ".mts" or ".ts" or ".3gp" or ".3g2" or ".iamf" or ".mhas";

    internal static void PopulateInfo(string path, AudioFileInfo info, CancellationToken token)
    {
        if (!IsCandidate(path)) return;
        var analysis = new DolbyAudioAnalysis { DetectorRevision = DolbyAudioAnalysis.CurrentRevision };
        info.DolbyAudio = analysis;
        if (info.TrueHd?.DolbyTrack is { } native) analysis.Tracks.Add(native);
        // MPEG-H is named from its MP4 sample entry, so it is identified without the probe tools.
        if (info.CodecProfile == AudioCodecProfile.MpegH)
        {
            analysis.Tracks.Add(new DolbyAudioTrack
            {
                Codec = AudioCodecProfile.MpegH,
                Description = AudioCodecProfile.ReadMpegHLayout(path, token) is { } layout ? layout + " reference layout" : "",
                Coverage = MpegHCoverage
            });
        }
        if (TrueHdAudio.IsRaw(path))
        {
            if (analysis.Tracks.Count == 0) analysis.UnavailableReason = "The TrueHD/MLP stream could not be identified completely.";
            return;
        }
        string? probe = FfmpegToolService.FindVerifiedProbe();
        if (probe == null)
        {
            analysis.VerifiedToolsUnavailable = true;
            analysis.UnavailableReason = "Surround format detection (Dolby Digital Plus, AC-4, DTS) requires the verified extended-format tools.";
            return;
        }
        try
        {
            var detected = ProbeAsync(probe, path, token).GetAwaiter().GetResult();
            analysis.AudioStreamCount = detected.AudioStreamCount;
            bool managedMpegH = analysis.Tracks.Any(t => t.Codec == AudioCodecProfile.MpegH);
            analysis.Tracks.AddRange(detected.Tracks.Where(t => !analysis.Tracks.Any(existing => existing.TrackIndex == t.TrackIndex)
                && !(managedMpegH && t.Codec == AudioCodecProfile.MpegH)));
            if (info.TrueHd == null && analysis.Tracks.Count > 0)
            {
                int preferred = analysis.Tracks.FindIndex(t => t.DefaultTrack);
                analysis.DisplayTrack = Math.Max(0, preferred);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or System.ComponentModel.Win32Exception)
        {
            analysis.UnavailableReason = "Surround format probing was incomplete. Atmos/DTS:X status is unknown for uninspected tracks.";
        }
    }

    internal static async Task<DolbyAudioAnalysis> ProbeAsync(string verifiedProbe, string path, CancellationToken token)
    {
        string json = await ExternalMediaTool.RunAsync(verifiedProbe,
            ["-v", "error", "-protocol_whitelist", "file,pipe", "-probesize", "8388608", "-analyzeduration", "10000000",
                "-select_streams", "a", "-show_entries", "stream=index,codec_name,profile,channels,channel_layout:stream_disposition=default:format_tags",
                "-show_stream_groups", "-of", "json", Path.GetFullPath(path)], TimeSpan.FromSeconds(30), token, failOnErrorOutput: true).ConfigureAwait(false);
        return ParseProbe(json);
    }

    internal static DolbyAudioAnalysis ParseProbe(string json)
    {
        using var document = JsonDocument.Parse(json);
        var streams = document.RootElement.GetProperty("streams");
        if (streams.ValueKind != JsonValueKind.Array || streams.GetArrayLength() > 256) throw new InvalidDataException("Invalid audio stream list.");
        var result = new DolbyAudioAnalysis { DetectorRevision = DolbyAudioAnalysis.CurrentRevision, AudioStreamCount = streams.GetArrayLength() };
        var indices = new HashSet<int>();
        foreach (var stream in streams.EnumerateArray())
        {
            int index = stream.GetProperty("index").GetInt32();
            if (index < 0 || !indices.Add(index)) throw new InvalidDataException("Invalid audio stream index.");
            if (!stream.TryGetProperty("codec_name", out var codecElement) || codecElement.GetString() is not ({ } codec and ("eac3" or "truehd" or "mlp" or "ac3" or "ac4" or "dts" or "mpegh_3d_audio"))) continue;
            string profile = stream.TryGetProperty("profile", out var profileElement) ? profileElement.GetString() ?? "" : "";
            int channels = stream.TryGetProperty("channels", out var count) ? count.GetInt32() : 0;
            if (channels is < 0 or > 32) throw new InvalidDataException("Invalid audio channel count.");
            string layout = stream.TryGetProperty("channel_layout", out var channelLayout) ? channelLayout.GetString() ?? "" : "";
            var track = new DolbyAudioTrack
            {
                TrackIndex = index, Channels = channels, ChannelLabels = ProbeLabels(layout, channels),
                DefaultTrack = stream.TryGetProperty("disposition", out var disposition) && disposition.TryGetProperty("default", out var isDefault) && isDefault.GetInt32() == 1
            };
            switch (codec)
            {
                case "eac3":
                    bool atmos = profile == "Dolby Digital Plus + Dolby Atmos";
                    track.Codec = "Dolby Digital Plus";
                    track.AtmosStatus = atmos ? AtmosDetectionStatus.Present : AtmosDetectionStatus.NotObserved;
                    track.Evidence = atmos ? AtmosEvidence.Eac3Joc : AtmosEvidence.None;
                    track.Coverage = BoundedProbe;
                    break;
                case "truehd" or "mlp":
                    track.Codec = codec == "mlp" ? "MLP" : "TrueHD";
                    track.Coverage = "Codec/base layout identified by a bounded probe. Managed TrueHD/MLP metadata verification was not performed for this track.";
                    break;
                case "ac3":
                    // AC-3 has no object extension; Atmos can only ride on E-AC-3, TrueHD or AC-4.
                    track.Codec = "Dolby Digital";
                    track.AtmosStatus = AtmosDetectionStatus.NotObserved;
                    track.Coverage = "Codec/base layout identified by a bounded probe. Dolby Digital cannot carry Atmos.";
                    break;
                case "ac4":
                    track.Codec = "Dolby AC-4";
                    track.Coverage = "Identified by stream signaling. No AC-4 decoder is available, so its presentations, channel layout and immersive content were not inspected.";
                    break;
                case "mpegh_3d_audio":
                    track.Codec = AudioCodecProfile.MpegH;
                    track.Description = Says360RealityAudio(document.RootElement) ? "(360 Reality Audio)" : "";
                    track.Coverage = MpegHCoverage;
                    break;
                case "dts":
                    // FFmpeg reports DTS:X only as an extension of a DTS-HD MA profile.
                    track.Codec = profile switch
                    {
                        "DTS-ES" or "DTS 96/24" or "DTS-HD HRA" or "DTS Express" => profile,
                        _ when profile.StartsWith("DTS-HD MA", StringComparison.Ordinal) => "DTS-HD MA",
                        _ => "DTS"
                    };
                    bool dtsX = profile.StartsWith("DTS-HD MA + DTS:X", StringComparison.Ordinal);
                    track.AtmosStatus = dtsX ? AtmosDetectionStatus.Present : AtmosDetectionStatus.NotObserved;
                    track.Evidence = !dtsX ? AtmosEvidence.None : profile.EndsWith("IMAX", StringComparison.Ordinal)
                        ? AtmosEvidence.DtsX | AtmosEvidence.DtsXImax : AtmosEvidence.DtsX;
                    track.Coverage = BoundedProbe + " DTS:X is only recognized on DTS-HD Master Audio; DTS:X carried in lossy or DTS-UHD streams is not detected.";
                    break;
            }
            result.Tracks.Add(track);
        }
        AddIamfTracks(document.RootElement, result);
        int preferred = result.Tracks.FindIndex(t => t.DefaultTrack);
        result.DisplayTrack = Math.Max(0, preferred);
        return result;
    }

    private const string MpegHCoverage = "Identified from container signaling. No MPEG-H decoder is available, so the file is not played or analyzed. "
        + "MPEG-H 3D Audio is the format behind Sony 360 Reality Audio; that name is shown only when the file's own metadata uses it.";

    private static bool Says360RealityAudio(JsonElement root)
    {
        if (!root.TryGetProperty("format", out var format) || !format.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object)
            return false;
        foreach (var tag in tags.EnumerateObject())
            if (tag.Value.ValueKind == JsonValueKind.String && tag.Value.GetString() is { } text
                && (text.Contains("360 Reality Audio", StringComparison.OrdinalIgnoreCase) || text.Contains("360RA", StringComparison.Ordinal)))
                return true;
        return false;
    }

    /// <summary>
    /// IAMF (the format behind Eclipsa Audio) is carried as ordinary Opus/AAC/FLAC/PCM substreams
    /// grouped by "IAMF Audio Element" stream groups; the immersive layout lives on the group.
    /// </summary>
    private static void AddIamfTracks(JsonElement root, DolbyAudioAnalysis result)
    {
        if (!root.TryGetProperty("stream_groups", out var groups) || groups.ValueKind != JsonValueKind.Array) return;
        if (groups.GetArrayLength() > 256) throw new InvalidDataException("Invalid stream group list.");
        var presentations = new List<string>();
        foreach (var group in groups.EnumerateArray())
        {
            if (Text(group, "type") != "IAMF Mix Presentation" || !group.TryGetProperty("components", out var mixes)) continue;
            foreach (var mix in mixes.EnumerateArray())
                if (mix.TryGetProperty("subcomponents", out var subs))
                    foreach (var sub in subs.EnumerateArray())
                        if (sub.TryGetProperty("pieces", out var pieces))
                            foreach (var piece in pieces.EnumerateArray())
                                if (Text(piece, "sound_system") is { Length: > 0 } system && !presentations.Contains(system))
                                    presentations.Add(system);
        }
        foreach (var group in groups.EnumerateArray())
        {
            if (Text(group, "type") != "IAMF Audio Element") continue;
            var track = new DolbyAudioTrack { Codec = AudioCodecProfile.Iamf, AvailablePresentations = presentations.Take(16).ToArray() };
            string substreamCodec = "";
            if (group.TryGetProperty("streams", out var streams))
                foreach (var stream in streams.EnumerateArray())
                {
                    if (track.TrackIndex == null && stream.TryGetProperty("index", out var index)) track.TrackIndex = index.GetInt32();
                    if (stream.TryGetProperty("channels", out var count)) track.Channels += Math.Clamp(count.GetInt32(), 0, 32);
                    if (substreamCodec.Length == 0) substreamCodec = Text(stream, "codec_name");
                }
            if (group.TryGetProperty("components", out var elements))
                foreach (var element in elements.EnumerateArray())
                {
                    int layers = element.TryGetProperty("nb_layers", out var n) ? n.GetInt32() : 0;
                    string layout = "";
                    if (element.TryGetProperty("subcomponents", out var layerList))
                        foreach (var layer in layerList.EnumerateArray())
                            if (Text(layer, "channel_layout") is { Length: > 0 } named) layout = named; // the last layer is the fullest
                    const string Ambisonic = "ambisonic ";
                    track.Description = layout.StartsWith(Ambisonic, StringComparison.Ordinal)
                        ? "ambisonics order " + layout.Substring(Ambisonic.Length)
                        : layout + (layers > 1 ? " (scalable)" : "");
                }
            track.Coverage = "IAMF (Eclipsa Audio) stream signaling" + (substreamCodec.Length > 0 ? "; " + substreamCodec + " substreams" : "")
                + ". Playback and analysis use the first substream (the base layer) without immersive rendering.";
            result.Tracks.Add(track);
        }
    }

    private static string Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private const string BoundedProbe = "Bounded initial probe (8 MiB probe size; 10-second analysis budget). Absence of signaling here does not prove absence throughout the file.";

    private static string[] ProbeLabels(string layout, int channels)
    {
        string[] labels = layout switch
        {
            "mono" => ["C"], "stereo" => ["L", "R"],
            "5.1(side)" => ["L", "R", "C", "LFE", "Ls", "Rs"],
            "5.1" => ["L", "R", "C", "LFE", "Lb", "Rb"],
            "7.1" => ["L", "R", "C", "LFE", "Lb", "Rb", "Ls", "Rs"],
            _ => []
        };
        return labels.Length == channels ? labels : [];
    }
}
