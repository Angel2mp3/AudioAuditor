using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

public static partial class ReportImportService
{
    internal const int MaxRows = 50_000;
    internal const int MaxRecordBytes = 8 * 1024 * 1024;
    internal const int MaxMaterializedBytes = 128 * 1024 * 1024;
    internal const int MaxWorkbookCells = 1_000_000;

    private sealed class RowBudget
    {
        private int _rows;
        private long _bytes;

        public void Add(long bytes)
        {
            if (++_rows > MaxRows)
                throw new InvalidDataException("The report contains more than 50,000 result rows.");
            if (bytes > MaxRecordBytes)
                throw new InvalidDataException("A report row exceeds the 8 MiB record limit.");
            if ((_bytes += bytes) > MaxMaterializedBytes)
                throw new InvalidDataException("The report results exceed the 128 MiB import limit.");
        }
    }

    private static List<AudioFileInfo> ReadJsonFile(string path, CancellationToken token)
    {
        using var file = File.OpenRead(path);
        var encoding = DetectEncoding(file);
        if (encoding.CodePage == Encoding.UTF8.CodePage) return ReadJsonRows(file, snapshotOnly: false, token);
        using var utf8 = Encoding.CreateTranscodingStream(file, encoding, Encoding.UTF8);
        return ReadJsonRows(utf8, snapshotOnly: false, token);
    }

    private static Encoding DetectEncoding(FileStream file)
    {
        Span<byte> bytes = stackalloc byte[4];
        int n = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        foreach (var encoding in new[] { Encoding.UTF32, new UTF32Encoding(true, true), Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode })
        {
            var preamble = encoding.GetPreamble();
            if (bytes[..n].StartsWith(preamble))
            {
                file.Position = preamble.Length;
                return encoding;
            }
        }
        file.Position = 0;
        return Encoding.UTF8;
    }

