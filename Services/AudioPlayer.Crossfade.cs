using System;
using System.IO;
using AudioQualityChecker.Abstractions;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NAudio.Vorbis;

namespace AudioQualityChecker.Services
{
    public partial class AudioPlayer
    {        /// <summary>
        /// Start playing with crossfade from the current track.
        /// </summary>
        public void PlayWithCrossfade(string filePath, bool normalize = false, IPlaybackSettings? playbackSettings = null)
        {
            RefreshPlaybackSettings(playbackSettings);

            if (_waveOut == null || _waveOut.PlaybackState != PlaybackState.Playing)
            {
                // Nothing playing, just play normally
                Play(filePath, normalize, playbackSettings);
                return;
            }
            long generation = System.Threading.Interlocked.Increment(ref _playbackGeneration);
            CancelNormalizationScan();

            // Adopt the pre-opened (warm) decoder if it's for this track, exactly as Play() does.
            // Without this the crossfade path re-opened the decoder from cold on the UI thread —
            // and for FLAC that means a FULL file decode (see AudioDecoderFactory step 3b), so every
            // crossfaded transition froze the window. The adopt happens BEFORE the fade-out handoff
            // below so a prediction miss drops the stale prepare instead of leaking its handle.
            bool adoptedWarmDecoder = TryTakePreopenedDecoder(filePath, out var decoded);
            if (!adoptedWarmDecoder)
                DisposePreparedDecoder();

            // Clean up any gapless preparation before crossfade takes over
            lock (_readerLock)
            lock (_gaplessResourceLock)
            {
                // The prepared track may be sounding already, with only the UI not told yet. Then it is
                // the one to fade out, and closing it here would cut it off.
                if (_gaplessNext is { } next && _gaplessProvider?.IsCurrent(next.Source) == true) AdoptGaplessTrack(next);
                _gaplessNext?.Dispose();
                _gaplessNext = null;
                if (_gaplessProvider != null)
                {
                    _gaplessProvider.TrackSwitched -= OnGaplessTrackSwitched;
                    _gaplessProvider = null;
                }
            }

            // Move current playback to fade-out — unhook events FIRST
            CleanupFadeOut();
            lock (_readerLock)
            {
            _startFadeTimer?.Dispose();
            _startFadeTimer = null;
            float outgoingVolume = _reader?.Volume ?? _sampleChannel?.Volume ?? 0f;
            // Never above the track's own gain: with a volume lowered a moment ago, the reader's level over
            // the new volume would keep this track at the old loudness.
            _fadeOutGainScale = _userVolume > 0f ? Math.Min(outgoingVolume / _userVolume, LevelGain) : Math.Clamp(LevelGain, 0f, 1f);
            _fadeOutEnvelope = 1f;
            _crossfadeInEnvelope = 0f;
            ReleaseOutputSessionForCrossfade();
            _waveOut.PlaybackStopped -= OnPlaybackStopped;  // detach before moving
            _fadeOutDevice = _waveOut;
            _fadeOutReader = _reader;
            _fadeOutMfReader = _mfReader;
            _fadeOutWaveStreamReader = _waveStreamReader;
            _fadeOutSampleChannel = _sampleChannel;
            _fadeOutExtraDisposable = _extraDisposable;
            _fadeOutExtraDisposable2 = _extraDisposable2;

            _waveOut = null;
            _reader = null;
            _mfReader = null;
            _sampleChannel = null;
            _waveStreamReader = null;
            _extraDisposable = null;
            _extraDisposable2 = null;
            _currentFile = null;
            }

            // Start the new track
            try
            {
                using var openCancellation = new System.Threading.CancellationTokenSource();
                System.Threading.Volatile.Write(ref _trueHdOpenCancellation, openCancellation);
                _currentFile = filePath;
                SetNormalizationGain(1f);

                // Cold open only when no warm decoder was ready.
                if (!adoptedWarmDecoder && !AudioDecoderFactory.TryOpenForPlayback(filePath, out decoded, openCancellation.Token))
                {
                    // The outgoing track was already detached above. A failed cold open must run the
                    // same cleanup as any other failed start instead of leaving it playing eventless.
                    Stop();
                    return;
                }

                if (openCancellation.IsCancellationRequested) { decoded.Dispose(); openCancellation.Token.ThrowIfCancellationRequested(); }

                _reader = decoded.Reader;
                _mfReader = decoded.MfReader;
                _waveStreamReader = decoded.WaveStreamReader;
                _sampleChannel = decoded.SampleChannel;
                _extraDisposable = decoded.ExtraDisposable;
                _extraDisposable2 = decoded.ExtraDisposable2;
                UpdatePositionSnapshots();

                // Mute for crossfade fade-in
                if (_sampleChannel != null)
                    _sampleChannel.Volume = 0f;
                if (_reader != null)
                    _reader.Volume = 0f;

                if (normalize)
                    StartNormalizationScan(filePath, generation);

                // Insert equalizer into crossfade pipeline
                ISampleProvider sampleSource;
                if (_reader != null)
                    sampleSource = _reader;
                else
                    sampleSource = _sampleChannel!;

                // Try native rate first, fall back to resample on failure
                bool useLargeBuffers = NeedsLargeBuffers;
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
                // If new track fails, stop everything
                Stop();
                CleanupFadeOut();
                throw;
            }

            StartCrossfadeTimer(generation);
        }

