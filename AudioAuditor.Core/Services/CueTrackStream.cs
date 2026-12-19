using System;
using System.Threading;
using NAudio.Wave;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// One CUE track of an opened album, seen as a file of its own: position and length are the track's,
    /// and it ends at the track's last frame, so the player's seek bar, track end and gapless handoff work
    /// unchanged. Consecutive tracks share their boundary frame, so none is lost or repeated.
    /// </summary>
    public sealed class CueTrackStream : WaveStream
    {
        private const int PrimeMilliseconds = 100;

        private readonly DecoderResult _album;
        private readonly ISampleProvider _source;
        private readonly WaveStream _seekable;
        private readonly long _firstFrame;
        private readonly float[] _primed;
        private int _primedOffset, _primedCount;
        private float[] _samples = Array.Empty<float>();
        private long _position;

        /// <summary>
        /// Takes ownership of <paramref name="album"/> on success. Decodes the track's first moments here so
        /// a late track waits on the opening thread, not the audio thread during a gapless handoff.
        /// </summary>
        internal CueTrackStream(DecoderResult album, TimeSpan start, TimeSpan end, CancellationToken cancellation = default)
        {
            _album = album;
            _source = album.Source ?? throw new ArgumentException("The decoder has no samples.", nameof(album));
            _seekable = (WaveStream?)album.Reader ?? (WaveStream?)album.MfReader ?? album.WaveStreamReader
                ?? throw new ArgumentException("The decoder can't seek.", nameof(album));
            WaveFormat = _source.WaveFormat;
            long total = FrameAt(_seekable.Length / _seekable.WaveFormat.BlockAlign, _seekable.WaveFormat.SampleRate, WaveFormat.SampleRate);
            _firstFrame = Math.Min(total, FrameOf(start));
            long lastFrame = end > start ? Math.Min(total, FrameOf(end)) : total;
            Length = (lastFrame - _firstFrame) * WaveFormat.BlockAlign;

            using var cancelled = cancellation.Register(Cancel);
            MoveSource(0);
            _primed = new float[Math.Min(WaveFormat.SampleRate * PrimeMilliseconds / 1000 * WaveFormat.Channels, Length / sizeof(float))];
            _primedCount = _source.Read(_primed, 0, _primed.Length);
            cancellation.ThrowIfCancellationRequested();
        }

        public override WaveFormat WaveFormat { get; }
        public override long Length { get; }

        public override long Position
        {
            get => Volatile.Read(ref _position);
            set
            {
                long position = Math.Clamp(value, 0, Length) / WaveFormat.BlockAlign * WaveFormat.BlockAlign;
                MoveSource(position / WaveFormat.BlockAlign);
                _primedOffset = _primedCount = 0;
                Volatile.Write(ref _position, position);
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int bytes = (int)Math.Min(count, Length - _position);
            int wanted = bytes / WaveFormat.BlockAlign * WaveFormat.Channels;
            if (wanted <= 0) return 0;
            if (_samples.Length < wanted) _samples = new float[wanted];
            int fromPrime = Math.Min(wanted, _primedCount - _primedOffset);
            if (fromPrime > 0)
            {
                Array.Copy(_primed, _primedOffset, _samples, 0, fromPrime);
                _primedOffset += fromPrime;
            }
            int read = fromPrime + (wanted > fromPrime ? _source.Read(_samples, fromPrime, wanted - fromPrime) : 0);
            Buffer.BlockCopy(_samples, 0, buffer, offset, read * sizeof(float));
            Volatile.Write(ref _position, _position + read * sizeof(float));
            return read * sizeof(float);
        }

        /// <summary>Wakes a Read waiting on the album's decoder, as the player does before taking its reader lock.</summary>
        public void PrepareSeek() => (_album.WaveStreamReader as ProgressivePlaybackStream)?.PrepareSeek();

        /// <summary>Stops the album's decoder without waiting for it.</summary>
        public void Cancel() => (_album.WaveStreamReader as ProgressivePlaybackStream)?.Cancel();

        private void MoveSource(long trackFrame)
        {
            var format = _seekable.WaveFormat;
            _seekable.Position = FrameAt(_firstFrame + trackFrame, WaveFormat.SampleRate, format.SampleRate) * format.BlockAlign;
        }

        private long FrameOf(TimeSpan time) => (long)Math.Round(time.TotalSeconds * WaveFormat.SampleRate);

        private static long FrameAt(long frame, int fromRate, int toRate)
            => fromRate == toRate ? frame : (long)Math.Round(frame * (double)toRate / fromRate);

        protected override void Dispose(bool disposing)
        {
            if (disposing) _album.Dispose();
            base.Dispose(disposing);
        }
    }
}
