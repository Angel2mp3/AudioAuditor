using System;
using System.IO;
using System.Runtime.InteropServices;
using AudioQualityChecker.Abstractions;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NAudio.Vorbis;

namespace AudioQualityChecker.Services
{
    public enum CrossfadeType
    {
        Linear,      // straight amplitude lines
        EqualPower,  // sin/cos curves for steady perceived loudness
        Natural,     // complementary quadratic
        Sequential,  // fade-out completes before fade-in begins
        SmoothStep,
        FastFade,
        SlowBlend,
    }

    public partial class AudioPlayer : IDisposable
    {
        private System.Threading.CancellationTokenSource? _trueHdOpenCancellation;
        private readonly IPlaybackSettings _playbackSettings;
        private PlaybackSettingsSnapshot _currentPlaybackSettings = null!;
        // IWavePlayer rather than WaveOutEvent so the cross-platform build can slot in
        // OpenAlWavePlayer. On Windows this is still a WaveOutEvent — see CreateOutputDevice().
        private IWavePlayer? _waveOut;
        private AudioFileReader? _reader;           // Primary reader (MP3, WAV, AIFF, WMA)
        private MediaFoundationReader? _mfReader;    // Fallback for other formats
        private SampleChannel? _sampleChannel;       // Volume wrapper for MF fallback
        private WaveStream? _waveStreamReader;       // Tracks WaveStream for Opus/Vorbis/DSD/WAV readers
        private IDisposable? _extraDisposable;       // Third-fallback reader cleanup
        private IDisposable? _extraDisposable2;      // Third-fallback conversion stream cleanup
        private string? _currentFile;
        private bool _disposed;
        private float _userVolume = 1f;
        private float _normalizationGain = 1f;
        private float _normalizationEnvelope = 1f;                 // below 1 while a higher gain is being approached
        private System.Threading.Timer? _normalizationRampTimer;
        private const int NormalizationRampMs = 1000;
        private float LevelGain => _normalizationGain * _normalizationEnvelope;
        private long _playbackGeneration;
        private System.Threading.CancellationTokenSource? _normalizationCancellation;
        private long _normalizationGeneration;
        internal Func<string, System.Threading.CancellationToken, float>? NormalizationGainOverride { get; set; }
        /// <summary>Stands in for the audio device, so tests can run real playback without a sound.</summary>
        internal Func<IWavePlayer>? OutputOverride { get; set; }
        private float _crossfadeInEnvelope = 1f;
        private float _fadeOutGainScale = 1f;
        private float _fadeOutEnvelope = 1f;

        // Crossfade support
        private IWavePlayer? _fadeOutDevice;
        private AudioFileReader? _fadeOutReader;
        private MediaFoundationReader? _fadeOutMfReader;
        private WaveStream? _fadeOutWaveStreamReader;
        private SampleChannel? _fadeOutSampleChannel;
        private IDisposable? _fadeOutExtraDisposable;
        private IDisposable? _fadeOutExtraDisposable2;
        private System.Threading.Timer? _fadeTimer;
        private System.Threading.Timer? _startFadeTimer; // ramps volume at playback start to avoid clicks
        private int _crossfadeDurationMs = 5000;
        private const int FadeStepMs = 40;
        public CrossfadeType CrossfadeCurve { get; set; } = CrossfadeType.EqualPower;

        // Visualizer sample capture
        private readonly float[] _vizBuffer = new float[8192];
        private int _vizWritePos;
        private float _vizCapturedUserVolume = 1f;
        private readonly object _vizLock = new();
        private int _vizResetPending;
        public int VisualizerSampleRate { get; private set; } = 44100;
        public int VisualizerChannels { get; private set; } = 2;

        // Post-seek safety: generation counter detects seeks that happen while
        // _source.Read() is in progress (corrupting the decode buffer), then
        // hard-mute + fade-in provides clean silence while the decoder stabilizes.
        private int _seekGeneration;                       // incremented atomically by Seek()
        private int _seekMuteBuffers;                      // read() calls to hard-mute after seek
        private int _seekFadeSamplesRemaining;
        private const int SeekFadeSamples = 1764;          // ~40ms at 44.1kHz
        private int _seekFadeTotalSamples = SeekFadeSamples;
        // Set by Play: the next pipeline's first buffer starts a track fade-in counted in samples.
        // A timer-driven fade starts before the device asks for audio and depends on the thread
        // pool; right after launch its ticks arrive late and the opening of the track plays muted.
        private int _startFadePending;
        private const int StartFadeMs = 150;

        // Serializes reader state mutations (Seek) against the audio thread's Read so
        // that NAudio's internal state can't be corrupted by a concurrent CurrentTime=
        // write. Without this, a lyric click while scanning (heavy ThreadPool load)
        // can crash the process inside the MP3/MediaFoundation decoder.
        internal readonly object _readerLock = new();
        private object _decoderReadLock = new();
        private long _currentPositionTicks;
        private long _totalDurationTicks;

        // Equalizer
        private Equalizer? _equalizer;
        public Equalizer? CurrentEqualizer => _equalizer;

        // Spatial Audio
        private SpatialAudioProcessor? _spatialAudio;
        public SpatialAudioProcessor? CurrentSpatialAudio => _spatialAudio;

        // Gapless playback
        private GaplessSampleProvider? _gaplessProvider;
        private GaplessNextTrack? _gaplessNext; // pre-loaded next track
        public event EventHandler? GaplessTrackChanged; // fired on seamless track switch

        public AudioPlayer()
#if CROSS_PLATFORM
            : this(new AvaloniaPlaybackSettings())
#else
            : this(new ThemeManagerSettings())
#endif
        {
        }

        public AudioPlayer(IPlaybackSettings playbackSettings)
        {
            _playbackSettings = playbackSettings ?? throw new ArgumentNullException(nameof(playbackSettings));
            RefreshPlaybackSettings();
        }

        private void RefreshPlaybackSettings(IPlaybackSettings? playbackSettings = null)
        {
            _currentPlaybackSettings = PlaybackSettingsSnapshot.From(playbackSettings ?? _playbackSettings);
            CrossfadeDurationSeconds = _currentPlaybackSettings.CrossfadeDurationSeconds;
            CrossfadeCurve = ToCrossfadeType(_currentPlaybackSettings.CrossfadeCurve);
        }

        private static CrossfadeType ToCrossfadeType(PlaybackCrossfadeCurve curve) => curve switch
        {
            PlaybackCrossfadeCurve.Linear => CrossfadeType.Linear,
            PlaybackCrossfadeCurve.Natural => CrossfadeType.Natural,
            PlaybackCrossfadeCurve.Sequential => CrossfadeType.Sequential,
            PlaybackCrossfadeCurve.SmoothStep => CrossfadeType.SmoothStep,
            PlaybackCrossfadeCurve.FastFade => CrossfadeType.FastFade,
            PlaybackCrossfadeCurve.SlowBlend => CrossfadeType.SlowBlend,
            _ => CrossfadeType.EqualPower
        };

