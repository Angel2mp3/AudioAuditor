using System;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Reads and writes gzipped JSON for the app's own data files (scan cache, stats, colour cache).
    ///
    /// These files are plain JSON on disk and grow with the user's library — a 50,000-entry scan
    /// cache is tens of megabytes of extremely repetitive text. Gzip takes ~90% off it, and the
    /// cost is noise next to the <see cref="JsonSerializer"/> pass both paths pay anyway.
    ///
    /// Loading sniffs the gzip magic bytes rather than trusting the file extension, so a file that
    /// was hand-copied, half-migrated, or restored from a backup under the wrong name still reads.
    /// Nothing here throws: every caller treats a failure as "no data yet" and rebuilds, and that
    /// contract must not change.
    /// </summary>
    public static class CompressedJsonStore
    {
        // Deflate at Fastest gets 88% where Optimal gets 92%, for ~40% less CPU. On a file this
        // repetitive the last few percent are not worth the wait on a save that blocks the caller.
        private const CompressionLevel Level = CompressionLevel.Fastest;

        private const byte GzipMagic0 = 0x1F;
        private const byte GzipMagic1 = 0x8B;

        /// <summary>
        /// Serialises <paramref name="value"/> as gzipped JSON to <paramref name="gzPath"/>.
        /// Writes to a sibling temp file and moves it into place, so an interrupted or failed write
        /// leaves the previous good file untouched instead of a truncated one.
        /// </summary>
        /// <returns>True if the file was written.</returns>
        public static bool Save<T>(string gzPath, T value, JsonSerializerOptions? options = null)
        {
            if (string.IsNullOrEmpty(gzPath)) return false;

            string temp = gzPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var dir = Path.GetDirectoryName(gzPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var gzip = new GZipStream(file, Level))
                {
                    JsonSerializer.Serialize(gzip, value, options);
                }

                File.Move(temp, gzPath, overwrite: true);
                return true;
            }
            catch
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                return false;
            }
        }

        /// <summary>
        /// Loads <paramref name="gzPath"/>, falling back to <paramref name="legacyPlainPath"/> (the
        /// pre-compression file) when the gzipped one is absent. Either path may hold gzipped or
        /// plain JSON — the content decides, not the name.
        /// </summary>
        /// <returns>The deserialised value, or <c>default</c> if neither file exists or is readable.</returns>
        public static T? Load<T>(string gzPath, string? legacyPlainPath = null, JsonSerializerOptions? options = null)
        {
            var result = LoadFile<T>(gzPath, options);
            if (result is not null) return result;

            if (!string.IsNullOrEmpty(legacyPlainPath) &&
                !string.Equals(legacyPlainPath, gzPath, StringComparison.OrdinalIgnoreCase))
            {
                return LoadFile<T>(legacyPlainPath, options);
            }

            return default;
        }

        /// <summary>
        /// Gets the final gzip member's size modulo 2^32, or 0 when unknown.
        /// </summary>
        public static long GetUncompressedSize(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length < 18) return 0;

                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                Span<byte> head = stackalloc byte[2];
                if (fs.Read(head) != 2 || head[0] != GzipMagic0 || head[1] != GzipMagic1) return 0;

                return ReadGzipTrailerSize(fs);
            }
            catch { return 0; }
        }

        /// <summary>True when the file starts with the gzip magic bytes.</summary>
        public static bool IsGzip(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                Span<byte> head = stackalloc byte[2];
                return fs.Read(head) == 2 && head[0] == GzipMagic0 && head[1] == GzipMagic1;
            }
            catch { return false; }
        }

        internal static T? LoadBounded<T>(string path, long maxPlainBytes, long maxCompressedBytes,
            long maxDecompressedBytes, out bool sizeLimitExceeded)
            => LoadFile<T>(path, null, out sizeLimitExceeded, maxPlainBytes, maxCompressedBytes, maxDecompressedBytes);

        private static T? LoadFile<T>(string path, JsonSerializerOptions? options)
            => LoadFile<T>(path, options, out _);

        private static T? LoadFile<T>(string path, JsonSerializerOptions? options, out bool sizeLimitExceeded,
            long maxPlainBytes = long.MaxValue, long maxCompressedBytes = long.MaxValue, long maxDecompressedBytes = long.MaxValue)
        {
            sizeLimitExceeded = false;
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return default;

                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (file.Length == 0) return default;

                // Peek at the first two bytes and rewind, so one code path handles both the
                // migrated .gz file and any plain-JSON file left over from an older build.
                Span<byte> head = stackalloc byte[2];
                bool gzipped = file.Read(head) == 2 && head[0] == GzipMagic0 && head[1] == GzipMagic1;
                if (file.Length > (gzipped ? maxCompressedBytes : maxPlainBytes) ||
                    (gzipped && maxDecompressedBytes != long.MaxValue && ReadGzipTrailerSize(file) > maxDecompressedBytes))
                {
                    sizeLimitExceeded = true;
                    return default;
                }
                file.Position = 0;

                if (!gzipped)
                    return JsonSerializer.Deserialize<T>(file, options);

                using var gzip = new GZipStream(file, CompressionMode.Decompress);
                if (maxDecompressedBytes == long.MaxValue) return JsonSerializer.Deserialize<T>(gzip, options);
                using var bounded = new BoundedReadStream(gzip, maxDecompressedBytes);
                return JsonSerializer.Deserialize<T>(bounded, options);
            }
            catch (DecompressionLimitException)
            {
                sizeLimitExceeded = true;
                return default;
            }
            catch
            {
                // Truncated gzip, malformed JSON, locked file — all mean "no usable data", which
                // every caller already handles by starting empty.
                return default;
            }
        }

        private static uint ReadGzipTrailerSize(Stream stream)
        {
            if (stream.Length < 18) return 0;
            stream.Seek(-4, SeekOrigin.End);
            Span<byte> tail = stackalloc byte[4];
            return stream.Read(tail) == tail.Length ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(tail) : 0;
        }

        private sealed class DecompressionLimitException : IOException;

        internal sealed class BoundedReadStream(Stream source, long limit) : Stream
        {
            private long _remaining = limit;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                if (buffer.IsEmpty) return 0;
                if (_remaining == 0)
                {
                    if (source.Read(buffer[..1]) != 0) throw new DecompressionLimitException();
                    return 0;
                }

                int read = source.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
                _remaining -= read;
                return read;
            }
        }
    }
}
