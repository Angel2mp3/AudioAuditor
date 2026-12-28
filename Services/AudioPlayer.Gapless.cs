using System;
using System.IO;
using AudioQualityChecker.Abstractions;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NAudio.Vorbis;

namespace AudioQualityChecker.Services
{
    public partial class AudioPlayer
    {
        private readonly object _gaplessResourceLock = new();
        private System.Threading.CancellationTokenSource? _gaplessOpening;

        /// <summary>
        /// ISampleProvider that concatenates the current source with a pre-loaded next source
        /// for gapless playback. When the current source is exhausted, seamlessly switches to
        /// the next source without dropping any samples.
        /// </summary>
        private class GaplessSampleProvider : ISampleProvider
        {
            private ISampleProvider _current;
            private ISampleProvider? _next;
            private readonly object _lock = new();
            private bool _ended;

            public event Action<GaplessSampleProvider>? TrackSwitched;

            public GaplessSampleProvider(ISampleProvider initial)
            {
                _current = initial;
            }

            public WaveFormat WaveFormat => _current.WaveFormat;
            public bool IsCurrent(ISampleProvider? source) => ReferenceEquals(_current, source);

            public void SetNext(ISampleProvider? next)
            {
                lock (_lock) _next = next;
            }

            public int Read(float[] buffer, int offset, int count)
            {
                if (_ended) return 0;

                int read = _current.Read(buffer, offset, count);

                if (read < count)
                {
                    // Current source exhausted — try switching to next
                    ISampleProvider? next;
                    lock (_lock)
                    {
                        next = _next;
                        _next = null;
                    }

                    if (next != null)
                    {
                        _current = next;
                        int remaining = count - read;
                        read += _current.Read(buffer, offset + read, remaining);
                        GaplessTrace.Log("Read: current exhausted, switched to next; firing TrackSwitched");
                        TrackSwitched?.Invoke(this);
                    }
                    else if (read == 0)
                    {
                        GaplessTrace.Log("Read: current exhausted, NO next prepared -> _ended (will fall back to TrackFinished)");
                        _ended = true;
                    }
                }

                return read;
            }
        }

        /// <summary>
        /// Holds pre-loaded resources for the next gapless track.
        /// </summary>
        private class GaplessNextTrack : IDisposable
        {
            public string FilePath = "";
            public AudioFileReader? Reader;
            public MediaFoundationReader? MfReader;
            public WaveStream? WaveStreamReader;
            public SampleChannel? SampleChannel;
            public IDisposable? ExtraDisposable;
            public IDisposable? ExtraDisposable2;
            public ISampleProvider? Source;
            public float NormalizationGain = 1f;

            public void Dispose()
            {
                Reader?.Dispose();
                MfReader?.Dispose();
                if (WaveStreamReader != null && WaveStreamReader != Reader)
                    (WaveStreamReader as IDisposable)?.Dispose();
                ExtraDisposable?.Dispose();
                ExtraDisposable2?.Dispose();
            }
        }

        // ─── Gapless Playback ───

