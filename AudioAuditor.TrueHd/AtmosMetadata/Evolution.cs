using System.Security.Cryptography;
using AudioAuditor.TrueHd.Bitstream;
using AudioAuditor.TrueHd.Diagnostics;
using AudioAuditor.TrueHd.Parser;
namespace AudioAuditor.TrueHd.AtmosMetadata;

public sealed record EvolutionPayload(int Id, uint? SampleOffset, uint? Duration, uint? GroupId,
    int? CodedData, bool? CreateDuplicate, bool? RemoveDuplicate, int? Priority, int? ProcessingAllowed,
    ReadOnlyMemory<byte> Bytes, OamdPayload? ObjectMetadata);
public sealed record EvolutionFrame(uint Version, uint KeyId, IReadOnlyList<EvolutionPayload> Payloads,
    ReadOnlyMemory<byte> PrimaryProtection, ReadOnlyMemory<byte> SecondaryProtection, CheckStatus PrimaryStatus);
public sealed record ExtraDataResult(ReadOnlyMemory<byte> OpaquePayload, EvolutionFrame? Evolution);

public static class EvolutionParser
{
    public static ExtraDataResult Read(AccessUnit unit, DiagnosticCollection diagnostics,
        ReadOnlyMemory<byte>? protectionKey = null, CancellationToken cancellationToken = default)
    {
        var data = unit.ExtraData;
        if (data.IsEmpty) return new(default, null);
        long offset = unit.Frame.Offset + unit.Frame.Data.Length - data.Length;
        var r = new BitReader(data, offset);
        int word = (int)r.ReadUnsigned(16);
        if (word == 0)
        {
            while (r.Remaining >= 16)
                if (r.ReadUnsigned(16) != 0) diagnostics.Add(new("extra_data.padding_not_zero", Severity.Warning, "Extra-data padding is nonzero.", offset + r.Position / 8));
            return new(default, null);
        }
        if ((((word >> 12) ^ (word >> 8) ^ (word >> 4) ^ word) & 15) != 15)
            diagnostics.Add(new("extra_data.length_parity_failed", Severity.Warning, "Extra-data header parity failed.", offset));
        int bytes = (word & 0xfff) * 2;
        if (bytes > r.Remaining / 8) throw Invalid("extra_data.extra_data_too_long", "Extra data exceeds its access unit.", offset);
        if ((unit.Header.Flags & 0x1000) == 0) return new(r.ReadBytes(bytes), null);
        if (bytes < 3) throw Invalid("extra_data.evo_frame_no_room", "Extra data cannot contain an Evolution frame.", offset);
        int reserved = (int)r.ReadUnsigned(4), frameLength = (int)r.ReadUnsigned(12);
        if (frameLength > bytes - 3) throw Invalid("extra_data.evo_frame_too_long", "Evolution frame exceeds its enclosing extra data.", offset);
        var frameBytes = r.ReadBytes(frameLength);
        var frameReader = new BitReader(frameBytes, offset + 4);
        EvolutionFrame? frame = null;
        if (frameLength > 0)
        {
            uint version = frameReader.ReadUnsigned(2);
            if (version == 3)
            {
                uint extension = frameReader.ReadVariable(2, 16);
                if (extension > uint.MaxValue - 3) throw Invalid("bitstream.variable_overflow", "Evolution version exceeds integer precision.", offset);
                version += extension;
            }
            uint keyId = frameReader.ReadUnsigned(3);
            if (keyId == 7) keyId = checked(keyId + frameReader.ReadVariable(3, 10));
            List<EvolutionPayload> payloads = [];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int id = (int)frameReader.ReadUnsigned(5);
                if (id == 0) break;
                uint? sample = frameReader.ReadBit() ? frameReader.ReadVariable(11, 2) : null;
                uint? duration = frameReader.ReadBit() ? frameReader.ReadVariable(11, 2) : null;
                uint? group = frameReader.ReadBit() ? frameReader.ReadVariable(2, 16) : null;
                int? coded = frameReader.ReadBit() ? (int)frameReader.ReadUnsigned(8) : null;
                bool? create = null, remove = null;
                int? priority = null, processing = null;
                if (!frameReader.ReadBit())
                {
                    bool aligned = sample == null && frameReader.ReadBit();
                    if (aligned) { create = frameReader.ReadBit(); remove = frameReader.ReadBit(); }
                    if (sample != null || aligned) { priority = (int)frameReader.ReadUnsigned(5); processing = (int)frameReader.ReadUnsigned(2); }
                }
                uint size = frameReader.ReadVariable(8, 4);
                if (size > frameReader.Remaining / 8) throw Invalid("evolution.payload_too_long", "Evolution payload exceeds its frame.", offset);
                byte[] payload = frameReader.ReadBytes((int)size);
                var metadata = id == 11 ? OamdParser.Read(payload, cancellationToken) : null;
                payloads.Add(new(id, sample, duration, group, coded, create, remove, priority, processing, payload, metadata));
            }
            int primaryLength = ProtectionLength((int)frameReader.ReadUnsigned(2));
            int secondaryLength = ProtectionLength((int)frameReader.ReadUnsigned(2));
            int protectionOffset = frameReader.Position;
            byte[] primary = frameReader.ReadBytes(primaryLength), secondary = frameReader.ReadBytes(secondaryLength);
            while (frameReader.Remaining > 0) if (frameReader.ReadBit())
                diagnostics.Add(new("extra_data.evo_frame_padding_not_zero", Severity.Warning, "Evolution padding is nonzero.", offset + 4 + frameReader.Position / 8));
            CheckStatus status = primaryLength == 0 ? CheckStatus.Absent : CheckStatus.NotPerformed;
            if (primaryLength != 0 && protectionKey != null)
            {
                byte[] zeroed = (byte[])frameBytes.Clone();
                for (int bit = protectionOffset; bit < protectionOffset + 8 * (primaryLength + secondaryLength); bit++)
                    zeroed[bit >> 3] &= (byte)~(0x80 >> (bit & 7));
                int preceding = unit.Frame.Data.Length - data.Length;
                using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, protectionKey.Value.Span);
                hmac.AppendData(unit.Frame.Data.Span[..preceding]); hmac.AppendData(zeroed);
                byte[] expected = hmac.GetHashAndReset();
                status = CryptographicOperations.FixedTimeEquals(expected.AsSpan(0, primaryLength), primary) ? CheckStatus.Passed : CheckStatus.Failed;
                CryptographicOperations.ZeroMemory(expected);
            }
            frame = new(version, keyId, payloads.AsReadOnly(), primary, secondary, status);
        }
        int padding = bytes - 3 - frameLength;
        for (int i = 0; i < padding * 8; i++) if (r.ReadBit())
            diagnostics.Add(new("extra_data.evo_frame_padding_not_zero", Severity.Warning, "Evolution padding is nonzero.", offset + r.Position / 8));
        byte parity = (byte)(Checksums.Parity(data.Span.Slice(2, bytes - 1)) ^ 0xa9 ^ (reserved << 4) ^ reserved);
        if (r.ReadUnsigned(8) != parity) diagnostics.Add(new("extra_data.extra_data_parity_mismatch", Severity.Warning, "Evolution extra-data parity failed.", offset));
        return new(default, frame);
    }
    private static int ProtectionLength(int code) => code switch { 0 => 0, 1 => 1, 2 => 4, _ => 16 };
    private static TrueHdException Invalid(string rule, string message, long offset) => new(new(rule, Severity.Fatal, message, offset));
}