    private static List<AudioFileInfo> ReadJsonLines(string path, List<string> warnings, CancellationToken token)
    {
        using var input = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 64 * 1024);
        var rows = new List<AudioFileInfo>();
        var budget = new RowBudget();
        string? line;
        while ((line = ReadBoundedLine(input, token)) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var item = doc.RootElement;
            if (!item.TryGetProperty("type", out var type)) throw new InvalidDataException("Invalid AudioAuditor JSONL record.");
            if (type.GetString() == "summary")
            {
                if (item.TryGetProperty("incomplete", out var incomplete) && incomplete.ValueKind == JsonValueKind.True)
                    warnings.Add("This JSONL report describes an incomplete scan. Only its saved result rows were imported.");
                continue;
            }
            if (type.GetString() != "result" || !item.TryGetProperty("result", out var result))
                throw new InvalidDataException("Unrecognized AudioAuditor JSONL record.");
            budget.Add(Encoding.UTF8.GetByteCount(line));
            rows.Add(ReadCliRow(result));
        }
        return rows;
    }

    private static string? ReadBoundedLine(TextReader reader, CancellationToken token)
    {
        var line = new StringBuilder();
        int current;
        while ((current = reader.Read()) >= 0)
        {
            if ((line.Length & 4095) == 0) token.ThrowIfCancellationRequested();
            if (current is '\r' or '\n')
            {
                if (current == '\r' && reader.Peek() == '\n') reader.Read();
                break;
            }
            if (line.Length == MaxRecordBytes)
                throw new InvalidDataException("A report record exceeds the 8 MiB record limit.");
            line.Append((char)current);
        }
        if (current == -1 && line.Length == 0) return null;
        string value = line.ToString();
        if (Encoding.UTF8.GetByteCount(value) > MaxRecordBytes)
            throw new InvalidDataException("A report record exceeds the 8 MiB record limit.");
        return value;
    }

    private static List<AudioFileInfo> ReadJsonRows(Stream input, bool snapshotOnly, CancellationToken token, long maxBytes = long.MaxValue)
    {
        using var reader = new JsonRecords(input, maxBytes, token);
        var rows = new List<AudioFileInfo>();
        var budget = new RowBudget();
        void ReadArray(bool snapshot)
        {
            reader.Require(JsonTokenType.StartArray);
            while (reader.Peek() != JsonTokenType.EndArray)
            {
                using var value = reader.ReadValue(out int bytes);
                budget.Add(bytes);
                rows.Add(snapshot
                    ? value.RootElement.Deserialize<AudioFileInfo>(ReportSnapshotStore.JsonOptions)
                        ?? throw new InvalidDataException("The report contains an invalid result row.")
                    : ReadCliRow(value.RootElement));
            }
            reader.Require(JsonTokenType.EndArray);
        }

        if (!snapshotOnly && reader.Peek() == JsonTokenType.StartArray)
            ReadArray(snapshot: false);
        else
        {
            reader.Require(JsonTokenType.StartObject);
            bool sawRows = false;
            string? product = snapshotOnly ? "AudioAuditor" : null;
            int schemaVersion = 1;
            while (reader.Peek() != JsonTokenType.EndObject)
            {
                string name = reader.Require(JsonTokenType.PropertyName)!;
                if (name.Equals("Rows", StringComparison.OrdinalIgnoreCase))
                {
                    if (sawRows) throw new InvalidDataException("The report contains more than one result array.");
                    ReadArray(snapshot: true);
                    sawRows = true;
                }
                else
                {
                    using var value = reader.ReadValue(out _);
                    if (name.Equals("Product", StringComparison.OrdinalIgnoreCase))
                        product = value.RootElement.ValueKind == JsonValueKind.String ? value.RootElement.GetString() : null;
                    if (name.Equals("SchemaVersion", StringComparison.OrdinalIgnoreCase))
                        schemaVersion = value.RootElement.ValueKind == JsonValueKind.Number
                            && value.RootElement.TryGetInt32(out int version) ? version : 0;
                }
            }
            reader.Require(JsonTokenType.EndObject);
            if (!sawRows || product != "AudioAuditor" || schemaVersion != 1)
                throw new InvalidDataException("This report snapshot is invalid or uses an unsupported version.");
        }
        if (reader.Peek() != JsonTokenType.None) throw new InvalidDataException("Unexpected data after the report.");
        return rows;
    }

    private sealed class JsonRecords(Stream input, long remaining, CancellationToken token) : IDisposable
    {
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        private int _start, _end;
        private bool _final;
        private long _remaining = remaining;
        private JsonReaderState _state;

        public JsonTokenType Peek() => ReadToken(consume: false, out _);

        public string? Require(JsonTokenType expected)
        {
            if (ReadToken(consume: true, out string? text) != expected)
                throw new InvalidDataException("The report JSON has an unexpected structure.");
            return text;
        }

        private JsonTokenType ReadToken(bool consume, out string? text)
        {
            text = null;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var reader = new Utf8JsonReader(_buffer.AsSpan(_start, _end - _start), _final, _state);
                if (reader.Read())
                {
                    if (consume)
                    {
                        if (reader.TokenType == JsonTokenType.PropertyName) text = reader.GetString();
                        Commit(reader);
                    }
                    return reader.TokenType;
                }
                if (_final) return JsonTokenType.None;
                Fill();
            }
        }

        public JsonDocument ReadValue(out int bytes)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var reader = new Utf8JsonReader(_buffer.AsSpan(_start, _end - _start), _final, _state);
                if (reader.Read())
                {
                    long start = reader.TokenStartIndex;
                    if (JsonDocument.TryParseValue(ref reader, out var doc))
                    {
                        bytes = checked((int)(reader.BytesConsumed - start));
                        if (bytes > MaxRecordBytes) { doc.Dispose(); throw RecordTooLarge(); }
                        Commit(reader);
                        return doc;
                    }
                }
                if (_final) throw new InvalidDataException("The report JSON ends inside a record.");
                Fill();
            }
        }

        private void Commit(Utf8JsonReader reader)
        {
            _start += (int)reader.BytesConsumed;
            _state = reader.CurrentState;
        }

        private void Fill()
        {
            int available = _end - _start;
            const int bufferLimit = MaxRecordBytes + 4096;
            if (available == bufferLimit) throw RecordTooLarge();
            if (_start != 0) Buffer.BlockCopy(_buffer, _start, _buffer, 0, available);
            _start = 0;
            _end = available;
            int room = Math.Min(_buffer.Length, bufferLimit) - _end;
            if (room == 0)
            {
                var next = ArrayPool<byte>.Shared.Rent(Math.Min(bufferLimit, _buffer.Length * 2));
                Buffer.BlockCopy(_buffer, 0, next, 0, _end);
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = next;
                room = Math.Min(_buffer.Length, bufferLimit) - _end;
            }
            int read = input.Read(_buffer, _end, (int)Math.Min(room, _remaining));
            _end += read;
            _remaining -= read;
            _final = read == 0 || _remaining == 0;
        }

        private static InvalidDataException RecordTooLarge() => new("A report record exceeds the 8 MiB record limit.");
        public void Dispose() => ArrayPool<byte>.Shared.Return(_buffer);
    }

    private static long FindMarker(FileStream file, ReadOnlySpan<byte> marker, long start, bool last, CancellationToken token)
    {
        file.Position = start;
        byte[] buffer = new byte[64 * 1024 + marker.Length];
        long found = -1;
        int kept = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = file.Read(buffer, kept, buffer.Length - kept);
            if (read == 0) return found;
            int available = kept + read;
            var window = buffer.AsSpan(0, available);
            int index = last ? window.LastIndexOf(marker) : window.IndexOf(marker);
            if (index >= 0)
            {
                found = file.Position - available + index;
                if (!last) return found;
            }
            kept = Math.Min(marker.Length - 1, available);
            window[^kept..].CopyTo(buffer);
        }
    }

    private static List<AudioFileInfo> ReadTextFile(string path, List<string> warnings, CancellationToken token)
    {
        using var file = File.OpenRead(path);
        var encoding = DetectEncoding(file);
        if (encoding.CodePage == Encoding.UTF8.CodePage)
        {
            byte[] begin = Encoding.UTF8.GetBytes(ReportSnapshotStore.BeginText);
            long marker = FindMarker(file, begin, file.Position, last: true, token);
            if (marker >= 0)
            {
                long start = marker + begin.Length;
                long end = FindMarker(file, Encoding.UTF8.GetBytes(ReportSnapshotStore.EndText), start, last: false, token);
                if (end < 0) throw new InvalidDataException("The report snapshot is incomplete.");
                file.Position = start;
                return ReadJsonRows(file, snapshotOnly: true, token, end - start);
            }
        }
        CheckMaterializedSize(file.Length);
        return ReadText(File.ReadAllText(path), warnings, token);
    }

    private static List<AudioFileInfo> ReadPdfFile(string path, List<string> warnings, CancellationToken token)
    {
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[5];
        if (file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length || !header.SequenceEqual("%PDF-"u8))
            throw new InvalidDataException("Invalid PDF report.");
        var marker = "/Type /EmbeddedFile /Subtype /application#2Fjson /Length "u8;
        long offset = FindMarker(file, marker, 0, last: false, token);
        if (offset >= 0)
        {
            file.Position = offset + marker.Length;
            long length = 0;
            int current;
            while ((current = file.ReadByte()) is >= '0' and <= '9')
            {
                length = length * 10 + current - '0';
                if (length > ReportSnapshotStore.MaxBytes)
                    throw new InvalidDataException("The PDF report snapshot exceeds the import limit.");
            }
            if (current == ' ')
            {
                var suffix = ">>\nstream\n"u8;
                Span<byte> actual = stackalloc byte[suffix.Length];
                if (file.ReadAtLeast(actual, actual.Length, throwOnEndOfStream: false) == actual.Length && actual.SequenceEqual(suffix))
                {
                    if (length > file.Length - file.Position) throw new InvalidDataException("The PDF report snapshot is incomplete.");
                    return ReadJsonRows(file, snapshotOnly: true, token, length);
                }
            }
        }
        CheckMaterializedSize(file.Length);
        return ReadPdf(File.ReadAllBytes(path), warnings, token);
    }

    private static List<AudioFileInfo> ReadWordSnapshot(ZipArchiveEntry entry, CancellationToken token)
    {
        using var part = entry.Open();
        using var xml = XmlReader.Create(part, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxMaterializedBytes
        });
        xml.MoveToContent();
        if (xml.Name != "AudioAuditorReport") throw new InvalidDataException("Invalid report snapshot.");
        using var scratch = ReportSnapshotStore.OpenScratch();
        using (var writer = new StreamWriter(scratch, new UTF8Encoding(false), leaveOpen: true))
        {
            char[] buffer = new char[16 * 1024];
            while (xml.Read() && xml.NodeType != XmlNodeType.EndElement)
            {
                token.ThrowIfCancellationRequested();
                if (xml.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace))
                    throw new InvalidDataException("Invalid report snapshot.");
                int read;
                while ((read = xml.ReadValueChunk(buffer, 0, buffer.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    writer.Write(buffer, 0, read);
                    CheckMaterializedSize(scratch.Position);
                }
            }
        }
        CheckMaterializedSize(scratch.Length);
        scratch.Position = 0;
        return ReadJsonRows(scratch, snapshotOnly: true, token);
    }

    internal static void CheckMaterializedSize(long bytes)
    {
        if (bytes > MaxMaterializedBytes) throw new InvalidDataException("The expanded report exceeds the 128 MiB import limit.");
    }
}