        /// <summary>
        /// Pre-loads the next track for seamless gapless transition.
        /// Call when the current track has a few seconds remaining.
        /// </summary>
        public void PrepareGapless(string filePath, bool normalize = false, IPlaybackSettings? playbackSettings = null)
        {
            if (playbackSettings != null)
                RefreshPlaybackSettings(playbackSettings);

            GaplessTrace.Log($"PrepareGapless: start file={GaplessTrace.Name(filePath)} providerActive={_gaplessProvider != null}");
            if (_gaplessProvider == null) return;

            var provider = _gaplessProvider;
            using var opening = new System.Threading.CancellationTokenSource();

            // Clean up any previous preparation
            lock (_readerLock)
            {
            lock (_gaplessResourceLock)
            {
                // A published source may already be playing while UI adoption is queued.
                if (_gaplessNext != null && provider.IsCurrent(_gaplessNext.Source)) return;
                provider.SetNext(null);
                try { _gaplessOpening?.Cancel(); } catch (ObjectDisposedException) { }
                _gaplessOpening = opening;
                _gaplessNext?.Dispose();
                _gaplessNext = null;
            }
            }

            GaplessNextTrack? next = null;
            try
            {
                next = new GaplessNextTrack { FilePath = filePath };

                if (!AudioDecoderFactory.TryOpenForPlayback(filePath, out var decoded, opening.Token))
                {
                    GaplessTrace.Log($"PrepareGapless: TryOpen FAILED file={GaplessTrace.Name(filePath)} -> fallback");
                    next.Dispose();
                    return; // will fall back to normal Play() when track ends
                }

                next.Reader = decoded.Reader;
                next.MfReader = decoded.MfReader;
                next.WaveStreamReader = decoded.WaveStreamReader;
                next.SampleChannel = decoded.SampleChannel;
                next.ExtraDisposable = decoded.ExtraDisposable;
                next.ExtraDisposable2 = decoded.ExtraDisposable2;

                ISampleProvider? source = decoded.Source;

                // Use the same cancellable scan as normal playback. Decoder results backed by a
                // SampleChannel (including progressive FLAC and Opus) do not have an AudioFileReader.
                if (normalize)
                    next.NormalizationGain = NormalizationGainOverride?.Invoke(filePath, opening.Token)
                        ?? CalculateNormalizationGainForFile(filePath, opening.Token);

                // Resample / remix if format doesn't match current output
                var currentFormat = provider.WaveFormat;
                if (source == null)
                {
                    next.Dispose();
                    return;
                }
                if (source.WaveFormat.Channels != currentFormat.Channels)
                {
                    if (source.WaveFormat.Channels == 1 && currentFormat.Channels == 2)
                        source = new MonoToStereoSampleProvider(source);
                    else if (source.WaveFormat.Channels == 2 && currentFormat.Channels == 1)
                        source = new StereoToMonoSampleProvider(source);
                }
                if (source.WaveFormat.SampleRate != currentFormat.SampleRate)
                {
                    source = new WdlResamplingSampleProvider(new SafeSampleProvider(source, this), currentFormat.SampleRate);
                }
                if (source.WaveFormat.Channels != currentFormat.Channels) { next.Dispose(); return; }

                next.Source = source;
                lock (_readerLock)
                {
                lock (_gaplessResourceLock)
                {
                    if (opening.IsCancellationRequested || !ReferenceEquals(provider, _gaplessProvider)) { next.Dispose(); return; }
                    _gaplessNext = next;
                    ApplyPreparedGaplessVolume();
                    provider.SetNext(source);
                }
                }
                GaplessTrace.Log($"PrepareGapless: SetNext DONE file={GaplessTrace.Name(filePath)}");
            }
            catch (Exception ex)
            {
                next?.Dispose();
                lock (_gaplessResourceLock)
                {
                    if (!ReferenceEquals(_gaplessOpening, opening)) return;
                    GaplessTrace.Log($"PrepareGapless: EXCEPTION {ex.GetType().Name}: {ex.Message}");
                    _gaplessNext?.Dispose();
                    _gaplessNext = null;
                }
                // Gapless prep failed — normal TrackFinished will handle transition
            }
            finally
            {
                lock (_gaplessResourceLock) if (ReferenceEquals(_gaplessOpening, opening)) _gaplessOpening = null;
            }
        }

        // Queue/order changes invalidate speculative work. If the provider has already adopted the
        // prepared source, it now owns that playing track and its resources must not be disposed.
        internal void CancelPreparedGapless()
        {
            lock (_readerLock)
            lock (_gaplessResourceLock)
            {
                try { _gaplessOpening?.Cancel(); } catch (ObjectDisposedException) { }
                if (_gaplessNext is not { } next || _gaplessProvider?.IsCurrent(next.Source) == true) return;
                _gaplessProvider?.SetNext(null);
                _gaplessNext = null;
                next.Dispose();
            }
        }

