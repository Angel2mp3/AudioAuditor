using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

/// <summary>The portable, versioned analysis data carried by an exported report.</summary>
public sealed class AudioReportSnapshot
{
    public string Product { get; set; } = "AudioAuditor";
    public int SchemaVersion { get; set; } = 1;
    public List<AudioFileInfo> Rows { get; set; } = new();
}

public static class ReportSnapshotStore
{
    internal const string CsvColumn = "AudioAuditor Row v1";
    internal const string SheetName = "_AudioAuditor_Report";
    internal const string AttachmentName = "AudioAuditor.report.json";
    internal const string BeginText = "---BEGIN AUDIOAUDITOR REPORT V1---";
    internal const string EndText = "---END AUDIOAUDITOR REPORT V1---";
    public const long MaxBytes = 512L * 1024 * 1024;
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        IgnoreReadOnlyProperties = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Serialize(IEnumerable<AudioFileInfo> rows) =>
        JsonSerializer.Serialize(new AudioReportSnapshot { Rows = rows.ToList() }, JsonOptions);

    internal static void Write(Stream destination, IEnumerable<AudioFileInfo> rows, Action checkCancellation)
    {
        using var writer = new Utf8JsonWriter(destination);
        writer.WriteStartObject();
        writer.WriteString("Product", "AudioAuditor");
        writer.WriteNumber("SchemaVersion", 1);
        writer.WriteStartArray("Rows");
        foreach (var row in rows)
        {
            checkCancellation();
            JsonSerializer.Serialize(writer, row, JsonOptions);
            if (writer.BytesPending >= 64 * 1024) writer.Flush();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
    }

    internal static FileStream OpenScratch() => new(
        Path.Combine(Path.GetTempPath(), $"AudioAuditor-report-{Guid.NewGuid():N}.tmp"),
        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose);

    public static List<AudioFileInfo> Deserialize(string json)
    {
        var snapshot = JsonSerializer.Deserialize<AudioReportSnapshot>(json, JsonOptions);
        if (snapshot is not { Product: "AudioAuditor", SchemaVersion: 1, Rows: not null })
            throw new InvalidDataException("This report snapshot is invalid or uses an unsupported version.");
        foreach (var row in snapshot.Rows) Validate(row);
        return snapshot.Rows;
    }

    internal static void Validate(AudioFileInfo row)
    {
        if (row == null) throw new InvalidDataException("The report contains an invalid result row.");
        if (row.AudioDefects is { } defects) AudioDefectScanner.Validate(defects);
        if (row.ReportedBpm is { } reported && (!double.IsFinite(reported) || reported <= 0)
            || row.TempoAnalysis is { } tempo && (!Enum.IsDefined(tempo.Status) || tempo.Details == null
                || tempo.Bpm is { } bpm && (!double.IsFinite(bpm) || bpm is < 40 or > 240)
                || tempo.AlternateBpm is { } alternate && (!double.IsFinite(alternate) || alternate is < 40 or > 240))
            || row.Integrity is { } integrity && (!Enum.IsDefined(integrity.Status) || integrity.Checks == null || integrity.Details == null))
            throw new InvalidDataException("The report contains invalid tempo or integrity evidence.");
        if (row == null || !Enum.IsDefined(row.Status) || row.FilePath == null || row.FileName == null)
            throw new InvalidDataException("The report contains an invalid result row.");
        // Reports are untrusted input. Reject nulls that would crash computed grid fields.
        foreach (var property in typeof(AudioFileInfo).GetProperties().Where(p => p.CanRead && p.CanWrite
                     && p.PropertyType == typeof(string)))
            if (property.GetValue(row) == null) property.SetValue(row, "");
        row.AiEvidenceReport ??= new();
        row.AiEvidenceReport.Evidence ??= new();
        foreach (var evidence in row.AiEvidenceReport.Evidence)
        {
            if (evidence == null || evidence.Details == null || evidence.Regions == null || evidence.ScannedRegions == null
                || evidence.Regions.Any(r => r == null) || evidence.ScannedRegions.Any(r => r == null))
                throw new InvalidDataException("The report contains invalid analysis evidence.");
            foreach (var property in typeof(AiEvidenceRecord).GetProperties().Where(p => p.CanWrite && p.PropertyType == typeof(string)))
                if (property.GetValue(evidence) == null) property.SetValue(evidence, "");
        }
        if (row.QualityEvidence is { } quality
            && (quality.Measurements == null || quality.Limitations == null || quality.NextSteps == null))
            throw new InvalidDataException("The report contains invalid quality evidence.");
        row.AiSources ??= new();
        if (row.TrueHd is { } trueHd && (trueHd.ChannelLabels == null || trueHd.Tracks == null || trueHd.Diagnostics == null
            || trueHd.RuleCounts == null || trueHd.ChecksNotPerformed == null || trueHd.ChannelLabels.Any(l => l == null)
            || trueHd.Tracks.Any(t => t == null) || trueHd.Diagnostics.Any(d => d == null) || trueHd.ChecksNotPerformed.Any(c => c == null)))
            throw new InvalidDataException("The report contains invalid TrueHD verification details.");
        if (row.TrueHd?.DolbyTrack is { } nativeDolby) ValidateDolbyTrack(nativeDolby);
        if (row.DolbyAudio is { } dolby)
        {
            if (dolby.DetectorRevision < 0 || dolby.Tracks == null || dolby.Tracks.Count > 256 || dolby.UnavailableReason == null ||
                dolby.AudioStreamCount is < 0 or > 256 || dolby.DisplayTrack < 0 || dolby.DisplayTrack >= Math.Max(1, dolby.Tracks.Count))
                throw new InvalidDataException("The report contains invalid Dolby audio evidence.");
            foreach (var track in dolby.Tracks) ValidateDolbyTrack(track);
        }
        row.ExperimentalAiFlags ??= new();
        if (row.ImportedReportFields != null)
        {
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in row.ImportedReportFields) fields[field.Key] = field.Value ?? "";
            row.ImportedReportFields = fields;
        }
        try { _ = row.AiAssessmentDisplay; _ = row.QualityDetail; }
        catch (Exception ex) when (ex is NullReferenceException or ArgumentException)
        { throw new InvalidDataException("The report contains invalid analysis evidence.", ex); }
    }

    private static void ValidateDolbyTrack(DolbyAudioTrack track)
    {
        if (track == null || track.Codec == null || track.Coverage == null || track.ChannelLabels == null || track.AvailablePresentations == null ||
            track.Channels is < 0 or > 32 || track.TrackIndex < 0 || track.OamdPayloads < 0 || track.MaximumObjects is < 0 or > 159 ||
            !Enum.IsDefined(track.AtmosStatus) || (track.Evidence & ~(AtmosEvidence.ObjectPresentation | AtmosEvidence.Oamd | AtmosEvidence.Eac3Joc)) != 0 ||
            track.ChannelLabels.Length > 32 || track.ChannelLabels.Any(l => l == null || l.Length > 16) ||
            track.AvailablePresentations.Length > 12 || track.AvailablePresentations.Any(p => p == null || p.Length > 512))
            throw new InvalidDataException("The report contains invalid Dolby track evidence.");
    }
}