        private void StartCrossfadeTimer(long generation)
        {
            int steps = _crossfadeDurationMs / FadeStepMs;
            int currentStep = 0;
            var curve = CrossfadeCurve;
            var outgoingDevice = _fadeOutDevice;

            System.Threading.Timer? self = null;
            self = new System.Threading.Timer(_ =>
            {
                bool finish;
                lock (_readerLock)
                {
                // Timer.Dispose() does NOT wait for an in-flight callback, so a tick from a
                // previous crossfade can land after Stop()/CleanupFadeOut() has torn this one down
                // and a new crossfade has started. Without this guard that stale tick calls
                // CleanupFadeOut() on the NEW fade-out device, cutting the outgoing track short.
                if (!ReferenceEquals(System.Threading.Volatile.Read(ref _fadeTimer), self)) return;

                // Paused: both tracks stand still, so the fade does too.
                if (_waveOut?.PlaybackState == PlaybackState.Paused) return;

                currentStep++;
                float t = Math.Min(1f, (float)currentStep / steps);

                float outMult = CrossfadeCurveFadeOut(t, curve);
                float inMult  = CrossfadeCurveFadeIn(t, curve);
                _fadeOutEnvelope = outMult;
                _crossfadeInEnvelope = inMult;
                SetFadeOutVolume(_userVolume * _fadeOutGainScale * outMult);

                float targetVol = _userVolume * LevelGain;
                float fadeInVol = Math.Clamp(targetVol * inMult, 0f, 1f);
                if (_reader != null) _reader.Volume = fadeInVol;
                if (_sampleChannel != null) _sampleChannel.Volume = fadeInVol;

                finish = currentStep >= steps;
                }
                if (finish && CleanupFadeOut(outgoingDevice, self)) CompleteCrossfade(generation);
            }, null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
            // Publish the field before arming, so the first tick can never beat the assignment
            // and see a stale (or null) _fadeTimer through the guard above.
            lock (_readerLock)
            {
                _fadeTimer = self;
                self.Change(FadeStepMs, FadeStepMs);
            }
        }

        private float GetFadeOutVolume()
        {
            if (_fadeOutReader != null) return _fadeOutReader.Volume;
            if (_fadeOutSampleChannel != null) return _fadeOutSampleChannel.Volume;
            return 0f;
        }

        private void CompleteCrossfade(long generation)
        {
            lock (_readerLock)
            {
                if (generation == System.Threading.Volatile.Read(ref _playbackGeneration) && _fadeTimer == null) ApplyVolume();
            }
        }

        private void SetFadeOutVolume(float vol)
        {
            if (!float.IsFinite(vol)) vol = 0f;
            vol = Math.Clamp(vol, 0f, 1f);
            if (_fadeOutReader != null) _fadeOutReader.Volume = vol;
            if (_fadeOutSampleChannel != null) _fadeOutSampleChannel.Volume = vol;
        }

        private bool CleanupFadeOut(IWavePlayer? expectedDevice = null, System.Threading.Timer? expectedTimer = null)
        {
            // A progressive Read may hold the reader lock while waiting for decoded PCM.
            var cancellingStream = System.Threading.Volatile.Read(ref _fadeOutWaveStreamReader) as ProgressivePlaybackStream;
            if (expectedTimer == null || ReferenceEquals(System.Threading.Volatile.Read(ref _fadeTimer), expectedTimer)) cancellingStream?.Cancel();
            var cancellingTrack = System.Threading.Volatile.Read(ref _fadeOutWaveStreamReader) as CueTrackStream;
            if (expectedTimer == null || ReferenceEquals(System.Threading.Volatile.Read(ref _fadeTimer), expectedTimer)) cancellingTrack?.Cancel();
            IWavePlayer? device;
            AudioFileReader? reader;
            MediaFoundationReader? mfReader;
            WaveStream? waveReader;
            IDisposable? extra, extra2;
            lock (_readerLock)
            {
                if (expectedTimer != null && (!ReferenceEquals(_fadeTimer, expectedTimer)
                    || !ReferenceEquals(_fadeOutDevice, expectedDevice))) return false;
                _fadeTimer?.Dispose(); _fadeTimer = null;
                device = _fadeOutDevice; reader = _fadeOutReader; mfReader = _fadeOutMfReader;
                waveReader = _fadeOutWaveStreamReader; extra = _fadeOutExtraDisposable; extra2 = _fadeOutExtraDisposable2;
                _fadeOutDevice = null;
                _fadeOutReader = null; _fadeOutMfReader = null; _fadeOutWaveStreamReader = null;
                _fadeOutSampleChannel = null; _fadeOutExtraDisposable = null; _fadeOutExtraDisposable2 = null;
                _crossfadeInEnvelope = 1f;
            }
            // Device Stop can wait for a callback that needs the reader lock.
            (waveReader as ProgressivePlaybackStream)?.Cancel();
            (waveReader as CueTrackStream)?.Cancel();
            if (device != null)
            {
                device.PlaybackStopped -= OnPlaybackStopped;
                try { device.Stop(); } catch { }
                device.Dispose();
            }
            lock (_readerLock)
            {
                try { extra2?.Dispose(); } catch { }
                try { extra?.Dispose(); } catch { }
                if (waveReader != null && !ReferenceEquals(waveReader, reader) && !ReferenceEquals(waveReader, mfReader)
                    && !ReferenceEquals(waveReader, extra) && !ReferenceEquals(waveReader, extra2))
                    try { waveReader.Dispose(); } catch { }
                try { reader?.Dispose(); } catch { }
                try { mfReader?.Dispose(); } catch { }
            }
            return true;
        }

        // ── Crossfade curve helpers ──────────────────────────────────────────────

        internal static float CrossfadeCurveFadeOut(float t, CrossfadeType curve) => curve switch
        {
            CrossfadeType.EqualPower => MathF.Cos(t * MathF.PI / 2f),
            CrossfadeType.Natural    => (1f - t) * (1f - t),
            CrossfadeType.Sequential => t < 0.5f ? Math.Clamp(1f - t * 2f, 0f, 1f) : 0f,
            CrossfadeType.SmoothStep => 1f - SmoothStep01(t),
            CrossfadeType.FastFade   => (1f - t) * (1f - t) * (1f - t),
            CrossfadeType.SlowBlend  => 1f - (t * t * (2f - t)),
            _                        => 1f - t,
        };

        internal static float CrossfadeCurveFadeIn(float t, CrossfadeType curve) => curve switch
        {
            CrossfadeType.EqualPower => MathF.Sin(t * MathF.PI / 2f),
            CrossfadeType.Natural    => t * (2f - t),
            CrossfadeType.Sequential => t > 0.5f ? Math.Clamp((t - 0.5f) * 2f, 0f, 1f) : 0f,
            CrossfadeType.SmoothStep => SmoothStep01(t),
            CrossfadeType.FastFade   => 1f - ((1f - t) * (1f - t) * (1f - t)),
            CrossfadeType.SlowBlend  => t * t * (2f - t),
            _                        => t,
        };

        private static float SmoothStep01(float t)
        {
            t = Math.Clamp(t, 0f, 1f);
            return t * t * (3f - 2f * t);
        }

    }
}