        /// <summary>
        /// Whether a gapless next track has been prepared.
        /// </summary>
        public bool IsGaplessPrepared => _gaplessNext != null;

        /// <summary>
        /// Whether gapless playback is currently active (provider is in the pipeline).
        /// </summary>
        public bool IsGaplessActive => _gaplessProvider != null;

        private void ApplyPreparedGaplessVolume()
        {
            var next = _gaplessNext;
            if (next == null) return;
            float gain = Math.Clamp(_userVolume * next.NormalizationGain, 0f, 1f);
            if (!float.IsFinite(gain)) gain = 0f;
            if (next.Reader != null) next.Reader.Volume = gain;
            if (next.SampleChannel != null) next.SampleChannel.Volume = gain;
        }

        private void OnGaplessTrackSwitched(GaplessSampleProvider provider)
        {
            // This is called from the audio callback thread, not the UI thread.
            // Marshal to the UI dispatcher so handlers don't get cross-thread exceptions.
#if CROSS_PLATFORM
            // Dispatcher.UIThread is always present once the app is running, so there is no
            // null branch to fall through here.
            GaplessTrace.Log("OnGaplessTrackSwitched: invoked; dispatcher=present");
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (ReferenceEquals(provider, _gaplessProvider)) HandleGaplessTrackSwitched(); });
#else
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            GaplessTrace.Log($"OnGaplessTrackSwitched: invoked; dispatcher={(dispatcher != null ? "present" : "NULL")}");
            if (dispatcher != null)
            {
                dispatcher.BeginInvoke(() => { if (ReferenceEquals(provider, _gaplessProvider)) HandleGaplessTrackSwitched(); });
                return;
            }
            if (ReferenceEquals(provider, _gaplessProvider)) HandleGaplessTrackSwitched();
#endif
        }

        private void HandleGaplessTrackSwitched()
        {
            lock (_readerLock)
            {
            lock (_gaplessResourceLock)
            {
            GaplessTrace.Log($"HandleGaplessTrackSwitched: entry; gaplessNext={(_gaplessNext != null ? "present" : "NULL")}");
            if (_gaplessNext == null)
            {
                GaplessTrace.Log("HandleGaplessTrackSwitched: EARLY RETURN (gaplessNext null) -> GaplessTrackChanged NOT fired");
                return;
            }

            AdoptGaplessTrack(_gaplessNext);

            // Fire event on UI thread
            GaplessTrace.Log($"HandleGaplessTrackSwitched: adopted file={GaplessTrace.Name(_currentFile)}; firing GaplessTrackChanged (subscribed={GaplessTrackChanged != null})");
            GaplessTrackChanged?.Invoke(this, EventArgs.Empty);
            }
            }
        }

        /// <summary>Makes the prepared track, which is already sounding, the current one. Needs both reader locks.</summary>
        private void AdoptGaplessTrack(GaplessNextTrack next)
        {
            _gaplessNext = null;
            var old = new GaplessNextTrack
            {
                Reader = _reader, MfReader = _mfReader, WaveStreamReader = _waveStreamReader,
                ExtraDisposable = _extraDisposable, ExtraDisposable2 = _extraDisposable2
            };

            _currentFile = next.FilePath;
            _reader = next.Reader;
            _mfReader = next.MfReader;
            _waveStreamReader = next.WaveStreamReader;
            _sampleChannel = next.SampleChannel;
            _extraDisposable = next.ExtraDisposable;
            _extraDisposable2 = next.ExtraDisposable2;
            // Only now: the audio thread asks _reader for its position and must not meet a closed file.
            old.Dispose();
            SetNormalizationGain(next.NormalizationGain);
            UpdatePositionSnapshots();
            // The prepared track is already sounding at its final level; a start fade here would cut a hole in it.
            ApplyVolume();
        }
    }
}