        private float GetEqualizerGain(int band)
        {
            var gains = _currentPlaybackSettings.EqualizerGains;
            return band >= 0 && band < gains.Count ? gains[band] : 0f;
        }

        public (float[] Samples, float UserVolume) GetVisualizerSnapshot(int count)
        {
            using var capture = TryEnterVisualizerCapture();
            if (!capture.HasValue)
                return (new float[Math.Min(count, _vizBuffer.Length)], _vizCapturedUserVolume);
            ApplyPendingVisualizerReset();
            int actual = Math.Min(count, _vizBuffer.Length);
            float[] result = new float[actual];
            CopyVisualizerLocked(result, actual);
            return (result, _vizCapturedUserVolume);
        }

        /// <summary>
        /// Fills <paramref name="destination"/> with the most recent samples and returns how many
        /// were written. Lets render loops reuse one buffer instead of allocating per frame — the
        /// spectrogram asks for 4096 floats at 60 Hz, which was ~1 MB/s of garbage on its own.
        /// The ring splits into at most two contiguous runs, so this is two Array.Copy calls rather
        /// than a per-element modulo taken while holding the audio lock.
        /// </summary>
        public int GetVisualizerSnapshot(float[] destination, out float userVolume)
        {
            using var capture = TryEnterVisualizerCapture();
            if (!capture.HasValue)
            {
                int cleared = Math.Min(destination.Length, _vizBuffer.Length);
                Array.Clear(destination, 0, cleared);
                userVolume = _vizCapturedUserVolume;
                return cleared;
            }
            ApplyPendingVisualizerReset();
            int actual = Math.Min(destination.Length, _vizBuffer.Length);
            CopyVisualizerLocked(destination, actual);
            userVolume = _vizCapturedUserVolume;
            return actual;
        }

        private void CopyVisualizerLocked(float[] destination, int actual)
        {
            int start = (_vizWritePos - actual + _vizBuffer.Length) % _vizBuffer.Length;
            int firstRun = Math.Min(actual, _vizBuffer.Length - start);
            Array.Copy(_vizBuffer, start, destination, 0, firstRun);
            if (firstRun < actual)
                Array.Copy(_vizBuffer, 0, destination, firstRun, actual - firstRun);
        }

        /// <summary>
        /// Clears the visualizer capture ring buffer. Call on track change so the visualizer starts
        /// the new song from a clean baseline instead of bleeding the previous track's trailing
        /// samples through for the first second or two (which reads as a laggy/garbled transition).
        /// </summary>
        public void ResetVisualizerCapture()
        {
            Interlocked.Exchange(ref _vizResetPending, 1);
            using var capture = TryEnterVisualizerCapture();
            if (!capture.HasValue) return;
            ApplyPendingVisualizerReset();
        }

        // Display samples are optional: neither the dispatcher nor audio callback may wait for them.
        private VisualizerCaptureLease? TryEnterVisualizerCapture() => Monitor.TryEnter(_vizLock)
            ? new VisualizerCaptureLease(_vizLock) : null;

        private readonly struct VisualizerCaptureLease(object gate) : IDisposable
        {
            public void Dispose() => Monitor.Exit(gate);
        }

        private void ApplyPendingVisualizerReset()
        {
            if (Interlocked.Exchange(ref _vizResetPending, 0) == 0) return;
            Array.Clear(_vizBuffer, 0, _vizBuffer.Length);
            _vizWritePos = 0;
        }

        private void CaptureVisualizerSamples(byte[] buffer, int offset, int count, WaveFormat format)
        {
            using var capture = TryEnterVisualizerCapture();
            if (!capture.HasValue) return;
            ApplyPendingVisualizerReset();
            _vizCapturedUserVolume = _userVolume;
            int bytesPerSample = format.BitsPerSample / 8;
            bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat && bytesPerSample == sizeof(float);
            if (!isFloat && (format.Encoding != WaveFormatEncoding.Pcm || bytesPerSample != sizeof(short))) return;

            int sampleCount = count / bytesPerSample;
            if (sampleCount == 0) return;
            int capacity = _vizBuffer.Length;
            int position = _vizWritePos;
            if (sampleCount > capacity)
            {
                int skipped = sampleCount - capacity;
                offset += skipped * bytesPerSample;
                position = (position + skipped) % capacity;
                sampleCount = capacity;
            }
            int first = Math.Min(sampleCount, capacity - position);
            int wrapped = sampleCount - first;
            if (isFloat)
            {
                Buffer.BlockCopy(buffer, offset, _vizBuffer, position * sizeof(float), first * sizeof(float));
                if (wrapped > 0)
                    Buffer.BlockCopy(buffer, offset + first * sizeof(float), _vizBuffer, 0, wrapped * sizeof(float));
            }
            else
            {
                var samples = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(offset, sampleCount * sizeof(short)));
                CopyPcm16(samples[..first], _vizBuffer.AsSpan(position, first));
                if (wrapped > 0)
                    CopyPcm16(samples[first..], _vizBuffer.AsSpan(0, wrapped));
            }
            _vizWritePos = (position + sampleCount) % capacity;
        }

        private static void CopyPcm16(ReadOnlySpan<short> samples, Span<float> destination)
        {
            for (int i = 0; i < samples.Length; i++) destination[i] = samples[i] / 32768f;
        }

        private class CaptureWaveProvider : IWaveProvider
        {
            private PlaybackStartupTrace.Request? _startup = PlaybackStartupTrace.Current.Value;
            private readonly IWaveProvider _source;
            private readonly AudioPlayer _player;
            private readonly object _readLock = new();
            private long _bytesRead;

            /// <summary>The audio ran out (or could not be decoded further), as opposed to the device stopping.</summary>
            public bool SourceEnded { get; private set; }
            public Exception? SourceFailure { get; private set; }
            public double SecondsRead => (double)_bytesRead / WaveFormat.AverageBytesPerSecond;

            public CaptureWaveProvider(IWaveProvider source, AudioPlayer player)
            {
                _source = source;
                _player = player;
                lock (player._readerLock)
                {
                    System.Threading.Volatile.Write(ref player._decoderReadLock, _readLock);
                    System.Threading.Volatile.Write(ref player._capture, this);
                    // What a seek in the previous track left over would silence this track's opening.
                    player._seekMuteBuffers = 0;
                    player._seekFadeSamplesRemaining = 0;
                }
                player.VisualizerSampleRate = source.WaveFormat.SampleRate;
                player.VisualizerChannels = source.WaveFormat.Channels;
            }

