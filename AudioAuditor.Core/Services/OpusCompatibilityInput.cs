using System.Buffers.Binary;

namespace AudioQualityChecker.Services;

internal static class OpusCompatibilityInput
{
    private sealed class Packet(int bytes)
    {
        internal readonly byte[] Data = new byte[bytes];
        internal int Length;
    }

    internal static void Validate(Stream input, CancellationToken cancellation, int maxPacketBytes = 1024 * 1024,
        int maxPages = 4096, int maxPackets = 16384)
    {
        long start = input.Position;
        var streams = new Dictionary<uint, Packet>();
        byte[] header = new byte[27], laces = new byte[255];
        int pages = 0, packets = 0, tagBytes = 0, comments = 0;
        try
        {
            while (input.Position < input.Length)
            {
                cancellation.ThrowIfCancellationRequested();
                if (++pages > maxPages) throw Limit();
                input.ReadExactly(header);
                if (!header.AsSpan(0, 4).SequenceEqual("OggS"u8) || header[4] != 0)
                    throw new InvalidDataException("Invalid Ogg page header.");
                uint serial = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(14));
                if (!streams.TryGetValue(serial, out var packet))
                {
                    if (streams.Count >= 16) throw Limit();
                    streams.Add(serial, packet = new Packet(maxPacketBytes));
                }
                if (((header[5] & 1) != 0) != (packet.Length > 0))
                    throw new InvalidDataException("Invalid continued Ogg packet.");
                int segments = header[26];
                input.ReadExactly(laces.AsSpan(0, segments));
                for (int i = 0; i < segments; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int size = laces[i];
                    if (size > maxPacketBytes - packet.Length) throw Limit();
                    input.ReadExactly(packet.Data.AsSpan(packet.Length, size));
                    packet.Length += size;
                    if (size == 255) continue;
                    if (++packets > maxPackets) throw Limit();
                    var data = packet.Data.AsSpan(0, packet.Length);
                    if (data.StartsWith("OpusTags"u8))
                    {
                        tagBytes = checked(tagBytes + data.Length);
                        if (tagBytes > 1024 * 1024) throw Limit();
                        ValidateTags(data, ref comments);
                    }
                    packet.Length = 0;
                }
            }
            if (streams.Count == 0 || streams.Values.Any(p => p.Length != 0))
                throw new InvalidDataException("Unfinished Ogg stream.");
        }
        finally { input.Position = start; }
    }

    private static void ValidateTags(ReadOnlySpan<byte> packet, ref int totalComments)
    {
        int cursor = 8;
        int vendorBytes = ReadLength(packet, ref cursor);
        if (vendorBytes > packet.Length - cursor) throw new InvalidDataException("Invalid Opus vendor length.");
        cursor += vendorBytes;
        int count = ReadLength(packet, ref cursor);
        if (count > 4096 - totalComments) throw Limit();
        totalComments += count;
        for (int i = 0; i < count; i++)
        {
            int length = ReadLength(packet, ref cursor);
            if (length > packet.Length - cursor) throw new InvalidDataException("Invalid Opus comment length.");
            cursor += length;
        }
    }

    private static int ReadLength(ReadOnlySpan<byte> packet, ref int cursor)
    {
        if (packet.Length - cursor < 4) throw new InvalidDataException("Truncated Opus tags.");
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(packet[cursor..]);
        cursor += 4;
        if (length > int.MaxValue) throw new InvalidDataException("Invalid Opus tag length.");
        return (int)length;
    }

    private static AudioDecodeLimitException Limit() =>
        new("This file exceeds the compatibility Opus decoder's packet or metadata safety limit.");
}
