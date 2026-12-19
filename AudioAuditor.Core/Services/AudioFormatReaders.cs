using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Concentus.Structs;
using Concentus.Oggfile;
using NAudio.Wave;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Reads an Opus file from an Ogg container using Concentus, producing IEEE float PCM.
    /// </summary>
    public class OpusFileReader : WaveStream
    {
        private readonly Stream _stream;
        private readonly WaveFormat _waveFormat;
        private byte[] _pcmData = Array.Empty<byte>();
        private int _readOffset;
        private long _position;
        private readonly long _totalBytes;
        private readonly object _lock = new();
        private CompatibilityDecodeBudget.Lease? _pcmReservation;

        public OpusFileReader(string filePath) : this(filePath, default) { }

        public OpusFileReader(string filePath, System.Threading.CancellationToken cancellation)
            : this(filePath, cancellation, CompatibilityDecodeBudget.Shared) { }

        internal OpusFileReader(string filePath, System.Threading.CancellationToken cancellation, CompatibilityDecodeBudget budget)
        {
            cancellation.ThrowIfCancellationRequested();
            _stream = File.OpenRead(filePath);
            try
            {
                // Bounds cover Concentus packet indexes, parsed tags and initialization buffers.
                using var packetMemory = budget.Reserve(64L * 1024 * 1024);
                OpusCompatibilityInput.Validate(_stream, cancellation);
                // Channel count comes from the file's own OpusHead, not a guess. This was hardcoded
                // to 2, so every mono Opus file decoded through a stereo-configured decoder, was
                // reported as Stereo, and — both channels then being identical — was flagged
                // "Mono Duplicate" by the fake-stereo detector.
                var header = ReadOpusHeader(_stream);
                int channels = header.Channels;

                // Opus always decodes at 48 kHz regardless of what was fed to the encoder; the
                // OpusHead's "input sample rate" field is informational only. 48000 is correct here.
                int sampleRate = 48000;

                _stream.Position = 0;
#pragma warning disable CS0618 // OpusDecoder constructor is obsolete but works fine
                var decoder = new OpusDecoder(sampleRate, channels);
#pragma warning restore CS0618
                _waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);

                // Read all Opus packets and decode to short[], then convert to float
                var oggReader = new OpusOggReadStream(decoder, _stream);
                using var allSamples = new BufferedPcm(budget);
                long firstPageGranule = -1, firstPageSamples = 0;
                while (oggReader.HasNextPacket)
                {
                    cancellation.ThrowIfCancellationRequested();
                    long pageGranule = oggReader.PageGranulePosition;
                    short[]? pcm = oggReader.DecodeNextPacket();
                    if (pcm != null && pcm.Length > 0)
                    {
                        if (firstPageGranule < 0) firstPageGranule = pageGranule;
                        if (pageGranule == firstPageGranule) firstPageSamples += pcm.Length / channels;
                        allSamples.EnsureAdditional(pcm.Length);
                        for (int i = 0; i < pcm.Length; i++)
                            allSamples.Add(pcm[i] / 32768f * header.Gain);
                    }
                }

                if (allSamples.Count == 0) throw new InvalidDataException("Opus input contains no decodable audio.");
                long initialGranule = Math.Max(0, firstPageGranule - firstPageSamples);
                long skip = initialGranule + header.PreSkip;
                long keep = Math.Min(oggReader.GranuleCount - skip, allSamples.Count / channels - skip);
                if (skip < 0 || keep < 0 || skip > allSamples.Count / channels)
                    throw new InvalidDataException("Invalid Opus granule positions.");
                allSamples.Trim(checked((int)skip * channels), checked((int)keep * channels));
                _pcmData = allSamples.Finish(out _pcmReservation, cancellation);
                _totalBytes = _pcmData.Length;
                _readOffset = 0;
                _position = 0;
            }
            catch
            {
                _stream.Dispose();
                throw;
            }
        }

        /// <summary>Reads channel count, pre-skip and output gain from the Opus identification header.</summary>
        private static (int Channels, int PreSkip, float Gain) ReadOpusHeader(Stream stream)
        {
            try
            {
                long saved = stream.Position;
                stream.Position = 0;

                byte[] buf = new byte[8192];
                int read = stream.Read(buf, 0, buf.Length);
                stream.Position = saved;

                ReadOnlySpan<byte> magic = "OpusHead"u8;
                for (int i = 0; i + 19 <= read; i++)
                {
                    if (!buf.AsSpan(i, magic.Length).SequenceEqual(magic)) continue;

                    int channels = buf[i + 9] is 1 or 2 ? buf[i + 9] : 2;
                    int preSkip = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(i + 10));
                    float gain = MathF.Pow(10, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(i + 16)) / (20f * 256));
                    return (channels, preSkip, gain);
                }
            }
            catch { /* retain the compatibility defaults */ }

            return (2, 0, 1f);
        }

        public override WaveFormat WaveFormat => _waveFormat;
        public override long Length => _totalBytes;

        public override long Position
        {
            get { lock (_lock) return _position; }
            set
            {
                lock (_lock)
                {
                    _position = Math.Clamp(value, 0, _totalBytes);
                    // Snap to block alignment (8 bytes for stereo float32)
                    // to prevent misaligned reads producing garbage floats
                    int blockAlign = WaveFormat.BlockAlign;
                    _position = (_position / blockAlign) * blockAlign;
                    _readOffset = (int)_position;
                }
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            lock (_lock)
            {
                int available = _pcmData.Length - _readOffset;
                int toCopy = Math.Min(count, available);
                if (toCopy <= 0) return 0;

                Buffer.BlockCopy(_pcmData, _readOffset, buffer, offset, toCopy);
                _readOffset += toCopy;
                _position += toCopy;
                return toCopy;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _stream.Dispose();
                lock (_lock)
                {
                    _pcmData = [];
                    _pcmReservation?.Dispose();
                    _pcmReservation = null;
                }
            }
            base.Dispose(disposing);
        }
    }

}