            public WaveFormat WaveFormat => _source.WaveFormat;
            /// <summary>The equalizer in this pipeline; its boost raises the ceiling.</summary>
            public Equalizer? Equalizer { get; init; }

            public int Read(byte[] buffer, int offset, int count)
            {
                // Decoder serialization is separate from reader-lifetime locking. A slow source
                // must not hold the lock used by Stop and by non-blocking position snapshots.
                // Keep post-read mute/fade handling in the same transaction as the decode so an
                // older buffer cannot consume a newer seek's fade envelope.
                lock (_readLock) return ReadLocked(buffer, offset, count);
            }

            private int ReadLocked(byte[] buffer, int offset, int count)
            {
                // ── AUDIO SAFETY SYSTEM ──
                // Prevents ear-damaging blasts when seeking by detecting corrupted
                // decode buffers (seek changed reader position mid-Read) and forcing
                // silence until the decoder stabilizes.
                //
                // The bug: Seek() on UI thread changes the reader position while the
                // audio thread is inside _source.Read(). The decoder returns garbage —
                // half old position, half new, producing valid [-1,1] floats that
                // sound like deafening white static. Clamps can't catch this because
                // the samples are individually valid; only the PATTERN is noise.
                //
                // Fix: generation counter detects ANY seek during Read(). If it fires,
                // the entire buffer is zeroed. Mute period keeps silence while the
                // decoder stabilizes post-seek. Fade-in smooths re-entry.

                // Snapshot generation BEFORE reading from the pipeline
                int genBefore = System.Threading.Volatile.Read(ref _player._seekGeneration);

                // Serialize against Seek() so the underlying reader's state can't be
                // mutated mid-decode. Prevents process crashes when seeking under load.
                int read;
                try { read = _source.Read(buffer, offset, count); }
                catch (Exception ex)
                {
                    // End the stream instead of failing the device: buffered sound plays out, and
                    // OnPlaybackStopped can tell a damaged file from a lost audio device.
                    SourceFailure = ex;
                    read = 0;
                }
                _player.UpdatePositionSnapshots(_readLock);
                SourceEnded = read <= 0;
                if (read <= 0) return 0;
                SourceFailure = null;
                _bytesRead += read;
                if (_startup != null)
                    System.Threading.Interlocked.Exchange(ref _startup, null)?.Mark("first-pcm");

                // Seeks and fades belong to the current track. The outgoing side of a crossfade is
                // read here too and must neither use them up nor go silent because of them.
                bool current = ReferenceEquals(System.Threading.Volatile.Read(ref _player._capture), this);

                // CHECK 1: Did a seek happen DURING _source.Read()?
                // If so, the buffer is corrupted — zero it entirely.
                int genAfter = System.Threading.Volatile.Read(ref _player._seekGeneration);
                if (current && genAfter != genBefore)
                {
                    Array.Clear(buffer, offset, read);
                    _player.CaptureVisualizerSamples(buffer, offset, read, _source.WaveFormat);
                    return read;
                }

                // CHECK 2: Post-seek mute period — decoder needs several buffer
                // fills to produce clean output after a position change.
                int muteLeft = System.Threading.Volatile.Read(ref _player._seekMuteBuffers);
                if (current && muteLeft > 0)
                {
                    Array.Clear(buffer, offset, read);
                    System.Threading.Interlocked.Decrement(ref _player._seekMuteBuffers);
                    _player.CaptureVisualizerSamples(buffer, offset, read, _source.WaveFormat);
                    return read;
                }

                // CHECK 3: Per-sample hard limiter + post-mute fade-in (always active)
                if (_source.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat
                    && _source.WaveFormat.BitsPerSample == 32)
                {
                    int sampleCount = read / 4;
                    // The volume was applied long before this point, so a fault in between could still
                    // play at full scale. Tied to the volume, it cannot: silence stays silence.
                    float ceiling = Math.Min(1f, System.Threading.Volatile.Read(ref _player._userVolume)
                        * VolumeHeadroom * (Equalizer?.MaxBoost ?? 1f));
                    if (current && System.Threading.Interlocked.Exchange(ref _player._startFadePending, 0) == 1)
                    {
                        var format = _source.WaveFormat;
                        _player._seekFadeTotalSamples = Math.Max(1, format.SampleRate * format.Channels / 1000 * StartFadeMs);
                        _player._seekFadeSamplesRemaining = _player._seekFadeTotalSamples;
                    }
                    int fadeRemaining = current ? _player._seekFadeSamplesRemaining : 0;
                    int fadeTotal = _player._seekFadeTotalSamples;

                    for (int i = 0; i < sampleCount; i++)
                    {
                        int pos = offset + i * 4;
                        float sample = BitConverter.ToSingle(buffer, pos);

                        // Kill NaN / Infinity
                        if (float.IsNaN(sample) || float.IsInfinity(sample))
                            sample = 0f;

                        if (sample > ceiling) sample = ceiling;
                        else if (sample < -ceiling) sample = -ceiling;

                        // Post-mute fade-in ramp
                        if (fadeRemaining > 0)
                        {
                            float gain = 1f - (float)fadeRemaining / fadeTotal;
                            sample *= gain * gain; // quadratic curve
                            fadeRemaining--;
                        }

                        BitConverter.TryWriteBytes(buffer.AsSpan(pos, 4), sample);
                    }

                    if (current) _player._seekFadeSamplesRemaining = fadeRemaining;

                    // FINAL CHECK: if a seek happened during the limiter loop, nuke it
                    if (current && System.Threading.Volatile.Read(ref _player._seekGeneration) != genAfter)
                    {
                        Array.Clear(buffer, offset, read);
                    }
                }

                _player.CaptureVisualizerSamples(buffer, offset, read, _source.WaveFormat);
                return read;
            }
        }

        /// <summary>
        /// How far above the chosen volume playback may go: 6 dB, enough for the overshoot of lossy
        /// decoders and for recordings mastered above full scale.
        /// </summary>
        private const float VolumeHeadroom = 2f;

        /// <summary>
        /// Keeps broken samples out of the resampler, equalizer and crossfeed. Their filters remember
        /// what they were fed: one NaN would silence the rest of the track.
        /// </summary>
        private sealed class SafeSampleProvider(ISampleProvider source, AudioPlayer player) : ISampleProvider
        {
            public WaveFormat WaveFormat => source.WaveFormat;

            public int Read(float[] buffer, int offset, int count)
            {
                int read = source.Read(buffer, offset, count);
                float limit = System.Threading.Volatile.Read(ref player._userVolume) * VolumeHeadroom;
                for (int i = offset; i < offset + read; i++)
                {
                    float sample = buffer[i];
                    if (!float.IsFinite(sample)) buffer[i] = 0f;
                    else if (sample > limit) buffer[i] = limit;
                    else if (sample < -limit) buffer[i] = -limit;
                }
                return read;
            }
        }

