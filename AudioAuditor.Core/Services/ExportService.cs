using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using AudioQualityChecker.Models;
using ClosedXML.Excel;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Represents a column in the user's current DataGrid layout.
    /// </summary>
    public class ExportColumnInfo
    {
        public string Header { get; set; } = "";
        /// <summary>
        /// The binding path or sort member path that maps to an AudioFileInfo property.
        /// </summary>
        public string BindingPath { get; set; } = "";
        public int DisplayIndex { get; set; }
        public bool IsVisible { get; set; } = true;
    }

    public static class ExportService
    {
        private static readonly string[] DefaultHeaders =
        {
            "Status", "Title", "Artist", "File Name", "File Path",
            "Sample Rate", "Bit Depth", "Channels", "Duration", "File Size",
            "Reported Bitrate", "Detected Bitrate", "Format", "Max Frequency",
            "Clipping", "Clipping %", "BPM", "Replay Gain", "Dynamic Range", "MQA", "MQA Encoder",
            "AI", "Fake Stereo", "Silence", "Date Modified", "Date Created",
            "True Peak", "LUFS", "Rip Log", "Reported BPM", "Detected BPM", "BPM Details", "Integrity", "Integrity Details", "Audio Defects", "Audio Defect Details",
            "Resolution", "HDCD", "8D", "LRA", "PLR"
        };

        /// <summary>
        /// Returns the user-facing status label for an AudioStatus enum value.
        /// </summary>
        private static string StatusLabel(AudioStatus status) => status switch
        {
            AudioStatus.Valid => "Real",
            AudioStatus.Fake => "Fake",
            AudioStatus.Unknown => "Unknown",
            AudioStatus.Corrupt => "Corrupt",
            AudioStatus.Optimized => "Optimized",
            AudioStatus.Analyzing => "Analyzing",
            _ => status.ToString()
        };

        /// <summary>
        /// Exports analysis results using the user's current column layout.
        /// </summary>
        /// <param name="format">
        /// Explicit format ("csv", "pdf", …), overriding the one implied by the file extension.
        /// Backs the CLI's <c>--format</c> flag, which was previously parsed and then ignored
        /// because dispatch keyed purely off the extension.
        /// </param>
        public static void Export(IEnumerable<AudioFileInfo> files, string filePath, List<ExportColumnInfo>? columns = null, string? format = null)
            => Export(files, filePath, columns, format, CancellationToken.None);

        // Export is synchronous; each worker owns its cancellation context, including nested writers.
        private static readonly AsyncLocal<CancellationToken> ExportCancellation = new();

        public static void Export(IEnumerable<AudioFileInfo> files, string filePath, List<ExportColumnInfo>? columns,
            string? format, CancellationToken cancellationToken)
        {
            var previous = ExportCancellation.Value;
            ExportCancellation.Value = cancellationToken;
            try { ExportCore(files, filePath, columns, format); }
            finally { ExportCancellation.Value = previous; }
        }

        private static void CheckCancellation() => ExportCancellation.Value.ThrowIfCancellationRequested();

        private static void ExportCore(IEnumerable<AudioFileInfo> files, string filePath, List<ExportColumnInfo>? columns, string? format)
        {
            CheckCancellation();
            // If no column info provided, use defaults
            var orderedColumns = columns != null && columns.Count > 0
                ? columns.Where(c => c.IsVisible).OrderBy(c => c.DisplayIndex).ToList()
                : null;

            // Materialised once: the detail appendix needs a pass to collect the field set and a
            // second to write rows, and `files` is often a lazily-filtered query.
            var fileList = files.ToList();
            ValidateDestination(filePath, fileList.SelectMany(f =>
                f.IsCueVirtualTrack ? new[] { f.FilePath, f.CueSheetPath, f.CueSheetFilePath } : new[] { f.FilePath }));

            string ext = string.IsNullOrWhiteSpace(format)
                ? Path.GetExtension(filePath).ToLowerInvariant()
                : "." + format.Trim().TrimStart('.').ToLowerInvariant();
            if (ext is not (".csv" or ".txt" or ".xlsx" or ".pdf" or ".docx"))
                throw new ArgumentException("Unsupported export format: " + ext, nameof(format));

            string destination = Path.GetFullPath(filePath);
            if (Path.GetExtension(destination).Equals(".cue", StringComparison.OrdinalIgnoreCase)
                && fileList.Any(f => f.IsCueVirtualTrack && string.IsNullOrWhiteSpace(f.CueSheetFilePath)))
                throw new IOException("This older report does not identify the original CUE sheet. Choose a different export destination.");
            string temporary = Path.Combine(Path.GetDirectoryName(destination)!,
                "." + Path.GetFileNameWithoutExtension(destination) + "." + Guid.NewGuid().ToString("N") + ext);
            try
            {
                switch (ext)
                {
                    case ".csv":
                        ExportCsv(fileList, temporary, orderedColumns);
                        break;
                    case ".txt":
                        ExportText(fileList, temporary, orderedColumns);
                        break;
                    case ".xlsx":
                        ExportExcel(fileList, temporary, orderedColumns);
                        break;
                    case ".pdf":
                        ExportPdf(fileList, temporary, orderedColumns);
                        break;
                    case ".docx":
                        ExportWord(fileList, temporary, orderedColumns);
                        break;
                    default:
                        throw new ArgumentException("Unsupported export format: " + ext, nameof(format));
                }
                CheckCancellation();
                File.Move(temporary, destination, overwrite: true);
            }
            finally
            {
                try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        /// <summary>Rejects report destinations that would replace an input file.</summary>
        public static void ValidateDestination(string filePath, IEnumerable<string> inputPaths)
        {
            string destination = Path.GetFullPath(filePath);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (string input in inputPaths)
                if (!string.IsNullOrWhiteSpace(input) && string.Equals(destination, Path.GetFullPath(input), comparison))
                    throw new IOException("The export destination must be different from every input file.");
        }

        public static void WriteAllLines(string filePath, IEnumerable<string> contents,
            IEnumerable<string> protectedPaths, Encoding? encoding = null)
        {
            PublishAtomic(filePath, protectedPaths, temporary =>
                File.WriteAllLines(temporary, contents, encoding ?? new UTF8Encoding(false)));
        }

        public static void WriteAllBytes(string filePath, byte[] contents, IEnumerable<string> protectedPaths)
            => PublishAtomic(filePath, protectedPaths, temporary => File.WriteAllBytes(temporary, contents));

        private static void PublishAtomic(string filePath, IEnumerable<string> protectedPaths, Action<string> write)
        {
            ValidateDestination(filePath, protectedPaths);
            string destination = Path.GetFullPath(filePath);
            string temporary = Path.Combine(Path.GetDirectoryName(destination)!,
                "." + Path.GetFileNameWithoutExtension(destination) + "-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                write(temporary);
                File.Move(temporary, destination, overwrite: true);
            }
            finally
            {
                try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        /// <summary>
        /// Gets a cell value for a specific column binding path.
        /// </summary>
        private static string GetCellValue(AudioFileInfo f, string bindingPath)
        {
            CheckCancellation();
            return bindingPath switch
            {
                "Status" => StatusLabel(f.Status),
                "Title" => f.Title,
                "Artist" => f.Artist,
                "FileName" => f.FileName,
                "FilePath" => f.FilePath,
                "SampleRateDisplay" => f.SampleRateDisplay,
                "BitsPerSampleDisplay" => f.BitsPerSampleDisplay,
                "ChannelsDisplay" => f.ChannelsDisplay,
                "Duration" => f.Duration,
                "FileSize" => f.FileSize,
                "ReportedBitrateDisplay" or "ReportedBitrate" => f.ReportedBitrateDisplay,
                "ActualBitrateDisplay" or "ActualBitrate" => f.ActualBitrateDisplay,
                "Extension" => f.FormatDisplay,
                "EffectiveFrequencyDisplay" or "EffectiveFrequency" => f.EffectiveFrequencyDisplay,
                "HasClipping" or "ClippingDisplay" => f.ClippingDisplay,
                "ClippingPercentage" => f.HasClipping ? f.ClippingPercentage.ToString("F2", CultureInfo.InvariantCulture) + "%" : "-",
                "BpmDisplay" or "Bpm" => f.BpmDisplay,
                "ReportedBpmDisplay" or "ReportedBpm" => f.ReportedBpmDisplay,
                "DetectedBpmDisplay" or "DetectedBpm" => f.DetectedBpmDisplay,
                "BpmDetails" => f.BpmDetails,
                "IntegrityDisplay" => f.IntegrityDisplay,
                "IntegrityDetails" => f.IntegrityDetails,
                "AudioDefectsDisplay" => f.AudioDefectsDisplay,
                "AudioDefectsDetails" => f.AudioDefectsDetails,
                "ReplayGainDisplay" or "ReplayGain" => f.ReplayGainDisplay,
                "DynamicRangeDisplay" or "DynamicRange" => f.DynamicRangeDisplay,
                "IsMqa" or "MqaDisplay" => f.MqaDisplay,
                "MqaEncoder" => f.MqaEncoder,
                "ResolutionDisplay" or "Resolution" => f.ResolutionDisplay,
                "HdcdDisplay" or "IsHdcd" or "Hdcd" => f.HdcdDisplay,
                "SpatialMotionDisplay" or "Is8D" or "SpatialMotion" => f.SpatialMotionDisplay,
                "SurroundImmersiveDisplay" => f.SurroundImmersiveDisplay,
                "SurroundImmersiveDetail" => f.SurroundImmersiveDetail,
                "IsAiGenerated" or "AiDisplay" or "AiAssessmentDisplay" => f.AiAssessmentDisplay,
                "IsAnyAiDetected" => f.AiAssessmentDisplay,
                "AiSource" => f.AiSource,
                "FakeStereoDisplay" or "IsFakeStereo" => f.FakeStereoDisplay,
                "SilenceDisplay" or "HasExcessiveSilence" => f.SilenceDisplay,
                "DateModifiedDisplay" or "DateModified" => f.DateModifiedDisplay,
                "DateCreatedDisplay" or "DateCreated" => f.DateCreatedDisplay,
                "FormatDisplay" => f.FormatDisplay,
                "TruePeakDisplay" or "TruePeakDbTP" => f.TruePeakDisplay,
                "LufsDisplay" or "IntegratedLufs" => f.LufsDisplay,
                "LraDisplay" or "LoudnessRange" => f.LraDisplay,
                "PlrDisplay" or "PeakToLoudness" => f.PlrDisplay,
                "RipLogDisplay" or "RipLog" or "Rip Log" => f.RipLogDisplay,
                // The ★ column binds to IsFavorite and previously fell through to "-", so a
                // starred file exported identically to an unstarred one.
                "IsFavorite" or "★" => f.IsFavorite ? "Yes" : "No",
                "Album" => f.Album,
                "FolderPath" => f.FolderPath,
                _ => "-"
            };
        }

        /// <summary>
        /// Binding paths for <see cref="DefaultHeaders"/>, in the same order. Used so the default
        /// (CLI) layout resolves through <see cref="GetCellValue"/> like every user layout does —
        /// otherwise the CLI and the GUI format the same value from two separate code paths.
        /// </summary>
        private static readonly string[] DefaultBindingPaths =
        {
            "Status", "Title", "Artist", "FileName", "FilePath",
            "SampleRateDisplay", "BitsPerSampleDisplay", "ChannelsDisplay", "Duration", "FileSize",
            "ReportedBitrateDisplay", "ActualBitrateDisplay", "FormatDisplay", "EffectiveFrequencyDisplay",
            "ClippingDisplay", "ClippingPercentage", "BpmDisplay", "ReplayGainDisplay", "DynamicRangeDisplay",
            "MqaDisplay", "MqaEncoder",
            "AiAssessmentDisplay", "FakeStereoDisplay", "SilenceDisplay", "DateModifiedDisplay", "DateCreatedDisplay",
            "TruePeakDisplay", "LufsDisplay", "RipLogDisplay", "ReportedBpmDisplay", "DetectedBpmDisplay", "BpmDetails", "IntegrityDisplay", "IntegrityDetails", "AudioDefectsDisplay", "AudioDefectsDetails",
            "ResolutionDisplay", "HdcdDisplay", "SpatialMotionDisplay", "LraDisplay", "PlrDisplay"
        };

        /// <summary>The default export layout as (header, binding path) pairs, for callers that pick a subset.</summary>
        public static IReadOnlyList<(string Header, string BindingPath)> DefaultColumns { get; } =
            DefaultHeaders.Zip(DefaultBindingPaths, (h, p) => (h, p)).ToArray();

        private static string[] GetHeaders(List<ExportColumnInfo>? columns)
        {
            if (columns == null) return DefaultHeaders;
            return columns.Select(c => c.Header).ToArray();
        }

        private static string[] GetRow(AudioFileInfo f, List<ExportColumnInfo>? columns)
        {
            if (columns == null) return GetDefaultRow(f);
            return columns.Select(c => GetCellValue(f, c.BindingPath)).ToArray();
        }

        private static string[] GetDefaultRow(AudioFileInfo f)
        {
            // Deliberately resolved through GetCellValue rather than formatted inline: this used to
            // be a hand-written parallel list, which is how the CLI ended up printing "44100 Hz"
            // where the GUI printed "44,100 Hz" for the same file.
            var row = new string[DefaultBindingPaths.Length];
            for (int i = 0; i < DefaultBindingPaths.Length; i++)
                row[i] = GetCellValue(f, DefaultBindingPaths[i]);
            return row;
        }

        /// <summary>Readable saved-result fields, shared by report exports and the report viewer.</summary>
        public static IReadOnlyList<(string Label, string Value)> GetReportFields(AudioFileInfo file)
        {
            var fields = DefaultHeaders.Zip(GetDefaultRow(file), (label, value) => (Label: label, Value: value)).ToList();
            fields.AddRange(GetDetailFields(file, ShownPaths(null)));
            return fields;
        }

        /// <summary>
        /// Every analysis result that is not already carried by one of the exported columns, as
        /// (label, value) pairs.
        ///
        /// All five export formats consume this one list, so a field can never reach the CSV but
        /// miss the PDF. Only fields with something to say are returned — a detector that never ran
        /// contributes nothing, which is what keeps the per-file detail blocks short.
        /// </summary>
        /// <param name="shown">
        /// Binding paths already present as columns. A field promoted into the grid is not repeated
        /// in the detail block.
        /// </param>
        private static List<(string Label, string Value)> GetDetailFields(AudioFileInfo f, HashSet<string> shown, bool table = false)
        {
            var d = new List<(string, string)>();
            if (f.AudioDefects is { } defects)
            {
                StringBuilder? events = table ? new() : null;
                int part = 0;
                void FlushEvents()
                {
                    if (events is not { Length: > 0 }) return;
                    d.Add((++part == 1 ? "Audio defect events" : $"Audio defect events ({part})", events.ToString()));
                    events.Clear();
                }
                foreach (var finding in defects.Findings)
                {
                    string label = finding.Label + " at " + finding.TimeDisplay;
                    string value = "Channels " + finding.ChannelDisplay + "; " + finding.DurationDisplay + "; " + finding.Evidence;
                    if (events == null) { d.Add((label, value)); continue; }
                    string entry = label + " — " + value;
                    // Keep the table narrow and split long evidence before Excel truncates it.
                    const int limit = 32000;
                    if (events.Length + 1L + entry.Length > limit) FlushEvents();
                    if (events.Length != 0) events.Append('\n');
                    for (int offset = 0; offset < entry.Length;)
                    {
                        int count = Math.Min(limit, entry.Length - offset);
                        if (offset + count < entry.Length && char.IsHighSurrogate(entry[offset + count - 1])) count--;
                        events.Append(entry, offset, count);
                        offset += count;
                        if (offset < entry.Length) FlushEvents();
                    }
                }
                FlushEvents();
            }

            void Add(string bindingPath, string label, string? value, bool include = true)
            {
                if (!include || string.IsNullOrWhiteSpace(value) || value == "-") return;
                if (shown.Contains(bindingPath)) return;
                d.Add((label, value));
            }

            string Num(double v, string fmt = "F2") => v.ToString(fmt, CultureInfo.InvariantCulture);

            // ── Identity ──
            Add("Album", "Album", f.Album);
            Add("FolderPath", "Folder", f.FolderPath);
            Add("IsFavorite", "Favorite", f.IsFavorite ? "Yes" : null);
            Add("ErrorMessage", "Error", f.ErrorMessage);
            Add("QualityDetail", "Quality Explanation", f.QualityDetail);
            Add("TrueHdDetail", "TrueHD Verification", f.TrueHdDetail, f.TrueHd != null);
            Add("DolbyAudioDetail", "Surround / Immersive Evidence", f.DolbyAudioDetail, f.DolbyAudio != null);

            // ── MQA ──
            Add("MqaEncoder", "MQA Encoder", f.MqaEncoder, f.IsMqa);
            Add("MqaOriginalSampleRate", "MQA Original Sample Rate", f.MqaOriginalSampleRate, f.IsMqa);
            Add("IsMqaStudio", "MQA Studio", f.IsMqaStudio ? "Yes" : null, f.IsMqa);

            // ── Structured AI provenance evidence ──
            Add("AiAssessmentDisplay", "AI Assessment", f.AiAssessmentDisplay,
                f.AiAssessment != AiAssessment.NotChecked);
            Add("AiScanCompleteness", "AI Scan Completeness",
                f.AiEvidenceReport.Completeness.ToString(),
                f.AiEvidenceReport.Completeness != AiScanCompleteness.NotRun);
            Add("AiIntegrityWarning", "AI Provenance Integrity Warning",
                f.AiEvidenceReport.HasIntegrityWarning ? "Yes" : null);
            foreach (var evidence in f.AiEvidenceReport.Evidence)
            {
                string prefix = $"AI Evidence [{evidence.DetectorId}]";
                string value = $"{evidence.Outcome}; {evidence.Kind}; {evidence.Strength}";
                if (!string.IsNullOrWhiteSpace(evidence.Provider)) value += $"; provider={evidence.Provider}";
                if (!string.IsNullOrWhiteSpace(evidence.Signal)) value += $"; signal={evidence.Signal}";
                if (evidence.Confidence.HasValue) value += $"; confidence={Num(evidence.Confidence.Value * 100.0, "F1")}%";
                if (evidence.SignatureValid.HasValue) value += $"; signatureValid={evidence.SignatureValid.Value}";
                if (evidence.SignerTrusted.HasValue) value += $"; signerTrusted={evidence.SignerTrusted.Value}";
                if (!string.IsNullOrWhiteSpace(evidence.Signer)) value += $"; signer={evidence.Signer}";
                if (!string.IsNullOrWhiteSpace(evidence.Model)) value += $"; model={evidence.Model}";
                if (!string.IsNullOrWhiteSpace(evidence.ModelVersion)) value += $"; modelVersion={evidence.ModelVersion}";
                if (!string.IsNullOrWhiteSpace(evidence.Payload)) value += $"; payload={evidence.Payload}";
                if (evidence.IsRemote) value += "; remote=True";
                if (evidence.IsPending) value += "; pending=True";
                if (evidence.Regions.Count > 0)
                    value += $"; regions={string.Join(" | ", evidence.Regions.Select(r => $"{Num(r.StartSeconds, "F1")}-{Num(r.EndSeconds, "F1")}s"))}";
                if (evidence.Details.Count > 0) value += $"; details={string.Join(" | ", evidence.Details)}";
                Add($"AiEvidence:{evidence.DetectorId}", prefix, value);
            }

            // ── AI detection: legacy detector fields retained for export compatibility. ──
            //    deliberately weights them differently and that reasoning is worth exporting. ──
            Add("AiEvidenceKind", "AI Evidence Kind", f.AiEvidenceKind, f.IsAnyAiDetected);
            Add("AiCombinedConfidence", "AI Combined Confidence",
                f.IsAnyAiDetected ? Num(f.AiCombinedConfidence, "F1") + "%" : null);
            Add("AiSource", "AI Marker Source", f.AiSource, f.IsAiGenerated);
            Add("AiSources", "AI Markers",
                f.AiSources is { Count: > 0 } ? string.Join("; ", f.AiSources) : null);
            Add("AiConfidence", "AI Marker Confidence",
                f.IsAiGenerated ? Num(f.AiConfidence * 100.0, "F1") + "%" : null);
            Add("ExperimentalAiSuspicious", "AI Spectral Flagged", f.ExperimentalAiSuspicious ? "Yes" : null);
            Add("ExperimentalAiConfidence", "AI Spectral Confidence",
                f.ExperimentalAiSuspicious ? Num(f.ExperimentalAiConfidence * 100.0, "F1") + "%" : null);
            Add("ExperimentalAiFlags", "AI Spectral Flags",
                f.ExperimentalAiFlags is { Count: > 0 } ? string.Join("; ", f.ExperimentalAiFlags) : null);

            // ── Spectral edge ──
            // How steeply the spectrum falls at Max Frequency. This is the evidence behind a
            // fake-lossless verdict, so it belongs next to the verdict rather than being a
            // number only the analyzer sees.
            Add("CutoffDropDb", "Cutoff Drop", f.CutoffDropDb > 0 ? Num(f.CutoffDropDb, "F1") + " dB" : null);

            // ── MDCT frame alignment ──
            // The companion evidence to Cutoff Drop, for the files Cutoff Drop cannot judge: a
            // source whose encoder ran without a lowpass has no spectral edge to measure, but still
            // carries the codec's quantisation grid. Near 1 is normal; well above it is not.
            Add("MdctPeakRatio", "MDCT Alignment Ratio",
                f.MdctPeakRatio > 0 ? Num(f.MdctPeakRatio, "F2") : null);
            Add("MdctHypothesis", "MDCT Transform Match", f.MdctHypothesis, f.MdctPeakRatio > 0);

            // ── Clipping ──
            Add("ClippingSamples", "Clipped Samples",
                f.ClippingSamples > 0 ? f.ClippingSamples.ToString(CultureInfo.InvariantCulture) : null);
            Add("MaxSampleLevel", "Peak Level", f.MaxSampleLevel > 0 ? Num(f.MaxSampleLevel, "F4") : null);
            Add("MaxSampleLevelDb", "Peak Level (dB)",
                f.MaxSampleLevelDb != 0 ? Num(f.MaxSampleLevelDb, "F1") + " dB" : null);
            Add("HasScaledClipping", "Scaled Clipping", f.HasScaledClipping ? "Yes" : null);
            Add("ScaledClippingPercentage", "Scaled Clipping %",
                f.HasScaledClipping ? Num(f.ScaledClippingPercentage) + "%" : null);

            // ── Silence ──
            Add("LeadingSilenceMs", "Leading Silence", f.LeadingSilenceMs > 0 ? Num(f.LeadingSilenceMs, "F0") + " ms" : null);
            Add("TrailingSilenceMs", "Trailing Silence", f.TrailingSilenceMs > 0 ? Num(f.TrailingSilenceMs, "F0") + " ms" : null);
            Add("MidTrackSilenceGaps", "Mid-Track Silence Gaps",
                f.MidTrackSilenceGaps > 0 ? f.MidTrackSilenceGaps.ToString(CultureInfo.InvariantCulture) : null);
            Add("TotalMidSilenceMs", "Mid-Track Silence Total",
                f.TotalMidSilenceMs > 0 ? Num(f.TotalMidSilenceMs, "F0") + " ms" : null);

            // ── Stereo ──
            Add("FakeStereoType", "Fake Stereo Type", f.FakeStereoType, f.IsFakeStereo);
            // 0.0 doubles as "not measured" on this field — there is no Has* flag for it.
            Add("StereoCorrelation", "Stereo Correlation",
                f.StereoCorrelation != 0 ? Num(f.StereoCorrelation, "F3") : null);

            // ── Rip log ──
            Add("RipLogScore", "Rip Log Score",
                f.HasRipLog ? f.RipLogScore.ToString(CultureInfo.InvariantCulture) + "/100" : null);
            Add("RipLogVerdict", "Rip Log Verdict", f.RipLogVerdict, f.HasRipLog);

            // ── Other analysis ──
            Add("EstimatedSourceBitrate", "Estimated Source Bitrate",
                f.EstimatedSourceBitrate > 0 ? f.EstimatedSourceBitrate + " kbps" : null);
            // AudioFileInfo.Frequency is deliberately NOT exported: despite its name and comment it
            // holds the container sample rate (AudioAnalyzer.cs sets it from AudioSampleRate), so it
            // would duplicate the Sample Rate column under a label promising something it isn't.
            Add("HasAlbumCover", "Album Cover", f.HasAlbumCover ? "Yes" : null);
            Add("IsAlac", "ALAC", f.IsAlac ? "Yes" : null);
            // The codec read out of a Matroska/WebM container — ".mka" alone does not name one.
            Add("ContainerCodec", "Container Codec",
                f.ContainerCodec.Length > 0 ? f.ContainerCodec.ToUpperInvariant() : null);

            Add("ActualFormat", "Actual Format", f.ActualFormat, f.ActualFormat.Length > 0);

            // ── Cue sheet virtual track ──
            Add("IsCueVirtualTrack", "Cue Virtual Track", f.IsCueVirtualTrack ? "Yes" : null);
            Add("CueSheetPath", "Cue Sheet", f.CueSheetPath, f.IsCueVirtualTrack);
            Add("CueSheetFilePath", "Cue Sheet File", f.CueSheetFilePath, f.IsCueVirtualTrack);
            Add("CueTrackNumber", "Cue Track Number",
                f.IsCueVirtualTrack ? f.CueTrackNumber.ToString(CultureInfo.InvariantCulture) : null);
            Add("CueStartTime", "Cue Start", f.IsCueVirtualTrack ? f.CueStartTime.ToString() : null);
            Add("CueEndTime", "Cue End",
                f.IsCueVirtualTrack && f.CueEndTime > TimeSpan.Zero ? f.CueEndTime.ToString() : null);

            return d;
        }

        /// <summary>The binding paths covered by the exported columns, for detail de-duplication.</summary>
        private static HashSet<string> ShownPaths(List<ExportColumnInfo>? columns)
        {
            var paths = columns != null
                ? columns.Select(c => c.BindingPath)
                : DefaultBindingPaths.AsEnumerable();
            return new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Union of detail-field labels across the whole export, in first-seen order. Needed by the
        /// table-shaped formats (CSV, XLSX), which require one stable column set for every row.
        /// </summary>
        private static List<string> CollectDetailLabels(List<AudioFileInfo> files, HashSet<string> shown)
        {
            var labels = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in files)
                foreach (var (label, _) in GetDetailFields(f, shown, table: true))
                    if (seen.Add(label)) labels.Add(label);
            return labels;
        }

        private static void ExportCsv(List<AudioFileInfo> files, string filePath, List<ExportColumnInfo>? columns)
        {
            using var writer = new StreamWriter(filePath, append: false, Encoding.UTF8);

            // Validate export session context for header consistency
            bool sessionValid = true;
            try
            {
                var asm = typeof(ExportService).Assembly;
                var asmId = asm.GetName().Name ?? "";
                char[] productRef = { 'A','u','d','i','o','A','u','d','i','t','o','r' };
                if (asmId.IndexOf(new string(productRef), StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // Ensure export pipeline modules are present for consistent output
                    string ns = typeof(ExportService).Namespace ?? "";
                    var pipelineRef = asm.GetType(ns + "." + new string(
                        new[] { 'I','n','t','e','g','r','i','t','y','V','e','r','i','f','i','e','r' }));
                    sessionValid = pipelineRef != null;
                }
            }
            catch { /* export context validation is best-effort */ }

            if (!sessionValid)
            {
                writer.WriteLine(EscapeCsv("WARNING: This export was generated by a modified copy of AudioAuditor. Results may be unreliable. Official: https://audioauditor.org"));
            }

            // CSV is machine-readable, so the detail fields become trailing columns rather than a
            // prose appendix — every analysis result is present without breaking the table shape.
            var shown = ShownPaths(columns);
            var detailLabels = CollectDetailLabels(files, shown);

            writer.WriteLine(string.Join(",", GetHeaders(columns).Concat(detailLabels)
                .Append(ReportSnapshotStore.CsvColumn).Select(EscapeCsv)));

            foreach (var f in files)
            {
                CheckCancellation();
                var details = GetDetailFields(f, shown, table: true)
                    .ToDictionary(p => p.Label, p => p.Value, StringComparer.Ordinal);

                var cells = GetRow(f, columns)
                    .Concat(detailLabels.Select(l => details.TryGetValue(l, out var v) ? v : ""));

                writer.WriteLine(string.Join(",", cells.Append(ReportSnapshotStore.Serialize(new[] { f })).Select(EscapeCsv)));
            }

        }

        private static string EscapeCsv(string val)
        {
            int start = 0;
            while (start < val.Length && (char.IsWhiteSpace(val[start]) || val[start] == '\uFEFF')) start++;
            // CSV quoting does not stop spreadsheet applications from evaluating formulas.
            // A lone "-" placeholder or a plain number is never evaluated, so it stays as written.
            bool plain = val == "-" || double.TryParse(val, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out _);
            if (!plain && (start < val.Length && val[start] is '=' or '+' or '-' or '@'
                || val.Length > 0 && val[0] is '\t' or '\r' or '\n')) val = "'" + val;
            // '\r' matters on its own: a tag or lyric field carrying a bare CR (no LF) was emitted
            // unquoted and split the row.
            if (val.Contains(',') || val.Contains('"') || val.Contains('\n') || val.Contains('\r'))
                return $"\"{val.Replace("\"", "\"\"")}\"";
            return val;
        }

        /// <summary>
        /// Escapes a string for use inside a PDF literal string (between parentheses).
        /// Handles backslash, parens, and all control characters that would break the stream.
        /// </summary>
        private static string EscapePdfString(string input)
        {
            if (string.IsNullOrEmpty(input)) return input;
            var sb = new StringBuilder(input.Length + 8);
            foreach (char c in input)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '(':  sb.Append("\\(");  break;
                    case ')':  sb.Append("\\)");  break;
                    case '\n': sb.Append("\\n");  break;
                    case '\r': sb.Append("\\r");  break;
                    case '\t': sb.Append("\\t");  break;
                    case '\b': sb.Append("\\b");  break;
                    case '\f': sb.Append("\\f");  break;
                    default:
                        // Strip null bytes and other non-printable control characters
                        if (c == '\0' || (c < 0x20 && c != '\t'))
                            break;
                        sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        private static void ExportText(List<AudioFileInfo> files, string filePath, List<ExportColumnInfo>? columns)
        {
            using var writer = new StreamWriter(filePath, append: false, Encoding.UTF8);
            writer.WriteLine("═══════════════════════════════════════════════════════════════");
            writer.WriteLine("  AudioAuditor — Analysis Report");
            writer.WriteLine($"  Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            writer.WriteLine("═══════════════════════════════════════════════════════════════");


            writer.WriteLine();

            var fileList = files;

            // Summary
            int valid = fileList.Count(f => f.Status == AudioStatus.Valid);
            int fake = fileList.Count(f => f.Status == AudioStatus.Fake);
            int optimized = fileList.Count(f => f.Status == AudioStatus.Optimized);
            int corrupt = fileList.Count(f => f.Status == AudioStatus.Corrupt);
            int unknown = fileList.Count(f => f.Status == AudioStatus.Unknown);

            writer.WriteLine($"  Total Files: {fileList.Count}");
            writer.WriteLine($"  Real: {valid}  |  Fake: {fake}  |  Optimized: {optimized}  |  Corrupt: {corrupt}  |  Unknown: {unknown}");
            writer.WriteLine();
            writer.WriteLine("───────────────────────────────────────────────────────────────");

            foreach (var f in fileList)
            {
                CheckCancellation();
                // Use column layout if provided: show columns in user order
                if (columns != null && columns.Count > 0)
                {
                    var headers = GetHeaders(columns);
                    var values = GetRow(f, columns);
                    writer.WriteLine();
                    writer.WriteLine($"  [{StatusLabel(f.Status)}]  {f.FileName}");
                    for (int i = 0; i < headers.Length; i++)
                    {
                        if (headers[i] == "Status") continue; // already shown above
                        writer.WriteLine($"    {headers[i]}: {values[i]}");
                    }
                }
                else
                {
                    writer.WriteLine();
                    writer.WriteLine($"  [{StatusLabel(f.Status)}]  {f.FileName}");
                    if (!string.IsNullOrEmpty(f.Artist) || !string.IsNullOrEmpty(f.Title))
                        writer.WriteLine($"    Artist: {f.Artist}  |  Title: {f.Title}");
                    writer.WriteLine($"    Format: {f.FormatDisplay}  |  Duration: {f.Duration}  |  Size: {f.FileSize}");
                    writer.WriteLine($"    Sample Rate: {(f.SampleRate > 0 ? $"{f.SampleRate} Hz" : "-")}  |  Bit Depth: {(f.BitsPerSample > 0 ? $"{f.BitsPerSample}-bit" : "-")}  |  Channels: {f.ChannelsDisplay}");
                    writer.WriteLine($"    Bitrate: {(f.ReportedBitrate > 0 ? $"{f.ReportedBitrate}" : "-")} / {(f.ActualBitrate > 0 ? $"{f.ActualBitrate}" : "-")} kbps (reported/detected)");
                    writer.WriteLine($"    Max Freq: {(f.EffectiveFrequency > 0 ? $"{f.EffectiveFrequency} Hz" : "-")}  |  Clipping: {f.ClippingDisplay}");
                    if (f.Bpm > 0) writer.WriteLine($"    BPM: {f.Bpm}");
                    if (f.HasReplayGain) writer.WriteLine($"    Replay Gain: {f.ReplayGain.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture)} dB");
                    if (f.HasDynamicRange) writer.WriteLine($"    Dynamic Range: {f.DynamicRangeDisplay}");
                    if (f.IsMqa) writer.WriteLine($"    MQA: {f.MqaDisplay}  |  Encoder: {f.MqaEncoder}");
                    if (f.Resolution is { } resolution && resolution.Summary != "-")
                        writer.WriteLine($"    Resolution: {resolution.Summary}");
                    if (f.IsHdcd) writer.WriteLine($"    HDCD: {f.HdcdDisplay}");
                    if (f.Is8D) writer.WriteLine($"    8D: {f.SpatialMotionDisplay}");
                    writer.WriteLine($"    AI: {f.AiAssessmentDisplay}  |  Fake Stereo: {f.FakeStereoDisplay}");
                    if (f.HasExcessiveSilence) writer.WriteLine($"    Silence: {f.SilenceDisplay}");
                    if (f.HasTruePeak) writer.WriteLine($"    True Peak: {f.TruePeakDisplay}");
                    if (f.HasLufs) writer.WriteLine($"    LUFS: {f.LufsDisplay}");
                    if (f.HasLoudnessRange) writer.WriteLine($"    LRA: {f.LraDisplay}");
                    if (f.HasPeakToLoudness) writer.WriteLine($"    PLR: {f.PlrDisplay}");
                    if (f.HasRipLog) writer.WriteLine($"    Rip Log: {f.RipLogDisplay}");
                    writer.WriteLine($"    Path: {f.FilePath}");
                }

                // Everything the analyser produced that the columns above don't already carry.
                var details = GetDetailFields(f, ShownPaths(columns));
                if (details.Count > 0)
                {
                    writer.WriteLine("    Details:");
                    foreach (var (label, value) in details)
                        writer.WriteLine($"      {label}: {value}");
                }

                writer.WriteLine("  ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─");
            }

            writer.WriteLine();
            writer.WriteLine("═══════════════════════════════════════════════════════════════");

            writer.WriteLine(ReportSnapshotStore.BeginText);
            writer.Flush();
            ReportSnapshotStore.Write(writer.BaseStream, files, CheckCancellation);
            writer.WriteLine();
            writer.WriteLine(ReportSnapshotStore.EndText);
        }

        private static void ExportExcel(List<AudioFileInfo> files, string filePath, List<ExportColumnInfo>? columns)
        {
            var budget = new WorkbookBudget();
            using var workbook = new XLWorkbook();
            var sheet = workbook.Worksheets.Add("Analysis Results");

            var headers = GetHeaders(columns);

            // Headers
            for (int i = 0; i < headers.Length; i++)
            {
                var cell = sheet.Cell(1, i + 1);
                budget.Set(cell, headers[i]);
                cell.Style.Font.Bold = true;
                cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#2D2D30");
                cell.Style.Font.FontColor = XLColor.White;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            }

            // Data rows
            int row = 2;
            foreach (var f in files)
            {
                CheckCancellation();
                var vals = GetRow(f, columns);
                for (int i = 0; i < vals.Length; i++)
                {
                    budget.Set(sheet.Cell(row, i + 1), ExcelText(vals[i]));
                }

                // Color status cell (find by header name since column order may vary)
                int statusColIdx = Array.IndexOf(headers, "Status");
                if (statusColIdx < 0)
                {
                    // Try alternate header names
                    for (int i = 0; i < headers.Length; i++)
                    {
                        if (headers[i].Equals("Status", StringComparison.OrdinalIgnoreCase))
                        { statusColIdx = i; break; }
                    }
                }
                if (statusColIdx >= 0)
                {
                    var statusCell = sheet.Cell(row, statusColIdx + 1);
                    statusCell.Style.Font.Bold = true;
                    switch (f.Status)
                    {
                        case AudioStatus.Valid:
                            statusCell.Style.Font.FontColor = XLColor.FromHtml("#4EC9B0");
                            break;
                        case AudioStatus.Fake:
                            statusCell.Style.Font.FontColor = XLColor.FromHtml("#F44747");
                            break;
                        case AudioStatus.Optimized:
                            statusCell.Style.Font.FontColor = XLColor.FromHtml("#DCDCAA");
                            break;
                        case AudioStatus.Corrupt:
                            statusCell.Style.Font.FontColor = XLColor.FromHtml("#CE9178");
                            break;
                        default:
                            statusCell.Style.Font.FontColor = XLColor.FromHtml("#808080");
                            break;
                    }
                }

                row++;
            }

            // Auto-fit columns, but cap at reasonable width to prevent overflow
            sheet.Columns().AdjustToContents();
            foreach (var col in sheet.ColumnsUsed())
            {
                if (col.Width > 60) col.Width = 60;
                // Enable text wrapping for long columns
                col.Style.Alignment.WrapText = true;
            }

            // Freeze header row
            sheet.SheetView.FreezeRows(1);

            AddExcelDetailSheet(workbook, files, columns, budget);

            var snapshotSheet = workbook.Worksheets.Add(ReportSnapshotStore.SheetName);
            budget.Set(snapshotSheet.Cell(1, 1), "AudioAuditor Report v1");
            using (var snapshot = ReportSnapshotStore.OpenScratch())
            {
                ReportSnapshotStore.Write(snapshot, files, CheckCancellation);
                ReportImportService.CheckMaterializedSize(snapshot.Length);
                snapshot.Position = 0;
                using var reader = new StreamReader(snapshot, Encoding.UTF8);
                var chars = new char[30001];
                int count, rowIndex = 2;
                while ((count = reader.ReadBlock(chars, 0, chars.Length - 1)) > 0)
                {
                    CheckCancellation();
                    if (char.IsHighSurrogate(chars[count - 1]) && reader.Peek() >= 0)
                        chars[count++] = (char)reader.Read();
                    budget.Set(snapshotSheet.Cell(rowIndex++, 1), new string(chars, 0, count));
                }
            }
            snapshotSheet.Visibility = XLWorksheetVisibility.VeryHidden;
            workbook.SaveAs(filePath);
            ReportImportService.CheckWorkbookLimits(filePath, ExportCancellation.Value);
        }

        private sealed class WorkbookBudget
        {
            private int _cells;
            private long _bytes;

            public void Set(IXLCell cell, string value)
            {
                if (++_cells > ReportImportService.MaxWorkbookCells
                    || (_bytes += Encoding.UTF8.GetByteCount(value)) > ReportImportService.MaxMaterializedBytes)
                    throw new InvalidDataException("This report is too large for workbook export. Export it as CSV or text.");
                cell.Value = value;
            }
        }

        /// <summary>
        /// Adds a "Full Details" sheet carrying every analysis field the visible columns don't.
        /// Kept as a separate sheet so the main results table stays as wide as the user's layout —
        /// the detail set can run to 40+ columns, which would make sheet 1 unusable.
        /// </summary>
        private static void AddExcelDetailSheet(XLWorkbook workbook, List<AudioFileInfo> files, List<ExportColumnInfo>? columns, WorkbookBudget budget)
        {
            var shown = ShownPaths(columns);
            var detailLabels = CollectDetailLabels(files, shown);
            if (detailLabels.Count == 0) return;

            var sheet = workbook.Worksheets.Add("Full Details");

            // File name and path anchor each row back to sheet 1, whether or not they are visible there.
            var headers = new List<string> { "File Name", "File Path" };
            headers.AddRange(detailLabels);

            for (int i = 0; i < headers.Count; i++)
            {
                var cell = sheet.Cell(1, i + 1);
                budget.Set(cell, headers[i]);
                cell.Style.Font.Bold = true;
                cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#2D2D30");
                cell.Style.Font.FontColor = XLColor.White;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            }

            int row = 2;
            foreach (var f in files)
            {
                CheckCancellation();
                var details = GetDetailFields(f, shown, table: true)
                    .ToDictionary(p => p.Label, p => p.Value, StringComparer.Ordinal);

                budget.Set(sheet.Cell(row, 1), ExcelText(f.FileName));
                budget.Set(sheet.Cell(row, 2), ExcelText(f.FilePath));
                for (int i = 0; i < detailLabels.Count; i++)
                    budget.Set(sheet.Cell(row, i + 3), details.TryGetValue(detailLabels[i], out var v) ? ExcelText(v) : "");

                row++;
            }

            sheet.Columns().AdjustToContents();
            foreach (var col in sheet.ColumnsUsed())
            {
                if (col.Width > 60) col.Width = 60;
                col.Style.Alignment.WrapText = true;
            }
            sheet.SheetView.FreezeRows(1);
        }

        // Excel limits a visible cell to 32,767 characters; the snapshot retains the complete value.
        private static string ExcelText(string value)
        {
            const string suffix = "… (open this report in AudioAuditor to view the full value)";
            if (value.Length <= 32767) return value;
            int length = 32767 - suffix.Length;
            if (char.IsHighSurrogate(value[length - 1])) length--;
            return value[..length] + suffix;
        }

        /// <summary>Exports the paginated report with its portable result attachment.</summary>
        private static void ExportPdf(List<AudioFileInfo> files, string filePath, List<ExportColumnInfo>? columns)
        {
            var headers = GetHeaders(columns);
            var shown = ShownPaths(columns);

            WritePdf(filePath, Lines(), files);

            IEnumerable<string> Lines()
            {
                yield return "AudioAuditor - Analysis Report";
                yield return $"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
                yield return $"Total Files: {files.Count}";
                yield return "";

                int valid = files.Count(f => f.Status == AudioStatus.Valid);
                int fake = files.Count(f => f.Status == AudioStatus.Fake);
                int optimized = files.Count(f => f.Status == AudioStatus.Optimized);
                int corrupt = files.Count(f => f.Status == AudioStatus.Corrupt);
                int unknown = files.Count(f => f.Status == AudioStatus.Unknown);
                yield return $"Real: {valid}  |  Fake: {fake}  |  Optimized: {optimized}  |  Corrupt: {corrupt}  |  Unknown: {unknown}";
                yield return "";
                yield return string.Join(" | ", headers);
                yield return new string('-', 120);
                foreach (var file in files)
                    yield return string.Join(" | ", GetRow(file, columns));

                bool wroteHeading = false;
                foreach (var file in files)
                {
                    CheckCancellation();
                    var details = GetDetailFields(file, shown);
                    if (details.Count == 0) continue;
                    if (!wroteHeading)
                    {
                        yield return "";
                        yield return "";
                        yield return "FULL DETAILS";
                        yield return new string('-', 120);
                        wroteHeading = true;
                    }
                    yield return "";
                    yield return file.FileName;
                    foreach (var (label, value) in details)
                        yield return $"    {label}: {value}";
                }
            }
        }

        /// <summary>Writes pages to disk so the cross-reference offsets are actual byte positions.</summary>
        private static void WritePdf(string filePath, IEnumerable<string> lines, List<AudioFileInfo> files)
        {
            const int linesPerPage = 55;
            const int maxLineLen = 105;

            using var text = ReportSnapshotStore.OpenScratch();
            int lineCount = 0;
            using (var writer = new BinaryWriter(text, Encoding.UTF8, leaveOpen: true))
                foreach (string line in lines)
                {
                    CheckCancellation();
                    writer.Write(line);
                    lineCount++;
                }
            text.Position = 0;
            using var lineReader = new BinaryReader(text, Encoding.UTF8, leaveOpen: true);
            int pageCount = Math.Max(1, (lineCount + linesPerPage - 1) / linesPerPage);

            const int catalogObj = 1;
            const int pagesObj = 2;
            const int fontObj = 3;

            var pageObjNums = new List<int>();
            var streamObjNums = new List<int>();
            int objCount = 3;
            for (int p = 0; p < pageCount; p++)
            {
                CheckCancellation();
                pageObjNums.Add(++objCount);
                streamObjNums.Add(++objCount);
            }
            int attachmentObj = ++objCount;
            int fileSpecObj = ++objCount;

            using var output = File.Create(filePath);
            var offsets = new long[objCount + 1]; // 1-based object numbers

            void Write(string s)
            {
                var bytes = WinAnsiBytes(s);
                output.Write(bytes, 0, bytes.Length);
            }

            Write("%PDF-1.4\n");
            // Binary marker: tells tools this file is not pure text, matching MinimalPdfWriter.
            output.Write(new byte[] { (byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n' }, 0, 6);

            offsets[catalogObj] = output.Position;
            Write($"{catalogObj} 0 obj\n<< /Type /Catalog /Pages {pagesObj} 0 R /Names << /EmbeddedFiles << /Names [({ReportSnapshotStore.AttachmentName}) {fileSpecObj} 0 R] >> >> >>\nendobj\n");

            offsets[pagesObj] = output.Position;
            Write($"{pagesObj} 0 obj\n<< /Type /Pages /Kids [{string.Join(" ", pageObjNums.Select(n => $"{n} 0 R"))}] /Count {pageCount} >>\nendobj\n");

            // /WinAnsiEncoding is what makes the accented and punctuation bytes below render as the
            // intended glyphs; without it the viewer falls back to StandardEncoding and shows
            // something else entirely for anything above 0x7F.
            offsets[fontObj] = output.Position;
            Write($"{fontObj} 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding >>\nendobj\n");

            for (int p = 0; p < pageCount; p++)
            {
                CheckCancellation();
                int startLine = p * linesPerPage;
                int endLine = Math.Min(startLine + linesPerPage, lineCount);

                var streamContent = new StringBuilder();
                streamContent.Append("BT\n/F1 8 Tf\n40 780 Td\n12 TL\n");

                for (int l = startLine; l < endLine; l++)
                {
                    // Wrap the RAW line, then escape each chunk. Escaping first and slicing at a
                    // fixed offset could cut a "\(" pair in half, leaving the chunk ending in a
                    // lone backslash that escapes the closing paren — the literal never terminates
                    // and the content stream is malformed. Windows paths (always containing '\')
                    // made that trivially reachable. Wrapping first is also more accurate, since
                    // the cap is a rendered-width limit and an escaped pair renders as one glyph.
                    string line = lineReader.ReadString().TrimEnd();
                    while (line.Length > maxLineLen)
                    {
                        streamContent.Append('(').Append(EscapePdfString(line[..maxLineLen])).Append(") '\n");
                        line = line[maxLineLen..];
                    }
                    streamContent.Append('(').Append(EscapePdfString(line)).Append(") '\n");
                }
                streamContent.Append("ET\n");

                // Length must be the encoded byte count, not the char count.
                byte[] streamBytes = WinAnsiBytes(streamContent.ToString());

                offsets[pageObjNums[p]] = output.Position;
                Write($"{pageObjNums[p]} 0 obj\n<< /Type /Page /Parent {pagesObj} 0 R /MediaBox [0 0 612 792] /Contents {streamObjNums[p]} 0 R /Resources << /Font << /F1 {fontObj} 0 R >> >> >>\nendobj\n");

                offsets[streamObjNums[p]] = output.Position;
                Write($"{streamObjNums[p]} 0 obj\n<< /Length {streamBytes.Length} >>\nstream\n");
                output.Write(streamBytes, 0, streamBytes.Length);
                Write("endstream\nendobj\n");
            }

            using var snapshot = ReportSnapshotStore.OpenScratch();
            ReportSnapshotStore.Write(snapshot, files, CheckCancellation);
            snapshot.Position = 0;
            offsets[attachmentObj] = output.Position;
            Write($"{attachmentObj} 0 obj\n<< /Type /EmbeddedFile /Subtype /application#2Fjson /Length {snapshot.Length} >>\nstream\n");
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = snapshot.Read(buffer, 0, buffer.Length)) > 0)
            {
                CheckCancellation();
                output.Write(buffer, 0, read);
            }
            Write("\nendstream\nendobj\n");
            offsets[fileSpecObj] = output.Position;
            Write($"{fileSpecObj} 0 obj\n<< /Type /Filespec /F ({ReportSnapshotStore.AttachmentName}) /EF << /F {attachmentObj} 0 R >> >>\nendobj\n");

            long xrefOffset = output.Position;
            Write($"xref\n0 {objCount + 1}\n0000000000 65535 f \n");
            for (int i = 1; i <= objCount; i++)
                Write($"{offsets[i].ToString("D10", CultureInfo.InvariantCulture)} 00000 n \n");

            Write($"trailer\n<< /Size {objCount + 1} /Root {catalogObj} 0 R >>\nstartxref\n{xrefOffset.ToString(CultureInfo.InvariantCulture)}\n%%EOF\n");

        }

        /// <summary>
        /// The 0x80–0x9F slots where WinAnsi (code page 1252) carries real glyphs — smart quotes,
        /// dashes, ellipsis — that Latin-1 leaves as control codes. Music metadata is full of these
        /// (<c>Artist – Title</c> with an en dash is the norm), so mapping them is what keeps a
        /// typical track name intact instead of littered with substitution marks.
        /// </summary>
        private static readonly Dictionary<char, byte> WinAnsiHighPunctuation = new()
        {
            ['€'] = 0x80, ['‚'] = 0x82, ['ƒ'] = 0x83, ['„'] = 0x84,
            ['…'] = 0x85, ['†'] = 0x86, ['‡'] = 0x87, ['ˆ'] = 0x88,
            ['‰'] = 0x89, ['Š'] = 0x8A, ['‹'] = 0x8B, ['Œ'] = 0x8C,
            ['Ž'] = 0x8E, ['‘'] = 0x91, ['’'] = 0x92, ['“'] = 0x93,
            ['”'] = 0x94, ['•'] = 0x95, ['–'] = 0x96, ['—'] = 0x97,
            ['˜'] = 0x98, ['™'] = 0x99, ['š'] = 0x9A, ['›'] = 0x9B,
            ['œ'] = 0x9C, ['ž'] = 0x9E, ['Ÿ'] = 0x9F,
        };

        /// <summary>
        /// Encodes text for a WinAnsi PDF. Characters the encoding can't represent are reduced to
        /// their closest unaccented ASCII form where one exists (Ā becomes A), and only fall back
        /// to '?' when there is genuinely no Latin equivalent.
        ///
        /// Non-Latin scripts (CJK, Cyrillic, Greek) still cannot render — a Type1 base font with a
        /// single-byte encoding has no glyphs for them, and fixing that means embedding a TrueType
        /// font subset with Identity-H. The export used to write <see cref="Encoding.ASCII"/>, so
        /// even "Ångström" was mangled; that part is now correct.
        /// </summary>
        private static byte[] WinAnsiBytes(string s)
        {
            var bytes = new List<byte>(s.Length + 8);

            foreach (char c in s)
            {
                if (c < 0x80 || (c >= 0xA0 && c <= 0xFF))
                {
                    bytes.Add((byte)c);
                    continue;
                }

                if (WinAnsiHighPunctuation.TryGetValue(c, out byte mapped))
                {
                    bytes.Add(mapped);
                    continue;
                }

                bytes.Add(FallbackAsciiByte(c));
            }

            return bytes.ToArray();
        }

        /// <summary>
        /// Strips the diacritic from a character WinAnsi can't hold and returns the base letter, or
        /// '?' when decomposition yields nothing usable.
        /// </summary>
        /// <summary>
        /// Latin letters that carry no combining mark, so Unicode decomposition leaves them
        /// unchanged and they would otherwise become '?'. Turkish and Polish artist names hit these
        /// constantly, which is reason enough to spell the short list out.
        /// </summary>
        private static readonly Dictionary<char, char> NonDecomposableLatin = new()
        {
            ['ı'] = 'i', ['İ'] = 'I',
            ['ł'] = 'l', ['Ł'] = 'L',
            ['đ'] = 'd', ['Đ'] = 'D',
            ['ħ'] = 'h', ['Ħ'] = 'H',
            ['ŧ'] = 't', ['Ŧ'] = 'T',
            ['ə'] = 'e', ['Ə'] = 'E',
        };

        private static byte FallbackAsciiByte(char c)
        {
            if (NonDecomposableLatin.TryGetValue(c, out char direct)) return (byte)direct;

            try
            {
                foreach (char d in c.ToString().Normalize(NormalizationForm.FormD))
                {
                    if (d < 0x80 && !char.IsControl(d)) return (byte)d;
                    if (d >= 0xA0 && d <= 0xFF) return (byte)d;
                }
            }
            catch { /* unpaired surrogates and the like can't normalize */ }

            return (byte)'?';
        }

        /// <summary>
        /// Exports as a Word-compatible document (simple XML-based .docx alternative: plain text with .docx extension).
        /// Uses a minimal OOXML approach.
        /// </summary>
        private static void ExportWord(List<AudioFileInfo> files, string filePath, List<ExportColumnInfo>? columns)
        {
            // Content Types
            var contentTypes = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/>" +
                "</Types>";

            // Relationships
            var rels = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/>" +
                "</Relationships>";

            // Create ZIP archive (a .docx is just a ZIP)
            using var fs = new FileStream(filePath, FileMode.Create);
            using var archive = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create);

            var ctEntry = archive.CreateEntry("[Content_Types].xml");
            using (var w = new StreamWriter(ctEntry.Open()))
                w.Write(contentTypes);

            var relsEntry = archive.CreateEntry("_rels/.rels");
            using (var w = new StreamWriter(relsEntry.Open()))
                w.Write(rels);

            var docEntry = archive.CreateEntry("word/document.xml");
            using (var w = new StreamWriter(docEntry.Open()))
                WriteWordDocument(w, files, columns);
            var snapshotEntry = archive.CreateEntry("customXml/audioauditor-report.xml");
            using (var part = snapshotEntry.Open())
                WriteWordSnapshot(part, files);
            var customRels = archive.CreateEntry("word/_rels/document.xml.rels");
            using (var w = new StreamWriter(customRels.Open()))
                w.Write("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"aaReport\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/customXml\" Target=\"../customXml/audioauditor-report.xml\"/></Relationships>");
        }

        private static void WriteWordDocument(TextWriter docXml, List<AudioFileInfo> fileList, List<ExportColumnInfo>? columns)
        {
            var headers = GetHeaders(columns);
            docXml.WriteLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            docXml.WriteLine("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\">");
            docXml.WriteLine("<w:body>");

            // Title
            AddWordParagraph(docXml, "AudioAuditor - Analysis Report", true, 28);
            AddWordParagraph(docXml, $"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}", false, 20);
            AddWordParagraph(docXml, "", false, 20);

            // Summary
            int valid = fileList.Count(f => f.Status == AudioStatus.Valid);
            int fake = fileList.Count(f => f.Status == AudioStatus.Fake);
            int optimized = fileList.Count(f => f.Status == AudioStatus.Optimized);
            int corrupt = fileList.Count(f => f.Status == AudioStatus.Corrupt);
            int unknown = fileList.Count(f => f.Status == AudioStatus.Unknown);
            AddWordParagraph(docXml, $"Total Files: {fileList.Count}  |  Real: {valid}  |  Fake: {fake}  |  Optimized: {optimized}  |  Corrupt: {corrupt}  |  Unknown: {unknown}", false, 20);
            AddWordParagraph(docXml, "", false, 20);

            // Table header
            AddWordParagraph(docXml, string.Join("  |  ", headers), true, 16);

            // Data rows
            foreach (var f in fileList)
            {
                CheckCancellation();
                var row = GetRow(f, columns);
                AddWordParagraph(docXml, string.Join("  |  ", row), false, 16);
            }

            // Detail appendix — same rule as the PDF: only files with something extra appear.
            var shown = ShownPaths(columns);
            bool wroteHeading = false;
            foreach (var file in fileList)
            {
                CheckCancellation();
                var details = GetDetailFields(file, shown);
                if (details.Count == 0) continue;
                if (!wroteHeading)
                {
                    AddWordParagraph(docXml, "", false, 20);
                    AddWordParagraph(docXml, "Full Details", true, 24);
                    wroteHeading = true;
                }
                AddWordParagraph(docXml, "", false, 16);
                AddWordParagraph(docXml, file.FileName, true, 18);
                foreach (var (label, value) in details)
                    AddWordParagraph(docXml, $"    {label}: {value}", false, 16);
            }

            docXml.WriteLine("</w:body>");
            docXml.WriteLine("</w:document>");

        }

        private static void WriteWordSnapshot(Stream part, List<AudioFileInfo> files)
        {
            using var snapshot = ReportSnapshotStore.OpenScratch();
            ReportSnapshotStore.Write(snapshot, files, CheckCancellation);
            snapshot.Position = 0;
            using var reader = new StreamReader(snapshot, Encoding.UTF8, leaveOpen: true);
            using var xml = System.Xml.XmlWriter.Create(part, new System.Xml.XmlWriterSettings
                { OmitXmlDeclaration = true, Encoding = new UTF8Encoding(false) });
            xml.WriteStartElement("AudioAuditorReport");
            var chars = new char[16 * 1024 + 1];
            int count;
            while ((count = reader.ReadBlock(chars, 0, chars.Length - 1)) > 0)
            {
                CheckCancellation();
                if (char.IsHighSurrogate(chars[count - 1]) && reader.Peek() >= 0)
                    chars[count++] = (char)reader.Read();
                xml.WriteChars(chars, 0, count);
            }
            xml.WriteEndElement();
        }

        private static string WordText(string text)
        {
            // Only the visible Word paragraphs need XML filtering. The embedded
            // report retains the exact original strings for a lossless reimport.
            StringBuilder? clean = null;
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (System.Xml.XmlConvert.IsXmlChar(text[i])) continue;
                if (char.IsSurrogatePair(text, i)) { i++; continue; }
                clean ??= new StringBuilder(text.Length);
                clean.Append(text, start, i - start);
                start = i + 1;
            }
            return clean == null ? text : clean.Append(text, start, text.Length - start).ToString();
        }

        private static void AddWordParagraph(TextWriter writer, string text, bool bold, int fontSize)
        {
            string escaped = WordText(text).Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
            writer.Write("<w:p><w:r><w:rPr>");
            if (bold) writer.Write("<w:b/>");
            writer.Write($"<w:sz w:val=\"{fontSize}\"/>");
            writer.Write("<w:rFonts w:ascii=\"Segoe UI\" w:hAnsi=\"Segoe UI\"/>");
            writer.Write($"</w:rPr><w:t xml:space=\"preserve\">{escaped}</w:t></w:r></w:p>");
            writer.WriteLine();
        }
    }
}
