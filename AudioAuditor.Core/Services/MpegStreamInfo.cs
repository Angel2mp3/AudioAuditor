using System;
using System.IO;
using System.Threading;

namespace AudioQualityChecker.Services;

/// <summary>
/// Length and bitrate of a raw AAC stream, or of an MP3 whose bitrate changes and that has no
/// header saying so. The tag library works both out from the first frames alone.
/// </summary>
internal sealed record MpegStreamInfo(TimeSpan Duration, int Bitrate)
{
    private const int BufferSize = 256 * 1024;

    /// <summary>Null when the file is not such a stream, so its stored values stand.</summary>
    internal static MpegStreamInfo? Read(string path, CancellationToken token)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            long start = AudioContentType.FirstFrame(file);
            if (start < 0) return null;
            var first = At(file, start);
            if (first.Name is not ("AAC" or "MP1" or "MP2" or "MP3")) return null;
            if (first.Name != "AAC" && (HasLengthHeader(file, start) || !BitrateChanges(file, start, first))) return null;
            return Walk(file, start, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private static AudioContentType.Frame At(FileStream file, long position)
    {
        Span<byte> header = stackalloc byte[7];
        file.Position = position;
        return file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length ? default : AudioContentType.ReadFrame(header);
    }

    private static bool HasLengthHeader(FileStream file, long start)
    {
        Span<byte> frame = stackalloc byte[48];
        file.Position = start;
        if (file.ReadAtLeast(frame, frame.Length, throwOnEndOfStream: false) < frame.Length) return true;
        bool one = (frame[1] & 8) != 0, mono = frame[3] >> 6 == 3;
        int side = 4 + (one ? mono ? 17 : 32 : mono ? 9 : 17);
        return frame[side..].StartsWith("Xing"u8) || frame[side..].StartsWith("Info"u8) || frame[36..].StartsWith("VBRI"u8);
    }

    // A constant bitrate shows the same value everywhere. Five short looks cost nothing on such a file.
    private static bool BitrateChanges(FileStream file, long start, AudioContentType.Frame first)
    {
        var data = new byte[24 * 1024];
        for (int look = 0; look < 5; look++)
        {
            file.Position = start + (file.Length - start) * look / 5;
            int length = file.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
            for (int at = FindFrame(data.AsSpan(0, length), 0, first); at >= 0 && at + 7 <= length;)
            {
                var frame = AudioContentType.ReadFrame(data.AsSpan(at));
                if (!frame.SameStream(first)) break;
                if (frame.Kbps != first.Kbps) return true;
                at += frame.Length;
            }
        }
        return false;
    }

    private static MpegStreamInfo? Walk(FileStream file, long start, CancellationToken token)
    {
        var data = new byte[BufferSize];
        var first = At(file, start);
        long samples = 0, bytes = 0, origin = start;
        file.Position = start;
        int length = file.ReadAtLeast(data, data.Length, throwOnEndOfStream: false), at = 0;
        while (true)
        {
            // Keep enough ahead for the longest frame and the header after it.
            if (length - at < 9000 && length == data.Length)
            {
                token.ThrowIfCancellationRequested();
                origin += at;
                file.Position = origin;
                length = file.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
                at = 0;
            }
            if (at + 7 > length) break;
            var frame = AudioContentType.ReadFrame(data.AsSpan(at, length - at));
            if (!frame.SameStream(first))
            {
                int next = FindFrame(data.AsSpan(0, length), at + 1, first);
                if (next < 0 && length < data.Length) break;
                at = next < 0 ? length - 8999 : next;
                continue;
            }
            samples += frame.Samples;
            // An AAC frame header is packaging, which the same audio in an M4A does not have.
            bytes += Math.Min(frame.Length, length - at) - (first.Name == "AAC" ? (data[at + 1] & 1) != 0 ? 7 : 9 : 0);
            at += frame.Length;
        }
        double seconds = (double)samples / first.Rate;
        return seconds <= 0 ? null : new(TimeSpan.FromSeconds(seconds), (int)Math.Round(bytes * 8 / seconds / 1000));
    }

    /// <summary>The next position where two frames of this stream follow each other, or -1.</summary>
    private static int FindFrame(ReadOnlySpan<byte> data, int from, AudioContentType.Frame like)
    {
        for (int at = from; at + 7 <= data.Length; at++)
        {
            if (data[at] != 0xFF) continue;
            var frame = AudioContentType.ReadFrame(data[at..]);
            if (!frame.SameStream(like)) continue;
            int next = at + frame.Length;
            if (next == data.Length || next + 7 <= data.Length && AudioContentType.ReadFrame(data[next..]).SameStream(like)) return at;
        }
        return -1;
    }
}
