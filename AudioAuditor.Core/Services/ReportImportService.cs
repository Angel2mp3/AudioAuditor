using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using AudioQualityChecker.Models;
using ClosedXML.Excel;

namespace AudioQualityChecker.Services;

public sealed record ReportImportResult(List<AudioFileInfo> Rows, List<string> Warnings);

/// <summary>Reads saved results without decoding audio or invoking analysis services.</summary>
public static partial class ReportImportService
{
    private static readonly ReportAudioAccess LocalAudioOnly = new();
    public static bool IsReportPath(string path) => Path.GetExtension(path).ToLowerInvariant()
        is ".csv" or ".txt" or ".xlsx" or ".pdf" or ".docx" or ".json" or ".jsonl";

    public static ReportImportResult Read(string path, CancellationToken cancellationToken = default) => Read(path, cancellationToken, null);

    public static ReportImportResult Read(string path, CancellationToken cancellationToken, ReportAudioAccess? audioAccess,
        bool probeAudio = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        if (new FileInfo(path).Length > ReportSnapshotStore.MaxBytes)
            throw new InvalidDataException("This report exceeds the 512 MiB import limit.");
        var warnings = new List<string>();
        List<AudioFileInfo> rows;
        try
        {
            rows = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".csv" => ReadCsvFile(path, warnings, cancellationToken),
                ".txt" => ReadTextFile(path, warnings, cancellationToken),
                ".xlsx" => ReadExcel(path, warnings, cancellationToken),
                ".docx" => ReadWord(path, warnings, cancellationToken),
                ".pdf" => ReadPdfFile(path, warnings, cancellationToken),
                ".json" => ReadJsonFile(path, cancellationToken),
                ".jsonl" => ReadJsonLines(path, warnings, cancellationToken),
                _ => throw new InvalidDataException("This file is not a supported AudioAuditor report.")
            };
            if (rows.Count > MaxRows) throw new InvalidDataException("The report contains more than 50,000 result rows.");
            var availability = new Dictionary<(string Path, string Cue), bool>();
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReportSnapshotStore.Validate(row);
                row.ImportedReportPath = path;
                try
                {
                    if (row.FilePath.Length == 0 && !row.IsCueVirtualTrack && row.FolderPath.Length > 0 && row.FileName.Length > 0)
                        row.FilePath = Path.Combine(row.FolderPath, row.FileName);
                    if (!string.IsNullOrWhiteSpace(row.FilePath) && !Path.IsPathRooted(row.FilePath))
                        row.FilePath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, row.FilePath));
                    if (!string.IsNullOrWhiteSpace(row.CueSheetPath) && !Path.IsPathRooted(row.CueSheetPath))
                        row.CueSheetPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, row.CueSheetPath));
                    if (!string.IsNullOrWhiteSpace(row.CueSheetFilePath) && !Path.IsPathRooted(row.CueSheetFilePath))
                        row.CueSheetFilePath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, row.CueSheetFilePath));
                    if (row.FileName.Length == 0) row.FileName = Path.GetFileName(row.FilePath);
                    if (row.FileName.Length == 0) row.FileName = row.Title.Length > 0 ? row.Title : "Report row";
                    if (row.FolderPath.Length == 0) row.FolderPath = Path.GetDirectoryName(row.FilePath) ?? "";
                    CueVirtualTracks.Register(row);
                    if (probeAudio)
                    {
                        var key =(row.FilePath, row.IsCueVirtualTrack + ":" + row.CueSheetPath);
                        if (!availability.TryGetValue(key, out bool readable))
                            availability[key] = readable = CanReadAudio(row, audioAccess);
                        row.ImportedAudioUnavailable = !readable;
                    }
                    else row.ImportedAudioUnavailable = true;
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
                {
                    row.ImportedAudioUnavailable = true;
                    if (row.FileName.Length == 0) row.FileName = row.Title.Length > 0 ? row.Title : "Report row";
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or XmlException or FormatException or ArgumentException)
        { throw new InvalidDataException("The report is damaged or is not a recognizable AudioAuditor export.", ex); }
        cancellationToken.ThrowIfCancellationRequested();
        return new(rows, warnings.Distinct().ToList());
    }

    public static bool CanReadAudio(AudioFileInfo row) => CanReadAudio(row, null);

    public static bool CanReadAudio(AudioFileInfo row, ReportAudioAccess? audioAccess)
    {
        if (!(audioAccess ?? LocalAudioOnly).Allows(row)) return false;
        string path = row.FilePath;
        if (row.IsCueVirtualTrack && path.LastIndexOf("#CUE", StringComparison.OrdinalIgnoreCase) is int cut && cut >= 0)
            path = path[..cut];
        try
        {
            if (!ReportAudioAccess.IsRegularFile(path)
                || !string.IsNullOrWhiteSpace(row.CueSheetPath) && !ReportAudioAccess.IsRegularFile(row.CueSheetPath)) return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return stream.CanRead;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
    }

    private static List<AudioFileInfo> ReadCsvFile(string path, List<string> warnings, CancellationToken token)
    {
        using var input = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 64 * 1024);
        using var records = ParseCsvRecords(input, token).GetEnumerator();
        bool hasHeader = records.MoveNext();
        if (hasHeader && records.Current.Count == 1 && records.Current[0].StartsWith("WARNING:", StringComparison.Ordinal))
            hasHeader = records.MoveNext();
        if (!hasHeader) throw new InvalidDataException("The report has no table header.");
        var headers = records.Current;
        int snapshotIndex = headers.IndexOf(ReportSnapshotStore.CsvColumn);
        if (snapshotIndex >= 0)
        {
            var rows = new List<AudioFileInfo>();
            var budget = new RowBudget();
            while (records.MoveNext())
            {
                token.ThrowIfCancellationRequested();
                var record = records.Current;
                if (record.Count != headers.Count || string.IsNullOrWhiteSpace(record[snapshotIndex]))
                    throw new InvalidDataException("A report row is missing its saved analysis data.");
                budget.Add(RecordBytes(record));
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(record[snapshotIndex]));
                var saved = ReadJsonRows(stream, snapshotOnly: true, token);
                if (saved.Count != 1) throw new InvalidDataException("Invalid CSV report snapshot.");
                rows.Add(saved[0]);
            }
            return rows;
        }
        LegacyWarning(warnings);
        return ReadTable(headers, Rest(), token, warnings);

        IEnumerable<List<string>> Rest()
        {
            while (records.MoveNext()) yield return records.Current;
        }
    }

    internal static List<List<string>> ParseCsv(string text, CancellationToken token)
        => ParseCsvRecords(new StringReader(text), token).ToList();

    private static long RecordBytes(IEnumerable<string> record)
        => record.Sum(value => (long)Encoding.UTF8.GetByteCount(value) + 1);

    private static IEnumerable<List<string>> ParseCsvRecords(TextReader input, CancellationToken token)
    {
        var row = new List<string>();
        var cell = new StringBuilder();
        bool quoted = false, closed = false;
        bool first = true;
        int chars = 0, next;
        while ((next = input.Read()) >= 0)
        {
            char c = (char)next;
            if (first)
            {
                first = false;
                if (c == '\uFEFF') continue;
            }
            if ((chars & 4095) == 0) token.ThrowIfCancellationRequested();
            if (++chars > MaxRecordBytes)
                throw new InvalidDataException("A CSV record exceeds the 8 MiB record limit.");
            if (quoted)
            {
                if (c == '"' && input.Peek() == '"') { cell.Append('"'); input.Read(); }
                else if (c == '"') { quoted = false; closed = true; }
                else cell.Append(c);
            }
            else if (c == '"' && cell.Length == 0 && !closed) quoted = true;
            else if (c is ',' or '\n' or '\r')
            {
                row.Add(cell.ToString()); cell.Clear(); closed = false;
                if (c == ',') continue;
                if (c == '\r' && input.Peek() == '\n') input.Read();
                if (row.Count > 1 || row[0].Length > 0) yield return row;
                row = new();
                chars = 0;
            }
            else
            {
                if (closed) throw new InvalidDataException("Unexpected text after a quoted CSV field.");
                cell.Append(c);
            }
        }
        if (quoted) throw new InvalidDataException("The CSV report ends inside a quoted field.");
        if (closed || cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); yield return row; }
    }

    private static List<AudioFileInfo> ReadText(string text, List<string> warnings, CancellationToken token)
    {
        int marker = text.LastIndexOf(ReportSnapshotStore.BeginText, StringComparison.Ordinal);
        if (marker >= 0)
        {
            int end = text.IndexOf(ReportSnapshotStore.EndText, marker, StringComparison.Ordinal);
            if (end < 0) throw new InvalidDataException("The report snapshot is incomplete.");
            using var snapshot = new MemoryStream(Encoding.UTF8.GetBytes(text[(marker + ReportSnapshotStore.BeginText.Length)..end]));
            return ReadJsonRows(snapshot, snapshotOnly: true, token);
        }
        LegacyWarning(warnings);
        return ReadLegacyText(text, token);
    }

    private static List<AudioFileInfo> ReadExcel(string path, List<string> warnings, CancellationToken token)
    {
        // Check expanded package size before ClosedXML opens the workbook.
        CheckWorkbookLimits(path, token);
        using var workbook = new XLWorkbook(path);
        if (workbook.Worksheets.TryGetWorksheet(ReportSnapshotStore.SheetName, out var snapshotSheet))
        {
            if (ExcelText(snapshotSheet.Cell(1, 1)) != "AudioAuditor Report v1")
                throw new InvalidDataException("The report snapshot version is unsupported.");
            int last = snapshotSheet.LastRowUsed()?.RowNumber() ?? 1;
            CheckWorksheetSize(last, 1);
            using var scratch = ReportSnapshotStore.OpenScratch();
            using (var writer = new StreamWriter(scratch, new UTF8Encoding(false), leaveOpen: true))
                for (int r = 2; r <= last; r++)
                {
                    token.ThrowIfCancellationRequested();
                    writer.Write(ExcelText(snapshotSheet.Cell(r, 1)));
                    CheckMaterializedSize(scratch.Position);
                }
            CheckMaterializedSize(scratch.Length);
            scratch.Position = 0;
            return ReadJsonRows(scratch, snapshotOnly: true, token);
        }
        LegacyWarning(warnings);
        var main = workbook.Worksheets.First();
        int width = main.LastColumnUsed()?.ColumnNumber() ?? 1;
        int height = main.LastRowUsed()?.RowNumber() ?? 1;
        CheckWorksheetSize(height, width);
        if (height > MaxRows + 1) throw new InvalidDataException("The report contains more than 50,000 result rows.");
        var headers = main.Row(1).Cells(1, width).Select(ExcelText).ToList();
        var rows = ReadTable(headers, Enumerable.Range(2, height - 1)
            .Select(r => headers.Select((_, c) => ExcelText(main.Cell(r, c + 1))).ToList()), token, warnings);
        if (workbook.Worksheets.TryGetWorksheet("Full Details", out var details))
        {
            int detailWidth = details.LastColumnUsed()?.ColumnNumber() ?? 1;
            int detailHeight = details.LastRowUsed()?.RowNumber() ?? 1;
            CheckWorksheetSize(detailHeight, detailWidth);
            var keys = details.Row(1).Cells(1, detailWidth).Select(ExcelText).ToArray();
            var budget = new RowBudget();
            for (int i = 0; i < rows.Count && i + 2 <= detailHeight; i++)
            {
                token.ThrowIfCancellationRequested();
                var values = keys.Select((_, index) => ExcelText(details.Cell(i + 2, index + 1))).ToArray();
                budget.Add(RecordBytes(values));
                for (int c = 0; c < keys.Length; c++) ApplyField(rows[i], keys[c], values[c]);
            }
        }
        return rows;
    }

    private static void CheckWorksheetSize(int rows, int columns)
    {
        if ((long)rows * columns > MaxWorkbookCells)
            throw new InvalidDataException("The workbook exceeds the one-million-cell import limit.");
    }

    private static string ExcelText(IXLCell cell)
    {
        if (cell.HasFormula) throw new InvalidDataException("Report cells must contain saved values rather than spreadsheet formulas.");
        return cell.GetString();
    }

    private static void CheckPackage(ZipArchive archive, CancellationToken token, bool workbook = false)
    {
        long total = 0;
        int cells = 0, sharedStrings = 0;
        if (archive.Entries.Count > 10_000) throw new InvalidDataException("The report package contains too many parts.");
        var buffer = new byte[64 * 1024];
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Length > MaxMaterializedBytes - total) CheckMaterializedSize(MaxMaterializedBytes + 1L);
            long start = total;
            using (var part = entry.Open())
            {
                int count;
                while ((count = part.Read(buffer, 0, buffer.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    CheckMaterializedSize(total += count);
                }
            }
            if (total - start != entry.Length)
                throw new InvalidDataException("The report package has an incomplete part.");
            if (!workbook || !entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;
            bool worksheet = entry.FullName.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase);
            bool strings = entry.FullName.Equals("xl/sharedStrings.xml", StringComparison.OrdinalIgnoreCase);
            if (!worksheet && !strings) continue;
            using var stream = entry.Open();
            using var xml = XmlReader.Create(stream, new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxMaterializedBytes });
            while (xml.Read())
            {
                token.ThrowIfCancellationRequested();
                if (xml.NodeType == XmlNodeType.Element
                    && (worksheet && xml.LocalName == "c" && ++cells > MaxWorkbookCells
                        || strings && xml.LocalName == "si" && ++sharedStrings > MaxWorkbookCells))
                    throw new InvalidDataException("The workbook exceeds the one-million-cell import limit.");
            }
        }
    }

    internal static void CheckWorkbookLimits(string path, CancellationToken token)
    {
        using var package = ZipFile.OpenRead(path);
        CheckPackage(package, token, workbook: true);
    }

    private static XDocument ReadXml(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxMaterializedBytes });
        return XDocument.Load(reader);
    }

    private static List<AudioFileInfo> ReadWord(string path, List<string> warnings, CancellationToken token)
    {
        using var archive = ZipFile.OpenRead(path);
        CheckPackage(archive, token);
        var snapshot = archive.GetEntry("customXml/audioauditor-report.xml");
        if (snapshot != null) return ReadWordSnapshot(snapshot, token);
        var entry = archive.GetEntry("word/document.xml") ?? throw new InvalidDataException("The report has no document body.");
        var xml = ReadXml(entry);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var lines = xml.Descendants(w + "p").Select(p => string.Concat(p.Descendants(w + "t").Select(t => t.Value))).ToList();
        LegacyWarning(warnings);
        return ReadLegacyTableDocument(lines, token, warnings);
    }

    private static List<AudioFileInfo> ReadPdf(byte[] bytes, List<string> warnings, CancellationToken token)
    {
        string pdf = Encoding.Latin1.GetString(bytes);
        if (!pdf.StartsWith("%PDF-", StringComparison.Ordinal)) throw new InvalidDataException("Invalid PDF report.");
        var attachment = Regex.Match(pdf, @"/Type\s*/EmbeddedFile\s*/Subtype\s*/application#2Fjson\s*/Length\s+(\d+)\s*>>\s*stream\r?\n",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        if (attachment.Success)
        {
            long length = long.Parse(attachment.Groups[1].Value, CultureInfo.InvariantCulture);
            int start = attachment.Index + attachment.Length;
            if (length > ReportSnapshotStore.MaxBytes || length > bytes.Length - start)
                throw new InvalidDataException("The PDF report snapshot is incomplete.");
            using var snapshot = new MemoryStream(bytes, start, (int)length);
            return ReadJsonRows(snapshot, snapshotOnly: true, token, length);
        }
        // shortcut: older AA PDFs use uncompressed Courier text; edited/compressed PDFs need a general PDF reader.
        if (!pdf.Contains("AudioAuditor", StringComparison.Ordinal)) throw new InvalidDataException("This PDF is not a recognizable AudioAuditor report.");
        var chunks = new List<string>();
        foreach (Match block in Regex.Matches(pdf, @"\bBT\r?\n(.*?)\bET\r?\n", RegexOptions.Singleline, TimeSpan.FromSeconds(2)))
        {
            token.ThrowIfCancellationRequested();
            foreach (Match literal in Regex.Matches(block.Groups[1].Value, @"\(((?:\\.|[^\\)])*)\) '", RegexOptions.Singleline, TimeSpan.FromSeconds(2)))
                chunks.Add(UnescapePdf(literal.Groups[1].Value));
        }
        var lines = new List<string>();
        var logical = new StringBuilder();
        foreach (string chunk in chunks)
        {
            logical.Append(chunk);
            if (chunk.Length == 105) continue;
            lines.Add(logical.ToString()); logical.Clear();
        }
        if (logical.Length > 0) lines.Add(logical.ToString());
        LegacyWarning(warnings);
        warnings.Add("Older PDF reports can contain rounded, wrapped, or substituted text. Review the imported values against the original report.");
        return ReadLegacyTableDocument(lines, token, warnings);
    }

    private static string UnescapePdf(string text)
    {
        var result = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c != '\\' || i + 1 == text.Length) { result.Append(c); continue; }
            c = text[++i];
            result.Append(c switch { 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', 'f' => '\f', _ => c });
        }
        // The original writer encodes page text as Windows-1252.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1252).GetString(Encoding.Latin1.GetBytes(result.ToString()));
    }


    private static AudioFileInfo ReadCliRow(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("status", out _)
            || (!item.TryGetProperty("filePath", out _) && !item.TryGetProperty("fileName", out _)))
            throw new InvalidDataException("This JSON does not contain AudioAuditor result rows.");
        // CLI dates are display strings in older versions; parse those independently of typed dates.
        var fields = item.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        fields.Remove("dateCreated"); fields.Remove("dateModified");
        var row = JsonSerializer.Deserialize<AudioFileInfo>(JsonSerializer.Serialize(fields), ReportSnapshotStore.JsonOptions)
            ?? throw new InvalidDataException("Invalid JSON result row.");
        row.ImportedReportFields = new(StringComparer.OrdinalIgnoreCase);
        foreach (var field in item.EnumerateObject())
        {
            row.ImportedReportFields[field.Name] = field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString() ?? "" : field.Value.GetRawText();
            if (field.Name is "dateCreated" or "dateModified") ApplyField(row, field.Name, field.Value.GetString() ?? "");
            if (field.Name == "checksNotRun" && field.Value.ValueKind == JsonValueKind.Array)
                row.SetChecksNotRun(field.Value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToArray());
            if (field.Name == "qualityExplanation" && row.QualityEvidence == null)
            {
                row.ImportedReportFields["Quality Explanation"] = field.Value.GetString() ?? "";
                row.ImportedDisplayValues = true;
            }
        }
        ReportSnapshotStore.Validate(row);
        return row;
    }

    private static void LegacyWarning(List<string> warnings) => warnings.Add(
        "This older report contains display values. Only exported fields can be restored; precision and omitted data cannot be recovered. Original values are available in View Imported Report Details.");
}