        // Gapless inner classes + methods - see AudioPlayer.Gapless.cs

        /// <summary>
        /// Crossfade duration in seconds (1-30). Default is 5.
        /// </summary>
        public int CrossfadeDurationSeconds
        {
            get => _crossfadeDurationMs / 1000;
            set => _crossfadeDurationMs = Math.Clamp(value, 1, 30) * 1000;
        }

        /// <summary>
        /// Raised when playback finishes naturally (reached end of track).
        /// Not raised on manual Stop().
        /// </summary>
        public event EventHandler? TrackFinished;
        public event EventHandler? PlaybackStarted;
        public event EventHandler? PlaybackStopped;
        public event EventHandler<StoppedEventArgs>? PlaybackFailed;

        /// <summary>The exception <see cref="PlaybackFailed"/> carries when the file, not the audio device, was the problem.</summary>
        internal sealed class DamagedFileException(string path, Exception? inner)
            : IOException($"{Path.GetFileName(path)} is damaged and stopped early.", inner);

        internal static string FailureMessage(Exception? failure) => failure is DamagedFileException
            ? failure.Message : "Audio output stopped. Check the audio device and press Play to retry.";

        private CaptureWaveProvider? _capture;
        // A file that breaks before this much sound must not advance: a queue of such files would race through itself.
        private const double MinimumSecondsBeforeAdvancing = 1;

        public bool IsPlaying => _waveOut?.PlaybackState == PlaybackState.Playing;
        public bool IsPaused => _waveOut?.PlaybackState == PlaybackState.Paused;
        public bool IsStopped => _waveOut == null || _waveOut.PlaybackState == PlaybackState.Stopped;

        public TimeSpan CurrentPosition
        {
            get
            {
                RefreshPositionSnapshotsWithoutWaiting();
                return TimeSpan.FromTicks(System.Threading.Interlocked.Read(ref _currentPositionTicks));
            }
        }

        public TimeSpan TotalDuration
        {
            get
            {
                RefreshPositionSnapshotsWithoutWaiting();
                return TimeSpan.FromTicks(System.Threading.Interlocked.Read(ref _totalDurationTicks));
            }
        }

        private void RefreshPositionSnapshotsWithoutWaiting()
        {
            if (!System.Threading.Monitor.TryEnter(_readerLock)) return;
            var decoderLock = System.Threading.Volatile.Read(ref _decoderReadLock);
            bool decoderEntered = false;
            try
            {
                if (!System.Threading.Monitor.TryEnter(decoderLock)) return;
                decoderEntered = true;
                UpdatePositionSnapshots(decoderLock);
            }
            finally
            {
                if (decoderEntered) System.Threading.Monitor.Exit(decoderLock);
                System.Threading.Monitor.Exit(_readerLock);
            }
        }

