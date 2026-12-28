using System;
using System.IO;
using System.Text;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Reads the codec actually stored inside a Matroska container (.mka / .webm).
    ///
    /// Matroska is a container, not an encoder, so ".mka" says nothing about whether the audio is
    /// lossless or which lowpass curve the quality verdict should be measured against. Worse, the
    /// format carries no bitrate field at all and TagLib reports 0 for it — which
    /// <c>DetermineQuality</c> reads as "unjudgeable" and answers Unknown. Every MKA came back
    /// Unknown for that reason.
    ///
    /// TagLib is not used to resolve the codec even though it does parse Matroska: its
    /// <c>Properties.Description</c> for an .mka is only the track's language tag (" und"), and
    /// BitsPerSample and AudioBitrate are both 0, so no CodecID is exposed. Hence the small EBML
    /// walk below, which reads the one field that answers the question.
    /// </summary>
    internal static class MatroskaCodec
    {
        // Matroska element IDs, including their VINT marker bits (the canonical spec notation).
        private const long IdSegment    = 0x18538067;
        private const long IdTracks     = 0x1654AE6B;
        private const long IdTrackEntry = 0xAE;
        private const long IdTrackType  = 0x83;
        private const long IdCodecId    = 0x86;
        private const long IdTrackNumber = 0xD7;
        private const long IdCluster    = 0x1F43B675;
        private const long IdBlockGroup = 0xA0;
        private const long IdBlock      = 0xA1;
        private const long IdSimpleBlock = 0xA3;

        private const long TrackTypeAudio = 2;
        private sealed record TrackHeader(string CodecId, long TrackNumber);

        internal const long SizeInvalid = -1;
        private const long SizeUnknown = -2;

        /// <summary>
        /// Tracks sits near the front of a Segment, right after the SegmentInfo. This cap keeps a
        /// malformed or hostile file from turning the walk into a full-file scan; it is orders of
        /// magnitude more than a real header needs.
        /// </summary>
        private const long MaxScanBytes = 8 * 1024 * 1024;

        /// <summary>Longest CodecID worth reading — the longest real one is under 20 bytes.</summary>
        private const int MaxCodecIdBytes = 64;

        /// <summary>Guards a file crafted to nest master elements without end.</summary>
        private const int MaxDepth = 4;

        /// <summary>
        /// Stamps <paramref name="info"/> with the container's inner codec family. Leaves it
        /// untouched when the codec cannot be read or is not one the analyzer models, so an
        /// unrecognized file behaves exactly as it did before rather than being mislabelled.
        /// </summary>
        public static long? Apply(string filePath, AudioFileInfo info)
        {
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 8192);
                var track = ScanForTrack(fs, fs.Length, depth: 0);
                if (track == null) return null;
                string? family = ToCodecFamily(track.CodecId);
                if (family == null) return null;
                info.ContainerCodec = family;
                if (family == "alac") info.IsAlac = true;
                return ScanForPacketBytes(fs, track.TrackNumber);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (OverflowException) { return null; }
        }

        /// <summary>
        /// Maps a Matroska CodecID to the encoder-family token the cutoff curves are keyed by
        /// (see <c>AudioAnalyzer.Quality.CodecFamily</c>). Returns null for codecs the analyzer has
        /// no model for, which leaves the caller's existing behaviour in place.
        /// </summary>
        internal static string? ToCodecFamily(string codecId)
        {
            if (string.IsNullOrWhiteSpace(codecId)) return null;
            string id = codecId.Trim().ToUpperInvariant();

            // Prefix matches where the CodecID carries a profile suffix: A_AAC/MPEG4/LC, A_DTS/EXPRESS.
            if (id == "A_FLAC")                   return "flac";
            if (id == "A_TRUEHD")                 return "truehd";
            if (id == "A_MLP")                    return "mlp";
            if (id == "A_OPUS")                   return "opus";
            if (id == "A_VORBIS")                 return "ogg";
            if (id.StartsWith("A_AAC", StringComparison.Ordinal)) return "aac";
            if (id == "A_MPEG/L3")                return "mp3";
            if (id is "A_MPEG/L2" or "A_MPEG/L1") return "mp2";
            if (id.StartsWith("A_PCM/", StringComparison.Ordinal)) return "wav";
            if (id == "A_ALAC")                   return "alac";
            if (id == "A_TTA1")                   return "tta";
            if (id == "A_WAVPACK4")               return "wv";
            if (id == "A_AC3")                    return "ac3";
            if (id == "A_EAC3")                   return "eac3";
            if (id.StartsWith("A_DTS", StringComparison.Ordinal)) return "dts";

            // A_MS/ACM wraps an arbitrary ACM codec; A_REAL/* and A_QUICKTIME are legacy wrappers.
            // None of them names an encoder we can judge, so say nothing.
            return null;
        }

        /// <summary>
        /// Reads the CodecID of the container's first audio track, or null when the file is not
        /// Matroska, is truncated, or holds no audio track. Never throws for bad input.
        /// </summary>
        internal static string? ReadCodecId(string filePath)
        {
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 8192);
                return ScanForTrack(fs, fs.Length, depth: 0)?.CodecId;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        /// <summary>
        /// Walks the children of a master element, descending only along Segment → Tracks →
        /// TrackEntry and seeking past everything else. Cluster payloads are skipped by seek, so
        /// the cost is a handful of reads however large the file is.
        /// </summary>
        private static TrackHeader? ScanForTrack(Stream s, long end, int depth)
        {
            if (depth > MaxDepth) return null;

            while (s.Position < end)
            {
                if (s.Position > MaxScanBytes) return null;

                long start = s.Position;
                long id = ReadId(s);
                if (id < 0) return null;

                long size = ReadSize(s);
                if (size == SizeInvalid) return null;

                bool unknown = size == SizeUnknown;
                long childEnd = unknown ? end : s.Position + size;
                if (!unknown && (childEnd < s.Position || childEnd > end)) return null;

                if (id is IdSegment or IdTracks)
                {
                    TrackHeader? found = ScanForTrack(s, childEnd, depth + 1);
                    if (found != null) return found;
                }
                else if (id == IdTrackEntry)
                {
                    TrackHeader? found = ReadTrackEntry(s, childEnd);
                    if (found != null) return found;
                }
                else if (unknown)
                {
                    // An unknown-size element we do not descend into cannot be skipped past.
                    return null;
                }

                // A zero-width element would spin this loop forever.
                if (s.Position <= start) return null;

                // An unknown-size master was already walked to `end` above; continuing would
                // re-read the same bytes.
                if (unknown) return null;

                if (s.Position < childEnd) s.Position = childEnd;
            }

            return null;
        }

        /// <summary>
        /// Reads one TrackEntry, returning its CodecID only when the entry is an audio track — a
        /// .mka may still carry a cover-art or subtitle track, and naming that as the codec would
        /// be worse than saying nothing.
        /// </summary>
        private static TrackHeader? ReadTrackEntry(Stream s, long end)
        {
            string? codecId = null;
            long trackType = -1, trackNumber = -1;

            while (s.Position < end)
            {
                long start = s.Position;
                long id = ReadId(s);
                if (id < 0) return null;

                // Both SizeInvalid and SizeUnknown are negative; neither is legal for the leaf
                // elements a TrackEntry is made of.
                long size = ReadSize(s);
                if (size < 0) return null;

                long next = s.Position + size;
                if (next < s.Position || next > end) return null;

                if (id == IdCodecId && size > 0 && size <= MaxCodecIdBytes)
                {
                    var buffer = new byte[size];
                    if (!ReadExactly(s, buffer)) return null;
                    codecId = Encoding.ASCII.GetString(buffer).TrimEnd('\0').Trim();
                }
                else if (id is IdTrackType or IdTrackNumber && size > 0 && size <= 8)
                {
                    long value = 0;
                    for (int i = 0; i < size; i++)
                    {
                        int b = s.ReadByte();
                        if (b < 0) return null;
                        value = (value << 8) | (uint)b;
                    }
                    if (id == IdTrackType) trackType = value;
                    else trackNumber = value;
                }

                if (s.Position <= start) return null;
                s.Position = next;
            }

            return trackType == TrackTypeAudio && codecId != null ? new TrackHeader(codecId, trackNumber) : null;
        }

        /// <summary>Sums encoded payload bytes for one audio track without reading packet contents.</summary>
        private static long? ScanForPacketBytes(Stream s, long trackNumber)
        {
            s.Position = 0;
            return ScanPacketElements(s, s.Length, trackNumber, depth: 0);
        }

        private static long? ScanPacketElements(Stream s, long end, long trackNumber, int depth, bool openCluster = false)
        {
            if (depth > MaxDepth) return null;
            long total = 0;
            while (s.Position < end)
            {
                long start = s.Position;
                long id = ReadId(s);
                if (id < 0) return null;
                long size = ReadSize(s);
                if (size == SizeInvalid) return null;
                bool unknown = size == SizeUnknown;
                long childEnd = unknown ? end : s.Position + size;
                if (!unknown && (childEnd < s.Position || childEnd > end)) return null;

                // A segment-level sibling terminates an unknown-sized cluster. Let its parent consume it.
                if (openCluster && id is IdCluster or IdTracks or 0x114D9B74 or 0x1549A966 or 0x1C53BB6B or 0x1941A469 or 0x1043A770 or 0x1254C367)
                {
                    s.Position = start;
                    return total;
                }
                if (id is IdSegment or IdCluster or IdBlockGroup)
                {
                    long? found = ScanPacketElements(s, childEnd, trackNumber, depth + 1, unknown && id == IdCluster);
                    if (found == null || long.MaxValue - total < found.Value) return null;
                    total += found.Value;
                }
                else if (id is IdBlock or IdSimpleBlock)
                {
                    if (!TryReadBlockPayload(s, childEnd, trackNumber, out long bytes)) return null;
                    if (long.MaxValue - total < bytes) return null;
                    total += bytes;
                }
                else if (unknown) return null;

                if (s.Position <= start) return null;
                if (unknown && id == IdCluster) continue;
                if (unknown) return total;
                if (s.Position < childEnd) s.Position = childEnd;
            }
            return total;
        }

        private static bool TryReadBlockPayload(Stream s, long end, long selectedTrack, out long packetBytes)
        {
            packetBytes = 0;
            long track = ReadUnsignedVint(s, out int trackBytes);
            if (trackBytes == 0 || track < 0 || end - s.Position < 3) return false;
            s.Position += 2; // signed cluster-relative timecode
            int flags = s.ReadByte();
            if (flags < 0) return false;
            if (track != selectedTrack)
            {
                s.Position = end;
                return true;
            }

            int lacing = flags & 0x06;
            if (lacing == 0)
            {
                packetBytes = end - s.Position;
                s.Position = end;
                return true;
            }

            int countByte = s.ReadByte();
            if (countByte < 0) return false;
            int frameCount = countByte + 1;
            var sizes = new long[frameCount];
            if (lacing == 0x02) // Xiph lacing: 255 continuation bytes, then a shorter remainder.
            {
                for (int frame = 0; frame < frameCount - 1; frame++)
                {
                    long size = 0;
                    while (true)
                    {
                        int part = s.ReadByte();
                        if (part < 0 || long.MaxValue - size < part) return false;
                        size += part;
                        if (part != 255) break;
                    }
                    sizes[frame] = size;
                }
            }
            else if (lacing == 0x04) // EBML lacing: unsigned first size, then signed VINT deltas.
            {
                long size = ReadSize(s);
                if (size < 0) return false;
                sizes[0] = size;
                for (int frame = 1; frame < frameCount - 1; frame++)
                {
                    int first = s.ReadByte();
                    if (first < 0) return false;
                    int length = VintLength(first);
                    if (length is < 1 or > 8) return false;
                    long raw = first & (0xFF >> length);
                    for (int i = 1; i < length; i++)
                    {
                        int b = s.ReadByte();
                        if (b < 0) return false;
                        raw = (raw << 8) | (uint)b;
                    }
                    long bias = (1L << (7 * length - 1)) - 1;
                    size += raw - bias;
                    if (size < 0) return false;
                    sizes[frame] = size;
                }
            }
            else // Fixed-size lacing: the remaining payload is divided equally.
            {
                long remaining = end - s.Position;
                if (remaining < 0 || remaining % frameCount != 0) return false;
                long size = remaining / frameCount;
                for (int frame = 0; frame < frameCount - 1; frame++) sizes[frame] = size;
            }

            long payload = end - s.Position;
            for (int frame = 0; frame < frameCount - 1; frame++)
            {
                if (sizes[frame] < 0 || payload < sizes[frame]) return false;
                payload -= sizes[frame];
                packetBytes += sizes[frame];
            }
            if (payload < 0 || long.MaxValue - packetBytes < payload) return false;
            packetBytes += payload;
            s.Position = end;
            return true;
        }

        internal static long ReadUnsignedVint(Stream s, out int bytesRead)
        {
            bytesRead = 0;
            int first = s.ReadByte();
            if (first < 0) return -1;
            int length = VintLength(first);
            if (length is < 1 or > 8) return -1;
            long value = first & (0xFF >> length);
            bytesRead = length;
            for (int i = 1; i < length; i++)
            {
                int b = s.ReadByte();
                if (b < 0) { bytesRead = 0; return -1; }
                value = (value << 8) | (uint)b;
            }
            return value;
        }

        /// <summary>Reads an element ID with its marker bits intact, or -1 at EOF / on a bad VINT.</summary>
        internal static long ReadId(Stream s)
        {
            int first = s.ReadByte();
            if (first < 0) return -1;

            int length = VintLength(first);
            if (length is < 1 or > 4) return -1;   // element IDs are at most 4 bytes

            long id = first;
            for (int i = 1; i < length; i++)
            {
                int b = s.ReadByte();
                if (b < 0) return -1;
                id = (id << 8) | (uint)b;
            }
            return id;
        }

        /// <summary>
        /// Reads a size VINT with its marker stripped. Returns <see cref="SizeUnknown"/> when every
        /// value bit is set (the streaming "size not yet known" encoding) and
        /// <see cref="SizeInvalid"/> at EOF or on a malformed VINT.
        /// </summary>
        internal static long ReadSize(Stream s)
        {
            int first = s.ReadByte();
            if (first < 0) return SizeInvalid;

            int length = VintLength(first);
            if (length is < 1 or > 8) return SizeInvalid;

            long value = first & (0xFF >> length);
            for (int i = 1; i < length; i++)
            {
                int b = s.ReadByte();
                if (b < 0) return SizeInvalid;
                value = (value << 8) | (uint)b;
            }

            long allOnes = (1L << (7 * length)) - 1;
            if (value == allOnes) return SizeUnknown;

            return value;
        }

        /// <summary>Total VINT width in bytes, from the position of the leading 1 bit. 0 if none.</summary>
        private static int VintLength(int firstByte)
        {
            for (int length = 1; length <= 8; length++)
                if ((firstByte & (0x100 >> length)) != 0) return length;
            return 0;
        }

        private static bool ReadExactly(Stream s, byte[] buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = s.Read(buffer, offset, buffer.Length - offset);
                if (read <= 0) return false;
                offset += read;
            }
            return true;
        }
    }
}
