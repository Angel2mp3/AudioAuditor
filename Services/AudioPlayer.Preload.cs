using System;
using System.Collections.Generic;
using NAudio.Wave;
using System.Threading;
using AudioQualityChecker.Abstractions;

namespace AudioQualityChecker.Services
{
    // Opt-in, execution-context-local measurements; no logging or telemetry during normal playback.
    internal static class PlaybackStartupTrace
    {
        internal readonly record struct Sample(long RequestId, string Path, string Phase, double Milliseconds, string? Detail);
        internal static readonly AsyncLocal<Action<Sample>?> Observer = new();
        internal static readonly AsyncLocal<Request?> Current = new();
        private static long nextId;

        internal sealed class Request(string path, Action<Sample> observer)
        {
            private readonly long id = Interlocked.Increment(ref nextId);
            private readonly long started = System.Diagnostics.Stopwatch.GetTimestamp();
            internal string Path { get; } = path;
            internal void Mark(string phase, string? detail = null)
            {
                try { observer(new(id, Path, phase, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, detail)); }
                catch { /* Measurements cannot interrupt playback. */ }
            }
        }

        internal static Scope Begin(string path) => new(Current.Value is { } current && current.Path == path ? current :
            Observer.Value is { } observer ? new Request(path, observer) : null);
        internal static void Mark(string phase, string? detail = null) => Current.Value?.Mark(phase, detail);
        internal readonly struct Scope : IDisposable
        {
            private readonly Request? previous;
            internal Scope(Request? request) { previous = Current.Value; Current.Value = request; }
            public void Dispose() => Current.Value = previous;
        }
    }

    public partial class AudioPlayer
    {
        // ─── Next-track decoder pre-open ───
        //
        // For normal auto-advance (no gapless/crossfade) the next track's decoder was opened COLD
        // only after the current track ended, so every transition paid a decoder-open gap. Here we
        // pre-open the predicted next track's decoder while the current one is still playing (driven
        // by PreloadNextTrackData on a background thread). Play() adopts the warm decoder if the
        // path matches.
        //
        // IMPORTANT: this is deliberately DECOUPLED from Stop(). Stop() stays the immediate,
        // UI-thread teardown that prevents the outgoing track from double-advancing the queue/deck —
        // it must NOT touch the pre-open. The pre-open is disposed only on a prediction miss (inside
        // Play) and on Dispose(). This is NOT gapless concatenation; tracks stay discrete.
        // Song.flac and song.flac are two files on Linux.
        internal static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        private readonly object _preopenLock = new();
        private DecoderResult? _preopenedResult;
        private string? _preopenedPath;
        // Path currently being opened. _preopenedPath is only set AFTER TryOpen returns, so without
        // this a second caller arriving mid-open sees "not warm yet" and starts its own duplicate
        // open of the same file. For FLAC that open is a full-file decode, so a burst of callers
        // could pile identical decodes onto the thread pool until the app stopped responding.
        private string? _preopenInFlightPath;
        private int _preopenGeneration;
        private CancellationTokenSource? _preopenCancellation;
        private System.Threading.Tasks.TaskCompletionSource? _preopenCompletion;
        private (string Path, System.Threading.Tasks.Task Completion)? _activeDecoderOpen;
        private readonly SemaphoreSlim _preopenGate = new(1, 1);

        internal sealed class PreparedTrack(string path, DecoderResult decoder, OutputSession? output = null) : IDisposable
        {
            internal string Path { get; } = path;
            private DecoderResult? _decoder = decoder;
            private OutputSession? _output = output;
            internal OutputSession? TakeOutput()
            {
                var result = _output;
                _output = null;
                return result;
            }
            internal DecoderResult Take()
            {
                var result = _decoder ?? throw new ObjectDisposedException(nameof(PreparedTrack));
                _decoder = null;
                return result;
            }
            public void Dispose()
            {
                _decoder?.Dispose();
                _decoder = null;
                _output?.Dispose();
                _output = null;
            }
        }

        // Preparation owns its decoder until the dispatcher accepts the request. It cannot start audio.
        internal PreparedTrack PreparePlayback(string path, CancellationToken cancellation, IPlaybackSettings settings)
        {
            cancellation.ThrowIfCancellationRequested();
            bool ready = TryTakePreopenedDecoder(path, out var decoder);
            if (!ready && !AudioDecoderFactory.TryOpenForPlayback(path, out decoder, cancellation))
                throw new InvalidOperationException($"This audio format ({System.IO.Path.GetExtension(path)}) is not supported for playback.");
            OutputSession? output = null;
            try
            {
                output = PrepareOutputSession(decoder, settings);
                cancellation.ThrowIfCancellationRequested();
                return new PreparedTrack(path, decoder, output);
            }
            catch
            {
                output?.Dispose();
                decoder.Dispose();
                throw;
            }
        }

        internal void PlayPrepared(PreparedTrack track, bool normalize, IPlaybackSettings settings, bool crossfade)
        {
            lock (_preopenLock)
            {
                InvalidatePreopenLocked();
                DisposePreopenedLocked();
                _preopenedResult = track.Take();
                _preopenedPath = track.Path;
                try
                {
                    if (track.TakeOutput() is { } output)
                    {
                        var previous = _outputSession;
                        _outputSession = output;
                        previous?.Dispose();
                    }
                    if (crossfade) PlayWithCrossfade(track.Path, normalize, settings);
                    else Play(track.Path, normalize, settings);
                }
                finally { DisposePreopenedLocked(); }
            }
        }

