using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

public static partial class ReportImportService
{
    private static readonly Dictionary<string, PropertyInfo> Properties = typeof(AudioFileInfo).GetProperties()
        .Where(p => p.CanWrite && (p.PropertyType.IsPrimitive || p.PropertyType == typeof(string)
            || p.PropertyType == typeof(DateTime) || p.PropertyType == typeof(TimeSpan)))
        .ToDictionary(p => Key(p.Name), StringComparer.Ordinal);

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["actualbr"] = "ActualBitrate", ["detectedbr"] = "ActualBitrate", ["detectedbitrate"] = "ActualBitrate",
        ["bitdepth"] = "BitsPerSample", ["format"] = "Extension", ["maxfrequency"] = "EffectiveFrequency",
        ["maxfreq"] = "EffectiveFrequency", ["clipping"] = "HasClipping", ["clippingpercent"] = "ClippingPercentage",
        ["replaygain"] = "ReplayGain", ["dr"] = "DynamicRange", ["truepeak"] = "TruePeakDbTP",
        ["lufs"] = "IntegratedLufs", ["lra"] = "LoudnessRange", ["folder"] = "FolderPath", ["path"] = "FilePath",
        ["favorite"] = "IsFavorite", ["error"] = "ErrorMessage", ["mqa"] = "IsMqa",
        ["mqastudio"] = "IsMqaStudio", ["fakestereo"] = "IsFakeStereo", ["silence"] = "HasExcessiveSilence",
        ["cutoffdrop"] = "CutoffDropDb", ["mdctalignmentratio"] = "MdctPeakRatio",
        ["mdcttransformmatch"] = "MdctHypothesis", ["clippedsamples"] = "ClippingSamples",
        ["peaklevel"] = "MaxSampleLevel", ["peakleveldb"] = "MaxSampleLevelDb",
        ["scaledclipping"] = "HasScaledClipping", ["scaledclippingpercent"] = "ScaledClippingPercentage",
        ["scaledclippingpercentage"] = "ScaledClippingPercentage", ["leadingsilence"] = "LeadingSilenceMs",
        ["trailingsilence"] = "TrailingSilenceMs", ["midtracksilencetotal"] = "TotalMidSilenceMs",
        ["albumcover"] = "HasAlbumCover", ["alac"] = "IsAlac", ["cuevirtualtrack"] = "IsCueVirtualTrack",
        ["cuesheet"] = "CueSheetPath", ["cuesheetfile"] = "CueSheetFilePath", ["cuestart"] = "CueStartTime", ["cueend"] = "CueEndTime",
        ["aimarkersource"] = "AiSource", ["aimarkers"] = "AiSources", ["aispectralflags"] = "ExperimentalAiFlags",
        ["aispectralflagged"] = "ExperimentalAiSuspicious", ["aispectralconfidence"] = "ExperimentalAiConfidence",
        ["aimarkerconfidence"] = "AiConfidence"
    };

    private static string Key(string text) => new(text.Replace("%", "Percent").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static List<AudioFileInfo> ReadTable(IReadOnlyList<string> headers, IEnumerable<List<string>> records,
        CancellationToken token, List<string>? warnings = null)
    {
        if (!headers.Any(h => Key(h) is "status" or "filepath" or "filename" or "qualityexplanation"
                or "title" or "artist" or "album" or "samplerate" or "duration")
            || headers.Count == 0)
            throw new InvalidDataException("This table is not a recognizable AudioAuditor report.");
        var rows = new List<AudioFileInfo>();
        var budget = new RowBudget();
        foreach (var record in records)
        {
            token.ThrowIfCancellationRequested();
            if (record.All(string.IsNullOrWhiteSpace)) continue;
            budget.Add(RecordBytes(record));
            if (record.Count != headers.Count)
            {
                warnings?.Add("Some older report rows have ambiguous separators. Their original values are available in View Imported Report Details; other rows were restored normally.");
                rows.Add(new AudioFileInfo { Status = AudioStatus.Unknown, Title = "Report row (incomplete)", ImportedDisplayValues = true,
                    ImportedReportFields = new() { ["Original columns"] = string.Join(" | ", headers), ["Original row"] = string.Join(" | ", record) } });
                continue;
            }
            var row = new AudioFileInfo { Status = AudioStatus.Unknown, ImportedReportFields = new(StringComparer.OrdinalIgnoreCase),
                ImportedDisplayValues = true };
            for (int c = 0; c < headers.Count; c++) ApplyField(row, headers[c], record[c]);
            rows.Add(row);
        }
        return rows;
    }

    private static void ApplyField(AudioFileInfo row, string label, string value)
    {
        row.ImportedReportFields ??= new(StringComparer.OrdinalIgnoreCase);
        row.ImportedReportFields[label] = value;
        string key = Key(label);
        if (key == "status")
        {
            row.Status = value.Trim().Equals("Real", StringComparison.OrdinalIgnoreCase) ? AudioStatus.Valid
                : Enum.TryParse<AudioStatus>(value.Trim(), true, out var status) && Enum.IsDefined(status) ? status : AudioStatus.Unknown;
            return;
        }
        if (string.IsNullOrWhiteSpace(value) || value.Trim() == "-") return;
        if (key is "aimarkers" or "aispectralflags")
        {
            var values = value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
            if (key == "aimarkers") row.AiSources = values; else row.ExperimentalAiFlags = values;
            return;
        }
        if (key == "qualityexplanation") return; // Keep prose as prose, never manufacture detection evidence.
        if (Aliases.TryGetValue(key, out string? mapped)) key = Key(mapped);
        if (key.EndsWith("display", StringComparison.Ordinal)) key = key[..^7];
        if (!Properties.TryGetValue(key, out var property)) return;
        Type type = property.PropertyType;
        if (type == typeof(string))
        {
            property.SetValue(row, property.Name == "Extension" ? "." + value.Trim().TrimStart('.').ToLowerInvariant() : value);
            return;
        }
        if (type == typeof(bool))
        {
            bool yes = value.StartsWith("yes", StringComparison.OrdinalIgnoreCase) || value.StartsWith("true", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("MQA", StringComparison.OrdinalIgnoreCase);
            property.SetValue(row, yes);
            if (property.Name == nameof(AudioFileInfo.IsMqa) && yes)
            {
                row.IsMqaStudio = value.Contains("Studio", StringComparison.OrdinalIgnoreCase);
                var rate = Regex.Match(value, @"\((.*?)\)", RegexOptions.None, TimeSpan.FromSeconds(1));
                if (rate.Success) row.MqaOriginalSampleRate = rate.Groups[1].Value;
            }
            if (property.Name == nameof(AudioFileInfo.HasClipping))
            {
                var percent = Regex.Match(value, @"([\d.,]+)\s*%", RegexOptions.None, TimeSpan.FromSeconds(1));
                if (percent.Success && TryNumber(percent.Groups[1].Value, out var p)) row.ClippingPercentage = p;
                if (value.StartsWith("SCALED", StringComparison.OrdinalIgnoreCase)) row.HasScaledClipping = true;
            }
            return;
        }
        if (type == typeof(DateTime))
        {
            if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var date)) property.SetValue(row, date);
            return;
        }
        if (type == typeof(TimeSpan))
        {
            if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var span)) property.SetValue(row, span);
            return;
        }
        if (key == "channels")
        {
            if (value.Equals("Mono", StringComparison.OrdinalIgnoreCase)) { row.Channels = 1; return; }
            if (value.Equals("Stereo", StringComparison.OrdinalIgnoreCase)) { row.Channels = 2; return; }
        }
        string numericValue = property.Name == nameof(AudioFileInfo.DynamicRange) && value.StartsWith("DR-", StringComparison.OrdinalIgnoreCase)
            ? value[3..] : value;
        var number = Regex.Match(numericValue, @"[-+−]?(?:\d[\d, .]*\d|\d)(?:\.\d+)?", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        if (!number.Success || !TryNumber(number.Value.Replace('−', '-'), out double parsed)) return;
        if (type == typeof(int) && parsed >= int.MinValue && parsed <= int.MaxValue) property.SetValue(row, (int)parsed);
        else if (type == typeof(long) && parsed >= long.MinValue && parsed < long.MaxValue) property.SetValue(row, (long)parsed);
        else if (type == typeof(double)) property.SetValue(row, parsed);
        if (property.Name == nameof(AudioFileInfo.ReplayGain)) row.HasReplayGain = true;
        if (property.Name == nameof(AudioFileInfo.DynamicRange)) row.HasDynamicRange = true;
        if (property.Name == nameof(AudioFileInfo.TruePeakDbTP)) row.HasTruePeak = true;
        if (property.Name == nameof(AudioFileInfo.IntegratedLufs)) row.HasLufs = true;
        if (property.Name == nameof(AudioFileInfo.LoudnessRange)) row.HasLoudnessRange = true;
        if (label is "AI Marker Confidence" or "AI Spectral Confidence")
            property.SetValue(row, parsed / 100.0);
    }

    private static bool TryNumber(string text, out double number) => double.TryParse(text.Replace(" ", ""),
        NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);

    private static List<AudioFileInfo> ReadLegacyText(string text, CancellationToken token)
    {
        if (!text.Contains("AudioAuditor", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("This text is not an AudioAuditor report.");
        var rows = new List<AudioFileInfo>();
        AudioFileInfo? row = null;
        string? previousLabel = null;
        using var reader = new StringReader(text);
        string? line;
        long recordBytes = 0;
        while ((line = ReadBoundedLine(reader, token)) != null)
        {
            token.ThrowIfCancellationRequested();
            var start = Regex.Match(line, @"^  \[(Real|Valid|Fake|Unknown|Corrupt|Optimized|Analyzing)\]  (.*)$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            if (start.Success)
            {
                if (rows.Count == MaxRows) throw new InvalidDataException("The report contains more than 50,000 result rows.");
                recordBytes = 0;
                row = new AudioFileInfo { ImportedDisplayValues = true };
                ApplyField(row, "Status", start.Groups[1].Value);
                ApplyField(row, "File Name", start.Groups[2].Value);
                rows.Add(row); previousLabel = null; continue;
            }
            if (row != null && (recordBytes += Encoding.UTF8.GetByteCount(line)) > MaxRecordBytes)
                throw new InvalidDataException("A report row exceeds the 8 MiB record limit.");
            if (row == null || line.Trim() == "Details:" || line.Trim().Length == 0) continue;
            if (line.TrimStart().StartsWith('─') || line.TrimStart().StartsWith('═')) { previousLabel = null; continue; }
            if (!line.StartsWith("    ", StringComparison.Ordinal))
            {
                if (previousLabel != null) row.ImportedReportFields![previousLabel] += "\n" + line;
                continue;
            }
            // Old default text rows combine several labelled cells on one line.
            foreach (string cell in line.Trim().Split("  |  ", StringSplitOptions.None))
            {
                int colon = cell.IndexOf(':');
                if (colon <= 0) continue;
                string label = cell[..colon].Trim();
                string value = cell[(colon + 1)..].TrimStart();
                if (label == "Bitrate")
                {
                    var split = value.Split('/');
                    ApplyField(row, "Reported Bitrate", split[0]);
                    if (split.Length > 1) ApplyField(row, "Actual Bitrate", split[1]);
                }
                else ApplyField(row, label == "Size" ? "File Size" : label, value);
                previousLabel = label;
            }
        }
        if (rows.Count == 0 && !text.Contains("Total Files: 0", StringComparison.Ordinal))
            throw new InvalidDataException("No saved result rows were found in the report.");
        return rows;
    }

    private static List<AudioFileInfo> ReadLegacyTableDocument(List<string> lines, CancellationToken token, List<string> warnings)
    {
        if (!lines.Any(l => l.Contains("AudioAuditor", StringComparison.Ordinal)))
            throw new InvalidDataException("This document is not an AudioAuditor report.");
        int headerIndex = lines.FindIndex(l => l.Contains(" | ", StringComparison.Ordinal)
            && l.Split(" | ").Any(c => Key(c.Trim()) is "status" or "filepath" or "filename"));
        if (headerIndex < 0)
        {
            int summary = lines.FindIndex(l => l.Contains("Real:", StringComparison.Ordinal) && l.Contains("Corrupt:", StringComparison.Ordinal));
            if (summary >= 0) headerIndex = lines.FindIndex(summary + 1, l => !string.IsNullOrWhiteSpace(l));
        }
        if (headerIndex < 0) throw new InvalidDataException("No saved results table was found in the report.");
        var headers = lines[headerIndex].Split(" | ").Select(c => c.Trim()).ToList();
        int appendix = lines.FindIndex(headerIndex + 1, l => l.Trim().Equals("FULL DETAILS", StringComparison.OrdinalIgnoreCase));
        if (appendix < 0) appendix = lines.Count;
        var records = new List<List<string>>();
        for (int i = headerIndex + 1; i < appendix; i++)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(lines[i]) || lines[i].All(c => c is '-' or ' ')) continue;
            var values = lines[i].Split(" | ").Select(c => c.Trim()).ToList();
            records.Add(values);
        }
        var rows = ReadTable(headers, records, token, warnings);
        // Appendices identify rows by file name. Match repeated names in source order.
        var remaining = new HashSet<AudioFileInfo>(rows);
        AudioFileInfo? current = null;
        string? previous = null;
        for (int i = appendix + 1; i < lines.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line) || line.All(c => c is '-' or ' ')) continue;
            int colon = line.IndexOf(": ", StringComparison.Ordinal);
            var match = rows.FirstOrDefault(r => remaining.Contains(r) && r.FileName == line.Trim());
            if (match == null && colon < 0 && !line.StartsWith("    ", StringComparison.Ordinal)
                && i + 1 < lines.Count && lines[i + 1].StartsWith("    ", StringComparison.Ordinal))
            {
                match = rows.FirstOrDefault(r => remaining.Contains(r) && r.FileName.Length == 0);
                if (match != null) ApplyField(match, "File Name", line.Trim());
            }
            if (match != null) { current = match; remaining.Remove(match); previous = null; continue; }
            if (current == null) continue;
            if (colon > 0)
            {
                previous = line[..colon].Trim();
                ApplyField(current, previous, line[(colon + 2)..]);
            }
            else if (previous != null) current.ImportedReportFields![previous] += "\n" + line;
        }
        return rows;
    }
}
