using System.Buffers.Binary;
using System.Security.Cryptography;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

public static class AudioIntegrityService
{
    private static readonly TimeSpan ExternalDecodeLimit = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Per-file scan deadline shared by the GUI and the CLI. Verification decodes the whole file after
    /// the normal analysis, so it gets its own allowance; inside the bare two minutes, long files used
    /// to time out and never receive an integrity result.
    /// </summary>
    public static TimeSpan ScanTimeBudget(bool integrityEnabled)
        => TimeSpan.FromSeconds(120) + (integrityEnabled ? ExternalDecodeLimit : TimeSpan.Zero);

    public static AudioIntegrityResult Verify(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var file = File.OpenRead(path);
            byte[] magic = new byte[12];
            int read = file.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false);
            // Tags before or after the stream are not audio and say nothing about its health.
            file.Position = AudioContentType.SkipId3(file);
            byte[] marker = new byte[4];
            if (file.ReadAtLeast(marker, 4, throwOnEndOfStream: false) == 4 && marker.AsSpan().SequenceEqual("fLaC"u8))
            {
                long end = AudioPayloadHash.AudioEnd(file);
                file.Position = AudioContentType.SkipId3(file);
                return VerifyFlac(file, end, cancellationToken);
            }
            file.Position = 0;
            if (read == 12 && magic.AsSpan(8, 4).SequenceEqual("WAVE"u8)
                && (magic.AsSpan(0, 4).SequenceEqual("RIFF"u8) || magic.AsSpan(0, 4).SequenceEqual("RF64"u8)))
                return VerifyWave(file, cancellationToken);
            if (file.Length == 0) return new(AudioIntegrityStatus.Failed, "File size", "The file is empty.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        { return new(AudioIntegrityStatus.Failed, "Native container and audio validation", ex.Message); }
        catch (NotSupportedException) { return VerifyExternal(path, cancellationToken, limited: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OverflowException)
        { return new(AudioIntegrityStatus.Error, Details: "Verification could not complete: " + ex.Message); }
        catch (Exception ex)
        { return new(AudioIntegrityStatus.Error, Details: "The verifier could not interpret this file: " + ex.Message); }
        return VerifyExternal(path, cancellationToken, limited: false);
    }

    private static AudioIntegrityResult VerifyFlac(FileStream file, long end, CancellationToken token)
    {
        byte[] header = new byte[4]; file.ReadExactly(header);
        byte[]? info = null;
        bool last;
        do
        {
            token.ThrowIfCancellationRequested(); file.ReadExactly(header);
            last = (header[0] & 128) != 0;
            int type = header[0] & 127, length = (header[1] << 16) | (header[2] << 8) | header[3];
            if (length > end - file.Position) throw new InvalidDataException("FLAC metadata extends beyond the file.");
            if (info == null && (type != 0 || length != 34)) throw new InvalidDataException("FLAC must start with a 34-byte STREAMINFO block.");
            if (type == 0)
            {
                if (info != null || length != 34) throw new InvalidDataException("FLAC STREAMINFO is duplicated or malformed.");
                info = new byte[34]; file.ReadExactly(info);
            }
            else file.Position += length;
        } while (!last);
        ulong packed = BinaryPrimitives.ReadUInt64BigEndian(info!.AsSpan(10, 8));
        int rate = (int)(packed >> 44), channels = (int)((packed >> 41) & 7) + 1, bits = (int)((packed >> 36) & 31) + 1;
        long expected = (long)(packed & 0xfffffffffUL);
        int blockSize = BinaryPrimitives.ReadUInt16BigEndian(info.AsSpan(2, 2));
        if (rate == 0 || blockSize < 16 || bits < 4) throw new InvalidDataException("FLAC STREAMINFO audio parameters are invalid.");
        if (bits > 24) throw new NotSupportedException("Native integrity verification supports FLAC up to 24 bits.");
        int ceiling = checked(blockSize * channels * 4 + 65536);
        var encoded = new byte[ceiling];
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        int bytesPerSample = (bits + 7) / 8;
        var pcm = new byte[blockSize * channels * bytesPerSample];
        long frames = 0, frameNumber = 0;
        while (file.Position < end)
        {
            token.ThrowIfCancellationRequested();
            long offset = file.Position;
            int length = file.ReadAtLeast(encoded, (int)Math.Min(encoded.Length, end - offset), throwOnEndOfStream: false);
            var frame = FlacFileReader.DecodePlaybackFrame(encoded, length, channels, bits, rate, nativeSamples: samples =>
            {
                if (samples[0].Length > blockSize) throw new InvalidDataException("FLAC frame exceeds the declared maximum block size.");
                int cursor = 0;
                for (int i = 0; i < samples[0].Length; i++)
                    for (int channel = 0; channel < channels; channel++)
                        for (int b = 0; b < bytesPerSample; b++) pcm[cursor++] = (byte)(samples[channel][i] >> (b * 8));
                md5.AppendData(pcm, 0, cursor);
            });
            if (frame.FrameNumber != (frame.Variable ? frames : frameNumber)) throw new InvalidDataException("FLAC frame sequence contains a gap or duplicate.");
            frames += frame.Samples.Length / channels; frameNumber++;
            if (expected > 0 && frames > expected) throw new InvalidDataException("FLAC contains more samples than declared.");
            file.Position = offset + frame.Bytes;
        }
        if (frames == 0 || expected > 0 && frames != expected) throw new InvalidDataException("FLAC audio ends before its declared sample count.");
        byte[] actual = md5.GetHashAndReset();
        bool hasMd5 = info.AsSpan(18, 16).ContainsAnyExcept((byte)0);
        if (hasMd5 && !actual.AsSpan().SequenceEqual(info.AsSpan(18, 16)))
            throw new InvalidDataException("FLAC audio MD5 does not match STREAMINFO; the audio or stored checksum has changed.");
        return new(AudioIntegrityStatus.Passed, "FLAC metadata, frame CRC-8/CRC-16, frame sequence, sample count" + (hasMd5 ? ", audio MD5" : ""),
            hasMd5 ? "All encoded frames and the stored audio checksum verified." : "All frames verified. STREAMINFO contains no audio MD5 to compare.");
    }

    private static AudioIntegrityResult VerifyWave(FileStream file, CancellationToken token)
    {
        using var reader = new BinaryReader(file, System.Text.Encoding.ASCII, leaveOpen: true);
        string kind = new(reader.ReadChars(4)); uint riffSize = reader.ReadUInt32(); reader.ReadUInt32();
        bool streamed = StreamedWaveReader.HasPlaceholderLength(file);
        long end = kind == "RF64" || streamed ? file.Length : checked((long)riffSize + 8);
        if (end > file.Length || end < 12) throw new InvalidDataException("WAVE container size exceeds the available data.");
        long rfData = -1; bool hasDs64 = false, hasFormat = false, hasData = false;
        int align = 0, code = 0, bits = 0;
        byte[] buffer = new byte[65536];
        while (file.Position < end)
        {
            token.ThrowIfCancellationRequested();
            if (end - file.Position < 8) throw new InvalidDataException("WAVE ends with an incomplete chunk header.");
            string id = new(reader.ReadChars(4)); uint size32 = reader.ReadUInt32();
            if (kind == "RF64" && size32 == uint.MaxValue && (id != "data" || rfData < 0))
                throw new NotSupportedException("This RF64 size-table layout requires an external decoder.");
            long length = size32 == uint.MaxValue && id == "data" && rfData >= 0 ? rfData : size32;
            if (streamed && id == "data") length = end - file.Position;
            if (length > end - file.Position) throw new InvalidDataException("WAVE chunk extends beyond the container.");
            long next = checked(file.Position + length + (length & 1));
            if (streamed && id == "data") next = end;
            if (next > end) throw new InvalidDataException("WAVE chunk padding is missing.");
            if (id == "ds64" && kind == "RF64")
            {
                if (hasDs64 || length < 28) throw new InvalidDataException("RF64 size table is malformed.");
                ulong declaredEnd = reader.ReadUInt64(), dataLength = reader.ReadUInt64();
                if (declaredEnd > long.MaxValue - 8 || dataLength > long.MaxValue) throw new InvalidDataException("RF64 lengths are invalid.");
                end = (long)declaredEnd + 8; rfData = (long)dataLength; hasDs64 = true;
                if (end > file.Length || end < next) throw new InvalidDataException("RF64 container size is invalid.");
            }
            else if (id == "fmt ")
            {
                if (hasFormat || length < 16) throw new InvalidDataException("WAVE format chunk is malformed.");
                code = reader.ReadUInt16(); int channels = reader.ReadUInt16(); uint rate = reader.ReadUInt32(); reader.ReadUInt32();
                align = reader.ReadUInt16(); bits = reader.ReadUInt16();
                if (code == 65534 && length >= 40) { file.Position += 8; code = reader.ReadUInt16(); }
                if (code is not (1 or 3)) throw new NotSupportedException("Compressed WAVE requires an external decoder.");
                if (channels is < 1 or > 32 || rate == 0 || bits is not (8 or 16 or 24 or 32 or 64)
                    || align != channels * (bits / 8) || code == 3 && bits is not (32 or 64))
                    throw new InvalidDataException("WAVE sample format or frame alignment is invalid.");
                hasFormat = true;
            }
            else if (id == "data")
            {
                if (!hasFormat || hasData) throw new NotSupportedException("This WAVE chunk layout requires an external decoder.");
                // An odd-length payload may be followed by one pad byte, which a stored size would exclude.
                if (streamed && align > 1 && length % align == 1 && (length & 1) == 0)
                {
                    long start = file.Position;
                    file.Position = end - 1;
                    if (file.ReadByte() == 0) length--;
                    file.Position = start;
                }
                if (length == 0 || length % align != 0) throw new InvalidDataException("WAVE data contains an incomplete or empty audio payload.");
                long remaining = length;
                while (remaining > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(buffer.Length, remaining);
                    if (code == 3) count -= count % (bits / 8);
                    file.ReadExactly(buffer.AsSpan(0, count)); remaining -= count;
                    if (code == 3)
                        for (int i = 0; i < count; i += bits / 8)
                            if (bits == 32 ? !float.IsFinite(BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(i, 4))))
                                : !double.IsFinite(BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(i, 8)))))
                                throw new InvalidDataException("WAVE contains non-finite audio samples.");
                }
                hasData = true;
            }
            file.Position = next;
        }
        if (!hasData || !hasFormat || kind == "RF64" && !hasDs64) throw new InvalidDataException("WAVE is missing a required audio or size chunk.");
        return new(end == file.Length ? AudioIntegrityStatus.Passed : AudioIntegrityStatus.Incomplete,
            "RIFF/RF64 bounds, PCM frame alignment, complete payload, finite float samples",
            streamed ? "Structural checks passed to the end of the file. The header was written without a length, which is normal for streamed or piped audio, so a cut-off ending cannot be detected."
                : end == file.Length ? "Structural checks passed. WAVE has no embedded audio checksum; valid sample values cannot prove unchanged audio."
                : "The declared container ends before the file does; trailing data was not verified.");
    }

    /// <summary>
    /// FFmpeg runs at <c>-v error -xerror</c>, so anything it reports is a real error. Only a tool
    /// that never ran, ran out of time, or had no decoder for a stream is something other than damage.
    /// </summary>
    // String-matched against FFmpeg's English messages: if FFmpeg rewords the decoder-missing text,
    // those files surface as Failed instead of Unavailable (pinned by a test against FFmpeg 8.1).
    internal static AudioIntegrityStatus ClassifyFfmpegFailure(string message)
    {
        if (message.Contains("Unable to start the media tool", StringComparison.Ordinal)
            || message.Contains("exceeded its time limit", StringComparison.Ordinal)) return AudioIntegrityStatus.Error;
        if (message.Contains("no decoder found", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Error while opening decoder", StringComparison.OrdinalIgnoreCase)) return AudioIntegrityStatus.Unavailable;
        return AudioIntegrityStatus.Failed;
    }

    /// <summary>
    /// FFmpeg checks FLAC frame CRCs but never compares the STREAMINFO audio MD5, so FLAC inside
    /// Matroska or Ogg used to pass on frame checksums alone. Each FLAC stream is copied out
    /// unchanged (the remux keeps STREAMINFO byte for byte) and run through the native verifier.
    /// Returns null when there is nothing to add or the extra check could not run.
    /// </summary>
    private static AudioIntegrityResult? VerifyEmbeddedFlac(string ffmpeg, string path, CancellationToken token)
    {
        string probe = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(ffmpeg))!, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        if (!File.Exists(probe)) return null;
        string full = Path.GetFullPath(path);
        try
        {
            string codecs = ExternalMediaTool.RunAsync(probe, new[] { "-v", "error", "-select_streams", "a", "-show_entries", "stream=codec_name",
                "-of", "csv=p=0", full }, TimeSpan.FromSeconds(30), token, failOnErrorOutput: true).GetAwaiter().GetResult();
            int[] flac = codecs.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select((codec, index) => (codec, index)).Where(s => s.codec == "flac").Select(s => s.index).ToArray();
            if (flac.Length == 0) return null;
            bool allMd5 = true;
            foreach (int stream in flac)
            {
                string temp = Path.Combine(Path.GetTempPath(), "audioauditor-flac-" + Guid.NewGuid().ToString("N") + ".flac");
                try
                {
                    ExternalMediaTool.RunAsync(ffmpeg, new[] { "-nostdin", "-hide_banner", "-v", "error", "-i", full, "-map", $"0:a:{stream}",
                        "-c", "copy", "-f", "flac", temp }, ExternalDecodeLimit, token, failOnErrorOutput: true).GetAwaiter().GetResult();
                    using var file = File.OpenRead(temp);
                    allMd5 &= VerifyFlac(file, file.Length, token).Checks.EndsWith("audio MD5", StringComparison.Ordinal);
                }
                catch (Exception damage) when (damage is InvalidDataException or EndOfStreamException)
                {
                    return new(AudioIntegrityStatus.Failed, $"Strict FFmpeg decode; native FLAC verification of audio stream {stream}", damage.Message);
                }
                finally { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            }
            return new(AudioIntegrityStatus.Passed, "Strict full decode of all audio streams with FFmpeg; embedded FLAC frame CRC-8/CRC-16, frame sequence, sample count"
                + (allMd5 ? ", audio MD5" : ""), allMd5 ? "All audio decoded cleanly and every embedded FLAC stream matched its stored audio checksum."
                    : "All audio decoded cleanly. At least one embedded FLAC stream stores no audio MD5 to compare.");
        }
        catch (OperationCanceledException) { throw; }
        // A remux or probe that cannot run, or a FLAC variant the native verifier does not support,
        // leaves the FFmpeg decode result standing rather than turning into a failure.
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException
            or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return null; }
    }

    private static AudioIntegrityResult VerifyExternal(string path, CancellationToken token, bool limited)
    {
        if (SupportedFormats.NoDecoderExists.Contains(Path.GetExtension(path)))
            return new(AudioIntegrityStatus.Unavailable, Details: "No decoder exists for this format, so its audio cannot be verified.");
        string? ffmpeg = FfmpegDecoder.FfmpegPath;
        if (ffmpeg == null) return new(AudioIntegrityStatus.Unavailable, Details: "No strict verifier is available for this format. Install FFmpeg in Settings > Extended formats.");
        try
        {
            ExternalMediaTool.RunAsync(ffmpeg, new[] { "-nostdin", "-hide_banner", "-v", "error", "-xerror", "-err_detect",
                "crccheck+bitstream+buffer+explode", "-i", Path.GetFullPath(path), "-map", "0:a", "-f", "null", "-" },
                ExternalDecodeLimit, token, failOnErrorOutput: true).GetAwaiter().GetResult();
            if (limited)
                return new(AudioIntegrityStatus.Incomplete, "Strict full decode of all audio streams with FFmpeg",
                    "Decode completed, but native checksum verification is unavailable for this variant.");
            return VerifyEmbeddedFlac(ffmpeg, path, token) ?? new(AudioIntegrityStatus.Passed, "Strict full decode of all audio streams with FFmpeg",
                "No decoding errors were reported. Checks depend on the codec; this does not prove the recording matches an original source.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            var status = ex is System.ComponentModel.Win32Exception ? AudioIntegrityStatus.Error : ClassifyFfmpegFailure(ex.Message);
            return new(status, "Strict FFmpeg decode", status == AudioIntegrityStatus.Unavailable
                ? "No decoder is available for an audio stream in this file, so it could not be verified. " + ex.Message : ex.Message);
        }
    }
}