        /// <summary>
        /// Pre-opens the decoder for <paramref name="filePath"/> so a subsequent Play() of the same
        /// path starts almost instantly. Safe to call repeatedly / from a background thread; a no-op
        /// if already prepared or if an open for the same path is already running. Preparing a
        /// different path disposes the previous one.
        /// </summary>
        public void PrepareNextDecoder(string filePath)
        {
            if (string.IsNullOrEmpty(filePath) || _disposed) return;

            int generation;
            CancellationTokenSource cancellation;
            System.Threading.Tasks.TaskCompletionSource completion;
            lock (_preopenLock)
            {
                if (string.Equals(_preopenedPath, filePath, PathComparison))
                {
                    InvalidatePreopenLocked();
                    return;
                }
                if (string.Equals(_preopenInFlightPath, filePath, PathComparison))
                    return; // an open for this exact path is already running
                _preopenCancellation?.Cancel();
                _preopenCompletion?.TrySetResult();
                cancellation = new CancellationTokenSource();
                _preopenCancellation = cancellation;
                completion = new(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                _preopenCompletion = completion;
                generation = ++_preopenGeneration;
                _preopenInFlightPath = filePath;
            }

            bool entered = false;
            try
            {
                _preopenGate.Wait(cancellation.Token);
                entered = true;
                cancellation.Token.ThrowIfCancellationRequested();
                lock (_preopenLock) _activeDecoderOpen = (filePath, completion.Task);
                using var playbackOpen = TrueHdAudio.BeginPlaybackOpen(cancellation.Token);
                // Open OUTSIDE the lock — decoder open can be slow and we never want to stall the
                // audio thread (which takes _preopenLock when adopting).
                if (!AudioDecoderFactory.TryOpenForPlayback(filePath, out var result, cancellation.Token))
                    return;

                lock (_preopenLock)
                {
                    if (_disposed || generation != _preopenGeneration)
                    {
                        result.Dispose();
                        return;
                    }
                    DisposePreopenedLocked();
                    _preopenedResult = result;
                    _preopenedPath = filePath;
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            finally
            {
                if (entered) _preopenGate.Release();
                lock (_preopenLock)
                {
                    if (_activeDecoderOpen is { } active && ReferenceEquals(active.Completion, completion.Task))
                        _activeDecoderOpen = null;
                    if (generation == _preopenGeneration)
                    {
                        _preopenInFlightPath = null;
                        _preopenCancellation = null;
                    }
                }
                cancellation.Dispose();
                completion.TrySetResult();
            }
        }

        internal void WaitForPreparedDecoder(string filePath)
        {
            System.Threading.Tasks.Task? completion;
            lock (_preopenLock)
            {
                // A requested song must not wait behind another song's speculative decode.
                if (_activeDecoderOpen is { } active && (!string.Equals(active.Path, filePath, PathComparison)
                    || !ReferenceEquals(active.Completion, _preopenCompletion?.Task))) return;
                completion = string.Equals(_preopenInFlightPath, filePath, PathComparison)
                    ? _preopenCompletion?.Task : null;
            }
            completion?.GetAwaiter().GetResult();
        }

        /// <summary>
        /// Takes the pre-opened decoder if it matches <paramref name="filePath"/>, transferring
        /// ownership to the caller. Returns false on a miss (leaving any stale pre-open in place for
        /// the caller to drop via <see cref="DisposePreparedDecoder"/>).
        /// </summary>
        private bool TryTakePreopenedDecoder(string filePath, out DecoderResult decoded)
        {
            lock (_preopenLock)
            {
                if (_preopenedResult is { } pre &&
                    string.Equals(_preopenedPath, filePath, PathComparison))
                {
                    decoded = pre;
                    _preopenedResult = null;
                    _preopenedPath = null;
                    InvalidatePreopenLocked();
                    return true;
                }
            }
            decoded = default;
            return false;
        }

        /// <summary>
        /// Disposes any pre-opened decoder still held (a prediction miss, or final cleanup). A no-op
        /// right after a successful adopt. Never called from Stop() — see the note above.
        /// </summary>
        public void DisposePreparedDecoder()
        {
            lock (_preopenLock)
            {
                InvalidatePreopenLocked();
                DisposePreopenedLocked();
            }
        }

        private void InvalidatePreopenLocked()
        {
            ++_preopenGeneration;
            _preopenCancellation?.Cancel();
            _preopenCompletion?.TrySetResult();
            _preopenCompletion = null;
            _preopenCancellation = null;
            _preopenInFlightPath = null;
        }

        private void DisposePreopenedLocked()
        {
            if (_preopenedResult is { } pre)
                pre.Dispose();
            _preopenedResult = null;
            _preopenedPath = null;
        }

        internal void CancelPendingDecoderOpen()
        {
            var cancellation = Volatile.Read(ref _trueHdOpenCancellation);
            try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        }
    }
}
