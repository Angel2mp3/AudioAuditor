using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using AudioAuditor.TrueHd.Decoder;
using AudioAuditor.TrueHd.Verifier;
namespace AudioAuditor.TrueHd.Worker;

public enum MessageKind : ushort { Request = 1, Cancel = 2, Facts = 3, AccessUnit = 4, Pcm = 5, Metadata = 6, Completed = 8, Failure = 9 }
public enum WorkerOperation { Probe, Parse, Verify, Decode }
public sealed record WorkerRequest(WorkerOperation Operation, string InputPath, int[]? Presentations = null, bool Strict = false,
    int DiagnosticLimit = 1024, int ProbeByteLimit = 65536, byte[]? ProtectionKey = null);
public sealed record WorkerCompletion(ProbeResult? Probe, VerificationResult? Verification);
public sealed record WorkerFailure(string Code, string Message);
public sealed record AccessUnitMessage(long Index, long Offset, int Bytes, int InputTiming, int Substreams, bool ValidBranch, bool InvalidBranch);
public sealed record MetadataMessage(long AccessUnitIndex, int InputTiming, AudioAuditor.TrueHd.AtmosMetadata.EvolutionFrame Evolution,
    IReadOnlyList<TimedObjectMetadata> TimedObjects);
public sealed record PcmDescriptor(int Presentation, int SampleRate, int Channels, long SamplePosition, int OutputTiming,
    IReadOnlyList<ChannelLabel> ChannelLabels, int SampleCount, bool IsDuplicate);
public sealed record WorkerMessage(MessageKind Kind, ReadOnlyMemory<byte> Payload)
{
    public T Json<T>() => JsonSerializer.Deserialize<T>(Payload.Span, WorkerProtocol.JsonOptions) ?? throw new InvalidDataException("Missing message payload.");
    public PcmBlock ReadPcm()
    {
        if (Kind != MessageKind.Pcm || Payload.Length < 4) throw new InvalidDataException("Invalid PCM message.");
        int length = BinaryPrimitives.ReadInt32LittleEndian(Payload.Span);
        if (length <= 0 || length > Payload.Length - 4) throw new InvalidDataException("Invalid PCM descriptor length.");
        var descriptor = JsonSerializer.Deserialize<PcmDescriptor>(Payload.Span.Slice(4, length), WorkerProtocol.JsonOptions) ?? throw new InvalidDataException("Missing PCM descriptor.");
        if (descriptor.Channels is < 1 or > 16 || descriptor.SampleCount is < 0 or > 160 || descriptor.Presentation is < 0 or > 3 ||
            descriptor.SamplePosition < 0 || descriptor.OutputTiming is < 0 or > 65535 || descriptor.ChannelLabels is null or { Count: > 16 } ||
            descriptor.SampleRate is not (44100 or 48000 or 88200 or 96000 or 176400 or 192000)) throw new InvalidDataException("Invalid PCM dimensions.");
        if (descriptor.ChannelLabels.Any(label => !Enum.IsDefined(label))) throw new InvalidDataException("Unknown PCM channel label.");
        int count = descriptor.Channels * descriptor.SampleCount;
        if (Payload.Length - 4 - length != count * 4) throw new InvalidDataException("PCM byte count does not match its dimensions.");
        int[] samples = new int[count];
        for (int i = 0; i < count; i++) samples[i] = BinaryPrimitives.ReadInt32LittleEndian(Payload.Span[(4 + length + 4 * i)..]);
        return new(descriptor.Presentation, descriptor.SampleRate, descriptor.Channels, descriptor.SamplePosition, descriptor.OutputTiming,
            descriptor.ChannelLabels, samples, descriptor.IsDuplicate, []);
    }
}
public static class WorkerProtocol
{
    public const ushort Version = 1;
    public const int MaximumPayloadBytes = 1048576;
    public static JsonSerializerOptions JsonOptions { get; } = CreateOptions();
    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
        options.Converters.Add(new JsonStringEnumConverter()); options.MakeReadOnly(populateMissingResolver: true); return options;
    }
    public static async ValueTask<WorkerMessage?> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        byte[] header = new byte[12];
        int first = await stream.ReadAsync(header.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
        if (first == 0) return null;
        await stream.ReadExactlyAsync(header.AsMemory(1), cancellationToken).ConfigureAwait(false);
        if (!header.AsSpan(0, 4).SequenceEqual("AATH"u8) || BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4)) != Version)
            throw new InvalidDataException("Unsupported worker protocol.");
        var kind = (MessageKind)BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
        if (!Enum.IsDefined(kind) || length < 0 || length > MaximumPayloadBytes) throw new InvalidDataException("Invalid worker message length or kind.");
        byte[] payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return new(kind, payload);
    }
    public static async ValueTask WriteAsync(Stream stream, MessageKind kind, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(kind) || payload.Length > MaximumPayloadBytes) throw new ArgumentOutOfRangeException(nameof(payload));
        byte[] header = new byte[12]; "AATH"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), Version); BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), (ushort)kind);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
    public static ValueTask WriteJsonAsync<T>(Stream stream, MessageKind kind, T value, CancellationToken cancellationToken = default) =>
        WriteAsync(stream, kind, JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions), cancellationToken);
    public static ValueTask WritePcmAsync(Stream stream, PcmBlock block, CancellationToken cancellationToken = default)
    {
        var descriptor = new PcmDescriptor(block.Presentation, block.SampleRate, block.Channels, block.SamplePosition, block.OutputTiming,
            block.ChannelLabels, block.Samples.Length / block.Channels, block.IsDuplicate);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(descriptor, JsonOptions);
        byte[] payload = new byte[checked(4 + json.Length + block.Samples.Length * 4)];
        BinaryPrimitives.WriteInt32LittleEndian(payload, json.Length); json.CopyTo(payload.AsSpan(4));
        for (int i = 0; i < block.Samples.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4 + json.Length + 4 * i), block.Samples.Span[i]);
        return WriteAsync(stream, MessageKind.Pcm, payload, cancellationToken);
    }
}