        // Callers either own both reader locks or are the decoder thread whose read serialization
        // prevents a seek from mutating the reader concurrently. A previous playback generation
        // must never publish its position over the current track's snapshots.
        private void UpdatePositionSnapshots(object? generation = null)
        {
            if (generation != null && !ReferenceEquals(System.Threading.Volatile.Read(ref _decoderReadLock), generation)) return;
            try
            {
                TimeSpan position = TimeSpan.Zero, duration = TimeSpan.Zero;
                // Read once: a track change on the UI thread can clear a field between check and use.
                WaveStream? playing = _reader ?? (WaveStream?)_mfReader ?? _waveStreamReader;
                if (playing != null) { position = playing.CurrentTime; duration = playing.TotalTime; }
                System.Threading.Interlocked.Exchange(ref _currentPositionTicks, Math.Max(0, position.Ticks));
                System.Threading.Interlocked.Exchange(ref _totalDurationTicks, Math.Max(0, duration.Ticks));
            }
            // The track change may already have closed the file, and a closed AudioFileReader answers with a
            // NullReferenceException. On the audio thread that would end playback as a lost device.
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or NullReferenceException)
            {
            }
        }

        public string? CurrentFile => _currentFile;

        /// <summary>
        /// Volume from 0.0 to 1.0
        /// </summary>
        public float Volume
        {
            get => _userVolume;
            set
            {
                lock (_readerLock)
                {
                if (!float.IsFinite(value)) value = 0f;
                _userVolume = Math.Clamp(value, 0f, 1f);
                ApplyVolume();
                }
            }
        }

        /// <summary>
        /// Sets the target user volume without immediately applying it to the audio stream.
        /// Used during crossfade so the fade timer controls the actual volume ramp.
        /// </summary>
        public void SetUserVolume(float volume)
        {
            lock (_readerLock)
            {
            if (!float.IsFinite(volume)) volume = 0f;
            _userVolume = Math.Clamp(volume, 0f, 1f);
            if (_userVolume == 0f) ApplyVolume();
            }
        }

        private void ApplyVolume()
        {
            lock (_readerLock)
            {
            _startFadeTimer?.Dispose();
            _startFadeTimer = null;
            float effective = _userVolume * LevelGain;
            effective = Math.Clamp(effective, 0f, 1f);
            if (!float.IsFinite(effective)) effective = 0f;
            if (_fadeTimer != null || _crossfadeInEnvelope < 1f) effective *= _crossfadeInEnvelope;
            if (_reader != null) _reader.Volume = effective;
            if (_sampleChannel != null) _sampleChannel.Volume = effective;
            SetFadeOutVolume(_userVolume * _fadeOutGainScale * _fadeOutEnvelope);
            ApplyPreparedGaplessVolume();
            }
        }

        /// <summary>
        /// Ramps volume from 0 to the target effective volume over a short period.
        /// Prevents clicks / spikes at the very start of playback.
        /// </summary>
        private void CancelStartFadeTimer()
        {
            lock (_readerLock)
            {
                _startFadeTimer?.Dispose();
                _startFadeTimer = null;
            }
        }

        private void StartPlaybackFadeIn(int durationMs = 150)
        {
            lock (_readerLock)
            {
            float targetVol = _userVolume * LevelGain;
            targetVol = Math.Clamp(targetVol, 0f, 1f);

            // If a fade is already running, let it continue unless we're forcing a restart
            if (_startFadeTimer != null)
            {
                _startFadeTimer?.Dispose();
                _startFadeTimer = null;
            }

            // Start from silence
            if (_reader != null) _reader.Volume = 0f;
            if (_sampleChannel != null) _sampleChannel.Volume = 0f;

            int steps = Math.Max(1, durationMs / FadeStepMs);
            int currentStep = 0;
            System.Threading.Timer? self = null;
            self = new System.Threading.Timer(_ =>
            {
                lock (_readerLock)
                {
                // Timer.Dispose() does NOT wait for an in-flight callback, so a tick belonging to
                // a previous track can land after Stop()/Play() has rebuilt the pipeline and armed
                // a new fade. Without this guard that stale tick writes a partial volume to the NEW
                // reader and then disposes the NEW timer, leaving the track silent forever.
                if (!ReferenceEquals(System.Threading.Volatile.Read(ref _startFadeTimer), self)) return;

                currentStep++;
                float progress = Math.Min(1f, (float)currentStep / steps);
                float vol = targetVol * progress;
                if (_reader != null) _reader.Volume = vol;
                if (_sampleChannel != null) _sampleChannel.Volume = vol;
                if (currentStep >= steps)
                {
                    _startFadeTimer?.Dispose();
                    _startFadeTimer = null;
                    ApplyVolume(); // ensure exact final volume
                }
                }
            }, null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
            // Publish the field before arming, so the first tick can never beat the assignment
            // and see a stale (or null) _startFadeTimer through the guard above.
            _startFadeTimer = self;
            self.Change(FadeStepMs, FadeStepMs);
            }
        }

        /// <summary>
        /// Enables or disables normalization on the currently playing track without restarting playback.
        /// </summary>
        public void SetNormalization(bool enabled)
        {
            // A prepared next track still carries the gain of the old setting; the player prepares it again.
            CancelPreparedGapless();
            if (enabled && _currentFile != null)
            {
                StartNormalizationScan(_currentFile, System.Threading.Volatile.Read(ref _playbackGeneration));
                return;
            }
            CancelNormalizationScan();
            ChangeNormalizationGain(1f);
        }

        private void SetNormalizationGain(float gain)
        {
            lock (_readerLock)
            {
                _normalizationRampTimer?.Dispose();
                _normalizationRampTimer = null;
                _normalizationEnvelope = 1f;
                _normalizationGain = gain;
            }
        }

        /// <summary>
        /// Changes the gain of a track that is already playing. The scan ends seconds into the track
        /// and can ask for three times the level, so a rise is spread out; a reduction applies at once.
        /// </summary>
        private void ChangeNormalizationGain(float gain)
        {
            lock (_readerLock)
            {
                float before = LevelGain;
                SetNormalizationGain(gain);
                if (before > 0f && gain > before)
                {
                    float start = _normalizationEnvelope = before / gain;
                    int currentStep = 0;
                    System.Threading.Timer? self = null;
                    self = new System.Threading.Timer(_ =>
                    {
                        lock (_readerLock)
                        {
                            // As in StartPlaybackFadeIn: a tick of an earlier track must not touch this one.
                            if (!ReferenceEquals(_normalizationRampTimer, self)) return;
                            if (_waveOut?.PlaybackState == PlaybackState.Paused) return;
                            float progress = Math.Min(1f, (float)(++currentStep * FadeStepMs) / NormalizationRampMs);
                            _normalizationEnvelope = MathF.Pow(start, 1f - progress);
                            if (progress >= 1f)
                            {
                                _normalizationRampTimer?.Dispose();
                                _normalizationRampTimer = null;
                            }
                            // Applying the volume would cut a running start fade short; it ends at this level anyway.
                            if (_startFadeTimer == null) ApplyVolume();
                        }
                    }, null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
                    _normalizationRampTimer = self;
                    self.Change(FadeStepMs, FadeStepMs);
                }
                ApplyVolume();
            }
        }

        private long CancelNormalizationScan()
        {
            var cancellation = System.Threading.Interlocked.Exchange(ref _normalizationCancellation, null);
            if (cancellation != null)
                try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
            return System.Threading.Interlocked.Increment(ref _normalizationGeneration);
        }

        private void StartNormalizationScan(string targetFile, long generation)
        {
            long normalizationGeneration = CancelNormalizationScan();
            var cancellation = new System.Threading.CancellationTokenSource();
            if (System.Threading.Interlocked.CompareExchange(ref _normalizationCancellation, cancellation, null) != null)
            {
                cancellation.Dispose();
                return;
            }
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    float gain = NormalizationGainOverride?.Invoke(targetFile, cancellation.Token)
                        ?? CalculateNormalizationGainForFile(targetFile, cancellation.Token);
                    ApplyNormalizationResult(targetFile, generation, normalizationGeneration, gain);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                finally
                {
                    System.Threading.Interlocked.CompareExchange(ref _normalizationCancellation, null, cancellation);
                    cancellation.Dispose();
                }
            });
        }

        private void ApplyNormalizationResult(string file, long generation, float gain)
            => ApplyNormalizationResult(file, generation, System.Threading.Volatile.Read(ref _normalizationGeneration), gain);

        private void ApplyNormalizationResult(string file, long generation, long normalizationGeneration, float gain)
        {
            lock (_readerLock)
            {
                if (_currentFile != file || generation != System.Threading.Volatile.Read(ref _playbackGeneration)
                    || normalizationGeneration != System.Threading.Volatile.Read(ref _normalizationGeneration)) return;
                ChangeNormalizationGain(float.IsFinite(gain) ? gain : 1f);
            }
        }

        public void Play(string filePath, bool normalize = false, IPlaybackSettings? playbackSettings = null)
        {
            PlaybackStartupTrace.Mark("player-enter");
            RefreshPlaybackSettings(playbackSettings);

            if (_currentFile == filePath && _waveOut?.PlaybackState == PlaybackState.Paused)
            {
                ResumeOutputs();
                float currentEffective = _userVolume * LevelGain;
                currentEffective = Math.Clamp(currentEffective, 0f, 1f);
                float actualVol = _reader?.Volume ?? (_sampleChannel?.Volume ?? currentEffective);
                // During a crossfade the fade itself decides the level.
                if (_fadeTimer == null && Math.Abs(actualVol - currentEffective) > 0.05f)
                    StartPlaybackFadeIn(80);
                PlaybackStarted?.Invoke(this, EventArgs.Empty);
                return;
            }

            // Adopt the pre-opened (warm) decoder if it's for this track; otherwise drop the stale
            // prediction so its file handle isn't leaked. Stop() (below) is deliberately left as the
            // immediate teardown and does NOT touch the pre-open.
            bool adoptedWarmDecoder = TryTakePreopenedDecoder(filePath, out var decoded);
            PlaybackStartupTrace.Mark("decoder-acquired", adoptedWarmDecoder ? "prepared" : "cold");
            if (!adoptedWarmDecoder)
                DisposePreparedDecoder();
            System.Diagnostics.Debug.WriteLine(
                $"[SkipPerf] decoder {(adoptedWarmDecoder ? "WARM (adopted pre-open)" : "COLD (opening now)")} — {System.IO.Path.GetFileName(filePath)}");

            PlaybackStartupTrace.Mark("player-stop-begin");
            BeginTrackReplacement();
            Stop();
            PlaybackStartupTrace.Mark("player-stop-end");

            try
            {
                _currentFile = filePath;
                SetNormalizationGain(1f);

                // Unified decoder fallback chain (cold open only when no warm decoder was ready).
                using var trueHdOpenCancellation = new System.Threading.CancellationTokenSource();
                System.Threading.Volatile.Write(ref _trueHdOpenCancellation, trueHdOpenCancellation);
                using var trueHdOpenScope = TrueHdAudio.BeginPlaybackOpen(trueHdOpenCancellation.Token);
                PlaybackStartupTrace.Mark("decoder-open-begin");
                if (!adoptedWarmDecoder && !AudioDecoderFactory.TryOpenForPlayback(filePath, out decoded, trueHdOpenCancellation.Token))
                {
                    string fileExt = System.IO.Path.GetExtension(filePath);
                    if (OptimFrog.IsOptimFrogExtension(fileExt) && !OptimFrog.IsAvailable)
                        throw new InvalidOperationException(
                            "Playing OptimFROG files needs OptimFROG installed. Set it up in Settings > Extended Formats.");
                    throw new InvalidOperationException(
                        $"This audio format ({fileExt}) is not supported for playback. " +
                        "The file may use an unsupported codec or proprietary encoding.");
                }

                if (trueHdOpenCancellation.IsCancellationRequested)
                {
                    decoded.Dispose();
                    trueHdOpenCancellation.Token.ThrowIfCancellationRequested();
                }
                _reader = decoded.Reader;
                _mfReader = decoded.MfReader;
                _waveStreamReader = decoded.WaveStreamReader;
                _sampleChannel = decoded.SampleChannel;
                _extraDisposable = decoded.ExtraDisposable;
                _extraDisposable2 = decoded.ExtraDisposable2;
                UpdatePositionSnapshots();
                PlaybackStartupTrace.Mark("decoder-open-end", (decoded.WaveStreamReader ?? (object?)decoded.MfReader ?? decoded.Reader)?.GetType().Name);

                // Apply normalization if requested — run in background so playback starts immediately
                if (normalize)
                    StartNormalizationScan(filePath, System.Threading.Volatile.Read(ref _playbackGeneration));

                ApplyVolume();
                // Full volume now; the opening is ramped per sample when the device first reads.
                CancelStartFadeTimer();
                System.Threading.Volatile.Write(ref _startFadePending, 1);

                // Insert equalizer into pipeline
                ISampleProvider sampleSource;
                if (_reader != null)
                    sampleSource = _reader;
                else
                    sampleSource = _sampleChannel!;

                // Wrap in gapless provider when gapless playback is enabled
                if (_currentPlaybackSettings.GaplessEnabled && !_currentPlaybackSettings.CrossfadeEnabled)
                {
                    _gaplessProvider = new GaplessSampleProvider(sampleSource);
                    _gaplessProvider.TrackSwitched += OnGaplessTrackSwitched;
                    sampleSource = _gaplessProvider;
                }
                else
                {
                    _gaplessProvider = null;
                }

                // Build processing chain and try to init WaveOut.
                // Use larger buffers for fallback readers (MediaFoundation, etc.)
                // to prevent stuttering from slower decode paths.
                bool useLargeBuffers = NeedsLargeBuffers;
                // Try native rate first, fall back to resample on failure.
                if (!TryInitPlaybackPipeline(sampleSource, false, 48000, useLargeBuffers))
                {
                    if (!TryInitPlaybackPipeline(sampleSource, true, 48000, useLargeBuffers))
                    {
                        if (!TryInitPlaybackPipeline(sampleSource, true, 44100, useLargeBuffers))
                        {
                            throw new InvalidOperationException(
                                "Unable to play this file. Your audio device may not support the required format.");
                        }
                    }
                }

                PlaybackStarted?.Invoke(this, EventArgs.Empty);
            }
            catch
            {
                Stop();
                throw;
            }
        }

        private bool NeedsLargeBuffers => _mfReader != null || _waveStreamReader != null;

        /// <summary>
        /// Builds the EQ → Spatial → WaveOut pipeline and attempts to init + play.
        /// Returns true on success. If resample is requested, inserts a resampler before the EQ.
        /// On failure, disposes the WaveOutEvent so the caller can retry.
        /// </summary>
        private bool TryInitPlaybackPipeline(ISampleProvider source, bool resample, int targetRate = 48000, bool useLargeBuffers = false)
        {
            System.Threading.Volatile.Write(ref _stoppingPlayback, 0);
            PlaybackStartupTrace.Mark("pipeline-begin", resample ? targetRate.ToString(System.Globalization.CultureInfo.InvariantCulture) : "native");
            try
            {
                ISampleProvider sampleSource = new SafeSampleProvider(source, this);

#if CROSS_PLATFORM
                // OpenAL output is mono/stereo. Preserve multichannel playback with the same
                // headroom-safe downmix used for other decoders rather than rejecting the file.
                if (sampleSource.WaveFormat.Channels > 2)
                    sampleSource = new StereoDownmixSampleProvider(sampleSource);
#endif

                if (resample && sampleSource.WaveFormat.SampleRate != targetRate)
                {
                    sampleSource = new WdlResamplingSampleProvider(sampleSource, targetRate);
                }

                _equalizer = new Equalizer(sampleSource);
                _equalizer.Enabled = _currentPlaybackSettings.EqualizerEnabled;
                for (int i = 0; i < 10; i++)
                    _equalizer.UpdateBand(i, GetEqualizerGain(i));

                _spatialAudio = new SpatialAudioProcessor(_equalizer);
                _spatialAudio.Enabled = _currentPlaybackSettings.SpatialAudioEnabled;
                _spatialAudio.Strength = _currentPlaybackSettings.SpatialAudioStrength;

                IWaveProvider finalSource = new SampleToWaveProvider(_spatialAudio);

                int sampleRate = _spatialAudio.WaveFormat.SampleRate;
                int baseLatency = sampleRate > 48000 ? 300 : 200;
                int baseBuffers = sampleRate > 48000 ? 4 : 3;
                if (TryStartOutputSession(new CaptureWaveProvider(finalSource, this) { Equalizer = _equalizer },
                    useLargeBuffers ? Math.Max(baseLatency, 300) : baseLatency,
                    useLargeBuffers ? Math.Max(baseBuffers, 4) : baseBuffers)) return true;
#if CROSS_PLATFORM
                // NAudio has no output device for Linux/macOS — WaveOutEvent P/Invokes winmm.dll
                // and throws on construction. The factory still returns a WaveOutEvent when this
                // build runs on Windows, so only the non-Windows case changes.
                _waveOut = AudioOutputFactory.Create(
                    useLargeBuffers ? Math.Max(baseLatency, 300) : baseLatency,
                    useLargeBuffers ? Math.Max(baseBuffers, 4) : baseBuffers);
#else
                _waveOut = OutputOverride?.Invoke() ?? new WaveOutEvent
                {
                    DesiredLatency = useLargeBuffers ? Math.Max(baseLatency, 300) : baseLatency,
                    NumberOfBuffers = useLargeBuffers ? Math.Max(baseBuffers, 4) : baseBuffers
                };
#endif
                _waveOut.PlaybackStopped += OnPlaybackStopped;
                PlaybackStartupTrace.Mark("device-init-begin");
                _waveOut.Init(new CaptureWaveProvider(finalSource, this) { Equalizer = _equalizer });
                PlaybackStartupTrace.Mark("device-init-end");
                _waveOut.Play();
                PlaybackStartupTrace.Mark("device-play-returned");
                return true;
            }
            catch
            {
                if (_waveOut != null)
                {
                    _waveOut.PlaybackStopped -= OnPlaybackStopped;
                    try { _waveOut.Stop(); } catch { }
                    _waveOut.Dispose();
                    _waveOut = null;
                }
                return false;
            }
        }

        // Crossfade - see AudioPlayer.Crossfade.cs
        /// <summary>
        /// Calculates normalization gain for a specific file path.
        /// Returns the gain value without modifying instance state.
        /// </summary>
        private float CalculateNormalizationGainForFile(string filePath, System.Threading.CancellationToken cancellation = default)
        {
            const float targetPeak = 0.891f;
            float maxSample = 0f;

            if (!AudioDecoderFactory.TryOpenForPlayback(filePath, out var decoded, cancellation))
                return 1f;

            // The scan MUST run under try/finally: this app is pointed at corrupt and truncated
            // files by design, and a throw from Read() used to leave the decoder undisposed. The
            // file then stayed locked, which broke the app's own rename/move/delete on exactly the
            // files a user most wants to act on.
            try
            {
                ISampleProvider? scanner = decoded.Source;
                if (scanner == null) return 1f;

                // The whole track, not just its opening: a quiet intro measured alone earned up to
                // 3x gain, and the loud part that followed then played far above the chosen volume.
                // The scan runs in the background and is cancelled when the track changes.
                float[] buf = new float[8192];
                int read;
                while ((read = scanner.Read(buf, 0, buf.Length)) > 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                    for (int i = 0; i < read; i++)
                    {
                        float abs = Math.Abs(buf[i]);
                        if (abs > maxSample && float.IsFinite(abs)) maxSample = abs;
                    }
                }

                if (maxSample > 0.001f)
                    return Math.Min(targetPeak / maxSample, 3f);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
#if CROSS_PLATFORM
                if (AudioAuditorSettings.CrashLoggingEnabled) LocalCrashLogger.Write(ex);
#else
                if (ThemeManager.CrashLoggingEnabled) LocalCrashLogger.Write(ex);
#endif
            }
            finally
            {
                decoded.Dispose();
            }
            return 1f;
        }

        public void Pause()
        {
            if (_waveOut?.PlaybackState == PlaybackState.Playing)
            {
                // The new track first: the crossfade timer stands still while it is paused.
                _waveOut.Pause();
                var outgoing = _fadeOutDevice;
                try { if (outgoing?.PlaybackState == PlaybackState.Playing) outgoing.Pause(); }
                catch (Exception ex) when (ex is ObjectDisposedException or NAudio.MmException) { } // the fade ended meanwhile
            }
        }

        private void ResumeOutputs()
        {
            var outgoing = _fadeOutDevice;
            try { if (outgoing?.PlaybackState == PlaybackState.Paused) outgoing.Play(); }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or NAudio.MmException) { }
            _waveOut?.Play();
        }

        public void Resume()
        {
            if (_waveOut?.PlaybackState == PlaybackState.Paused)
            {
                ResumeOutputs();
                PlaybackStarted?.Invoke(this, EventArgs.Empty);
            }
        }

        public void Stop()
        {
            System.Threading.Interlocked.Increment(ref _playbackGeneration);
            CancelNormalizationScan();
            System.Threading.Volatile.Write(ref _stoppingPlayback, 1);
            if (_outputSession != null) _outputSession.SuppressEvents = true;
            (_waveStreamReader as ProgressivePlaybackStream)?.Cancel();
            (_fadeOutWaveStreamReader as ProgressivePlaybackStream)?.Cancel();
            (_gaplessNext?.WaveStreamReader as ProgressivePlaybackStream)?.Cancel();
            (_waveStreamReader as CueTrackStream)?.Cancel();
            (_fadeOutWaveStreamReader as CueTrackStream)?.Cancel();
            (_gaplessNext?.WaveStreamReader as CueTrackStream)?.Cancel();
            StopOutputSession();
            var trueHdOpening = System.Threading.Interlocked.Exchange(ref _trueHdOpenCancellation, null);
            try { trueHdOpening?.Cancel(); } catch (ObjectDisposedException) { }
            CleanupFadeOut();

            // Clean up gapless resources
            lock (_readerLock)
            {
            lock (_gaplessResourceLock)
            {
                try { _gaplessOpening?.Cancel(); } catch (ObjectDisposedException) { }
                _gaplessNext?.Dispose();
                _gaplessNext = null;
                if (_gaplessProvider != null)
                {
                    _gaplessProvider.TrackSwitched -= OnGaplessTrackSwitched;
                    _gaplessProvider = null;
                }
            }
            }

            lock (_readerLock)
            {
                _startFadeTimer?.Dispose();
                _startFadeTimer = null;
                _crossfadeInEnvelope = 1f;
            }

#if CROSS_PLATFORM
            var openAlOutput = _waveOut as OpenAlWavePlayer;
#endif
            if (_waveOut != null)
            {
                _waveOut.PlaybackStopped -= OnPlaybackStopped;
                try { _waveOut.Stop(); } catch { }
                _waveOut.Dispose();
                _waveOut = null;
            }

            _sampleChannel = null;

            // Serialize reader disposal against Seek() to prevent AV if Seek()
            // is currently reading CurrentTime on another thread.
#if CROSS_PLATFORM
            AudioFileReader? oldReader;
            MediaFoundationReader? oldMfReader;
            IDisposable? oldExtra, oldExtra2;
            lock (_readerLock)
            {
                oldReader = _reader;
                oldMfReader = _mfReader;
                oldExtra = _extraDisposable;
                oldExtra2 = _extraDisposable2;
                _reader = null;
                _mfReader = null;
                _extraDisposable = null;
                _extraDisposable2 = null;
                _waveStreamReader = null;
            }
            if (openAlOutput?.IsFeedThreadAlive == true)
            {
                // The native player has already detached its output. Keep the decoder resources
                // alive until its blocked Read returns, then dispose the captured old generation.
                openAlOutput.ContinueAfterFeed(() => DisposeStoppedReaders(oldReader, oldMfReader, oldExtra, oldExtra2));
            }
            else
            {
                DisposeStoppedReaders(oldReader, oldMfReader, oldExtra, oldExtra2);
            }
#else
            lock (_readerLock)
            {
                if (_reader != null)
                {
                    _reader.Dispose();
                    _reader = null;
                }

                if (_mfReader != null)
                {
                    _mfReader.Dispose();
                    _mfReader = null;
                }

                if (_extraDisposable2 != null)
                {
                    try { _extraDisposable2.Dispose(); } catch { }
                    _extraDisposable2 = null;
                }

                if (_extraDisposable != null)
                {
                    try { _extraDisposable.Dispose(); } catch { }
                    _extraDisposable = null;
                }

                _waveStreamReader = null;
            }
#endif
            System.Threading.Interlocked.Exchange(ref _currentPositionTicks, 0);
            System.Threading.Interlocked.Exchange(ref _totalDurationTicks, 0);
            // Drop pipeline references so a subsequent failed Play() can't observe a half-built chain
            _equalizer = null;
            _spatialAudio = null;
            _currentFile = null;
            SetNormalizationGain(1f);
            PlaybackStopped?.Invoke(this, EventArgs.Empty);
        }

#if CROSS_PLATFORM
        private static void DisposeStoppedReaders(AudioFileReader? reader, MediaFoundationReader? mfReader,
            IDisposable? extra, IDisposable? extra2)
        {
            reader?.Dispose();
            mfReader?.Dispose();
            try { extra2?.Dispose(); } catch { }
            try { extra?.Dispose(); } catch { }
        }
#endif

        public void Seek(double positionSeconds)
        {
            if (!double.IsFinite(positionSeconds)) return;
            // Wake a progressive Read before waiting for its reader lock.
            (_waveStreamReader as ProgressivePlaybackStream)?.PrepareSeek();
            (_waveStreamReader as CueTrackStream)?.PrepareSeek();
            var decoderLock = System.Threading.Volatile.Read(ref _decoderReadLock);
            lock (_readerLock)
            lock (decoderLock)
                SeekLocked(positionSeconds, decoderLock);
        }

        private void SeekLocked(double positionSeconds, object decoderLock)
        {
            if (!double.IsFinite(positionSeconds)
                || !ReferenceEquals(System.Threading.Volatile.Read(ref _decoderReadLock), decoderLock)) return;
            // Never write _waveOut.Volume here. On Windows that is this app's slider in the volume mixer:
            // muting it and writing the old value back undid a level the user chose in between.
            try
            {
                (_waveStreamReader as ProgressivePlaybackStream)?.PrepareSeek();
                (_waveStreamReader as CueTrackStream)?.PrepareSeek();

                // Increment generation counter so the audio thread knows the current
                // buffer (if one is being filled right now) is tainted
                System.Threading.Interlocked.Increment(ref _seekGeneration);

                // Hard-mute for 3 buffer fills while decoder stabilizes
                System.Threading.Interlocked.Exchange(ref _seekMuteBuffers, 3);

                // Reset DSP processor state
                _equalizer?.ResetFilterState();
                _spatialAudio?.ResetBuffers();

                // Arm post-mute fade-in
                System.Threading.Volatile.Write(ref _startFadePending, 0);
                _seekFadeTotalSamples = SeekFadeSamples;
                _seekFadeSamplesRemaining = _seekFadeTotalSamples;

                // Serialize the actual reader-position write against the audio thread's
                // Read() so we don't crash inside NAudio when seeking under heavy load.
                lock (_readerLock)
                lock (decoderLock)
                {
                    if (_reader != null)
                    {
                        var target = TimeSpan.FromSeconds(Math.Clamp(positionSeconds, 0, Math.Max(0, _reader.TotalTime.TotalSeconds)));
                        _reader.CurrentTime = target;
                    }
                    else if (_mfReader != null)
                    {
                        var target = TimeSpan.FromSeconds(Math.Clamp(positionSeconds, 0, Math.Max(0, _mfReader.TotalTime.TotalSeconds)));
                        _mfReader.CurrentTime = target;
                    }
                    else if (_waveStreamReader != null)
                    {
                        var target = TimeSpan.FromSeconds(Math.Clamp(positionSeconds, 0, Math.Max(0, _waveStreamReader.TotalTime.TotalSeconds)));
                        _waveStreamReader.CurrentTime = target;
                    }
                    UpdatePositionSnapshots(decoderLock);
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or IOException
                or NAudio.MmException or COMException)
            {
                System.Diagnostics.Debug.WriteLine($"AudioPlayer.Seek failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        public void SeekRelative(double offsetSeconds)
        {
            double curPos = CurrentPosition.TotalSeconds;
            Seek(curPos + offsetSeconds);
        }

        private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
        {
            if (System.Threading.Volatile.Read(ref _stoppingPlayback) != 0 || !ReferenceEquals(sender, _waveOut)) return;
            // Device loss near EOF is a failure, never a reason to advance the queue.
            if (e.Exception != null)
            {
                if (ReferenceEquals(sender, _waveOut))
                {
                    PlaybackStopped?.Invoke(this, EventArgs.Empty);
                    PlaybackFailed?.Invoke(this, e);
                }
                return;
            }
            // Determine if playback reached the end naturally
            var pos = CurrentPosition;
            var dur = TotalDuration;
            bool reachedEnd = dur.TotalSeconds > 0 && pos >= dur - TimeSpan.FromMilliseconds(200);
            Exception? failure = null;
            if (_capture is { SourceEnded: true } capture)
            {
                // The stored length is only a claim. When the audio itself ran out, the track is over.
                bool advance = reachedEnd || capture.SecondsRead >= MinimumSecondsBeforeAdvancing;
                if (capture.SourceFailure != null || !advance)
                    failure = new DamagedFileException(_currentFile ?? "", capture.SourceFailure);
                reachedEnd = advance;
            }

            PlaybackStopped?.Invoke(this, EventArgs.Empty);
            if (failure != null) PlaybackFailed?.Invoke(this, new StoppedEventArgs(failure));

            if (reachedEnd && ReferenceEquals(sender, _waveOut) && System.Threading.Volatile.Read(ref _stoppingPlayback) == 0)
                TrackFinished?.Invoke(this, EventArgs.Empty);
        }


        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            DisposePreparedDecoder();
        }
    }
}
