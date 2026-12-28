using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services.Scrobbling
{
    /// <summary>
    /// Orchestrates one or more <see cref="IScrobbler"/> implementations.
    /// Owns the user-configurable threshold logic, blacklist, and pause toggle.
    /// </summary>
    public sealed class ScrobbleManager : IDisposable
    {
        private readonly List<IScrobbler> _scrobblers = new();
        private readonly HashSet<string> _blacklist = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _lock = new();
        private readonly CancellationTokenSource _cts = new();

        // Threshold settings — set by the host app on load and whenever the user changes them.
        // 0 disables that threshold; both can be active (whichever fires first wins).
        public int ScrobbleAtPercent { get; set; } = 50;
        public int ScrobbleAtSeconds { get; set; } = 240;
        public int MinScrobbleTrackSeconds { get; set; } = 30;
        public bool PauseScrobbling
        {
            get => _paused;
            set
            {
                bool resumed = _paused && !value;
                _paused = value;
                if (resumed) _ = Task.Run(() => { foreach (var s in Snapshot()) Deliver(s, announce: false); });
            }
        }
        private volatile bool _paused;

        // Per-track session state
        private ScrobbleTrack? _currentTrack;
        private DateTimeOffset _currentTrackStartedAt;
        private double _maxPositionReached;
        private bool _alreadyScrobbled;
        private bool _suppressedThisPlay;

        public IReadOnlyList<IScrobbler> Scrobblers => _scrobblers;
        public ScrobbleTrack? CurrentTrack => _currentTrack;
        public bool HasCurrentTrack => _currentTrack != null;
        public bool CurrentTrackSuppressed => _suppressedThisPlay;
        public bool CurrentTrackAlreadyScrobbled => _alreadyScrobbled;

        /// <summary>Fires whenever pause / blacklist / authentication state changes.</summary>
        public event EventHandler? StateChanged;

        /// <summary>
        /// Fires (on a background thread) when a now-playing or scrobble submission fails, with a
        /// human-readable message. Lets the host log it and show a status instead of silently
        /// dropping the scrobble. Marshal to the UI thread before touching UI.
        /// </summary>
        public event EventHandler<string>? SubmissionFailed;

        // Awaits a fire-and-forget submission so its failure (a thrown exception or a recorded
        // IScrobbler.LastError) surfaces through SubmissionFailed instead of vanishing.
        private void Observe(IScrobbler scrobbler, Task task, string op)
        {
            _ = task.ContinueWith(t =>
            {
                string? error = t.IsFaulted
                    ? t.Exception?.GetBaseException().Message
                    : (t as Task<ScrobbleResult>)?.Result is { Outcome: not (ScrobbleOutcome.Sent or ScrobbleOutcome.Skipped) } result ? result.Message : null;
                if (!string.IsNullOrEmpty(error) && !_disposed)
                    SubmissionFailed?.Invoke(this, $"{scrobbler.ServiceName} {op} failed: {error}");
            }, CancellationToken.None, TaskContinuationOptions.NotOnCanceled, TaskScheduler.Default);
        }

        // ─── Delivery ───
        // Every play is stored first and removed once the service has answered, so a lost connection,
        // a crash or closing the app never loses one. A play that did arrive before a timeout is sent
        // again with its original time, which is how the services recognise a repeat.

        private readonly ScrobbleQueue _queue;
        private readonly Dictionary<IScrobbler, Delivery> _deliveries = new();
        private volatile bool _disposed;

        /// <summary>Pause after each failed attempt; the last one repeats. A new play is always tried at once.</summary>
        internal TimeSpan[] RetryDelays { get; init; } =
            { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1) };

        /// <summary>Gap between stored plays, to stay below the services' request limits.</summary>
        internal TimeSpan SendGap { get; init; } = TimeSpan.FromMilliseconds(400);

        public ScrobbleManager() : this(AppPaths.AppDataPath("unsent_scrobbles.json")) { }
        internal ScrobbleManager(string queuePath) => _queue = new ScrobbleQueue(queuePath);

        private sealed class Delivery
        {
            public bool Running, Again;
            public int Failures;
            public Timer? Timer;
            public (string Name, string Secret, string? Destination)? Account;
        }

        /// <summary>Plays that are stored and not delivered yet, over all services.</summary>
        public int UnsentCount => Snapshot().Sum(s => _queue.For(s.ServiceName, s.QueueDestination).Count);

        private void Submit(ScrobbleTrack track, DateTimeOffset playedAt)
        {
            // Settings can change before the background write runs.
            var targets = Snapshot().Where(s => s.IsEnabled && s.IsAuthenticated)
                .Select(s => (Service: s, Destination: s.QueueDestination)).ToArray();
            _ = Task.Run(() =>
            {
                foreach (var (s, destination) in targets)
                {
                    if (!string.IsNullOrWhiteSpace(track.Artist) && !string.IsNullOrWhiteSpace(track.Title))
                        _queue.Add(new(s.ServiceName, track.Artist, track.Title, track.Album, track.DurationSeconds, playedAt.ToUnixTimeSeconds())
                            { Destination = destination });
                    Deliver(s, announce: true);
                }
            });
        }

        private void Deliver(IScrobbler scrobbler, bool announce)
        {
            lock (_lock)
            {
                if (_disposed || !_scrobblers.Contains(scrobbler)) return;
                if (!_deliveries.TryGetValue(scrobbler, out var state)) _deliveries[scrobbler] = state = new();
                if (state.Running) { state.Again = true; return; }
                state.Running = true;
                _ = DeliverAsync(scrobbler, state, announce, _cts.Token);
            }
        }

        private async Task DeliverAsync(IScrobbler scrobbler, Delivery state, bool announce, CancellationToken ct)
        {
            await Task.Yield();
            bool failed = false, sent = false;
            string? problem = null;
            try
            {
                var tried = new List<PendingScrobble>();
                while (!ct.IsCancellationRequested && !PauseScrobbling && !AudioAuditorSettings.OfflineMode && scrobbler.IsEnabled && scrobbler.IsAuthenticated
                    && _queue.For(scrobbler.ServiceName, scrobbler.QueueDestination).FirstOrDefault(p => !tried.Any(p.IsSame)) is { } play)
                {
                    if (tried.Count > 0) await Task.Delay(SendGap, ct).ConfigureAwait(false);
                    tried.Add(play);
                    ScrobbleResult result;
                    try { result = await scrobbler.SendQueuedAsync(play, ct).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { result = new(ScrobbleOutcome.Retry, ex.GetBaseException().Message); }
                    if (ct.IsCancellationRequested) return;
                    if (result.Outcome == ScrobbleOutcome.Skipped) break;
                    if (result.Outcome is ScrobbleOutcome.Sent or ScrobbleOutcome.Rejected)
                    {
                        _queue.Remove(play);
                        sent |= result.Outcome == ScrobbleOutcome.Sent;
                        if (result.Outcome == ScrobbleOutcome.Rejected)
                            problem = $"{scrobbler.ServiceName} scrobble failed: {result.Message}";
                        continue;
                    }
                    _queue.MarkFailed(play);
                    failed = true;
                    problem = result.Outcome == ScrobbleOutcome.SignIn
                        ? $"{scrobbler.ServiceName} scrobble failed: {result.Message}. Sign in again in Settings; plays are saved until then."
                        : announce ? $"{scrobbler.ServiceName} scrobble failed: {result.Message}. The play is saved and will be sent later." : null;
                    break;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { problem = $"{scrobbler.ServiceName} scrobble failed: {ex.Message}"; failed = true; }
            finally
            {
                bool again;
                lock (_lock)
                {
                    state.Running = false;
                    again = state.Again; state.Again = false;
                    state.Timer?.Dispose(); state.Timer = null;
                    if (sent) state.Failures = 0;
                    if (failed && !_disposed)
                    {
                        var delay = RetryDelays[Math.Min(state.Failures++, RetryDelays.Length - 1)];
                        state.Timer = new Timer(_ => Deliver(scrobbler, announce: false), null, delay, Timeout.InfiniteTimeSpan);
                    }
                }
                if (!_disposed)
                {
                    if (problem != null) SubmissionFailed?.Invoke(this, problem);
                    if (sent) StateChanged?.Invoke(this, EventArgs.Empty);
                    if (again) Deliver(scrobbler, announce: true);
                }
            }
        }

        /// <summary>
        /// Call after the accounts or the scrobbling options were set. Sends stored plays, and forgets the
        /// ones of an account that was signed out or replaced, so they never reach someone else's profile.
        /// </summary>
        public void ApplyAccounts()
        {
            foreach (var s in Snapshot())
            {
                (string Name, string Secret, string? Destination)? account =
                    s.IsAuthenticated ? (s.Username ?? "", s.AccountSecret, s.QueueDestination) : null, previous;
                lock (_lock)
                {
                    if (!_deliveries.TryGetValue(s, out var state)) _deliveries[s] = state = new();
                    previous = state.Account; state.Account = account;
                }
                // Only a change seen while running counts: a locked credential store at start-up also looks signed out.
                // The name is optional text for some services, so a renewed token counts as the same account only under the same name.
                if (previous is { } old && (account is not { } now || old.Destination != now.Destination ||
                    old.Secret != now.Secret && !(old.Name.Length > 0 && old.Name.Equals(now.Name, StringComparison.OrdinalIgnoreCase))))
                    _queue.Clear(s.ServiceName, old.Destination);
                if (account != null) _ = Task.Run(() => Deliver(s, announce: false));
            }
            RaiseStateChanged();
        }

        public void Register(IScrobbler scrobbler)
        {
            if (scrobbler == null) return;
            lock (_lock) _scrobblers.Add(scrobbler);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

        /// <summary>
        /// Copy of the registered scrobblers, taken under <see cref="_lock"/>. Every read of
        /// <see cref="_scrobblers"/> goes through here: Register and Dispose mutate the list, so
        /// enumerating it directly threw "Collection was modified" when a service was added or
        /// disposed while a track was playing.
        /// </summary>
        private IScrobbler[] Snapshot()
        {
            lock (_lock) return _scrobblers.ToArray();
        }

        public bool AnyAuthenticated => Snapshot().Any(s => s.IsAuthenticated);
        public bool AnyEnabled => Snapshot().Any(s => s.IsEnabled && s.IsAuthenticated);

        public IReadOnlyCollection<string> Blacklist
        {
            get { lock (_lock) return _blacklist.ToArray(); }
        }

        public void LoadBlacklist(IEnumerable<string> entries)
        {
            lock (_lock)
            {
                _blacklist.Clear();
                foreach (var e in entries)
                {
                    if (!string.IsNullOrWhiteSpace(e))
                        _blacklist.Add(e);
                }
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public bool IsBlacklisted(string? artist, string? title)
        {
            lock (_lock) return Keys(artist, title).Any(_blacklist.Contains);
        }

        public void OnTrackStarted(AudioFileInfo file, double durationSeconds)
        {
            if (file == null) return;
            var track = new ScrobbleTrack(
                Artist: FirstArtist(file.Artist),
                Title: file.Title ?? "",
                Album: file.Album ?? "",
                DurationSeconds: durationSeconds);

            _currentTrack = track;
            _currentTrackStartedAt = DateTimeOffset.UtcNow;
            _maxPositionReached = 0;
            _alreadyScrobbled = false;
            _suppressedThisPlay = IsBlacklisted(file.Artist, track.Title);
            StateChanged?.Invoke(this, EventArgs.Empty);

            // Now playing notification (best effort, fire-and-forget)
            if (PauseScrobbling || _suppressedThisPlay) return;
            var ct = _cts.Token;
            foreach (var s in Snapshot().Where(s => s.IsEnabled && s.IsAuthenticated))
            {
                Observe(s, s.TrackStartedAsync(track, ct), "now playing");
            }
        }

        public void OnPositionUpdate(double positionSeconds)
        {
            if (_currentTrack == null || _alreadyScrobbled || _suppressedThisPlay) return;
            if (PauseScrobbling || AudioAuditorSettings.OfflineMode) return;

            var t = _currentTrack;
            if (t.DurationSeconds < MinScrobbleTrackSeconds) return;

            if (positionSeconds > _maxPositionReached)
                _maxPositionReached = positionSeconds;

            bool met = false;
            if (ScrobbleAtPercent > 0 && t.DurationSeconds > 0)
            {
                double percent = _maxPositionReached / t.DurationSeconds * 100.0;
                if (percent >= ScrobbleAtPercent) met = true;
            }
            if (!met && ScrobbleAtSeconds > 0 && _maxPositionReached >= ScrobbleAtSeconds)
                met = true;

            if (!met) return;

            _alreadyScrobbled = true;
            StateChanged?.Invoke(this, EventArgs.Empty);
            Submit(t, _currentTrackStartedAt);
        }

        public void OnTrackEnded()
        {
            var ct = _cts.Token;
            foreach (var s in Snapshot())
            {
                // Routed through Observe like every other submission — a bare `_ =` meant a failed
                // "stopped playing" notification never reached SubmissionFailed.
                Observe(s, s.TrackStoppedAsync(ct), "track stopped");
            }
            _currentTrack = null;
            _alreadyScrobbled = false;
            _suppressedThisPlay = false;
            _maxPositionReached = 0;
        }

        /// <summary>User-triggered scrobble of the current track regardless of threshold.</summary>
        public void ScrobbleNow()
        {
            if (_currentTrack == null || _alreadyScrobbled || _suppressedThisPlay || PauseScrobbling
                || AudioAuditorSettings.OfflineMode || !AnyEnabled) return;
            _alreadyScrobbled = true;
            StateChanged?.Invoke(this, EventArgs.Empty);
            Submit(_currentTrack, _currentTrackStartedAt);
        }

        /// <summary>Skip scrobbling for just the current play (does not blacklist).</summary>
        public void DontScrobbleCurrent()
        {
            _suppressedThisPlay = true;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void BlacklistCurrent()
        {
            if (_currentTrack == null) return;
            string key = MakeKey(_currentTrack.Artist, _currentTrack.Title);
            if (string.IsNullOrEmpty(key)) return;
            lock (_lock) _blacklist.Add(key);
            _suppressedThisPlay = true;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void UnblacklistCurrent()
        {
            if (_currentTrack == null) return;
            lock (_lock)
                foreach (string key in Keys(_currentTrack.Artist, _currentTrack.Title)) _blacklist.Remove(key);
            _suppressedThisPlay = false;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public bool IsCurrentBlacklisted()
        {
            if (_currentTrack == null) return false;
            return IsBlacklisted(_currentTrack.Artist, _currentTrack.Title);
        }

        // The services keep one artist per play; the full list of names would start a new artist page there.
        private static string FirstArtist(string? artist) => (artist ?? "").Split("; ")[0].Trim();

        /// <summary>The names a blocked song may be stored under. Earlier versions kept only the part before a separator.</summary>
        private static IEnumerable<string> Keys(string? artist, string? title) =>
            new[] { artist, FirstArtist(artist), (artist ?? "").Split('/', ';')[0] }.Select(name => MakeKey(name, title)).Where(key => key.Length > 0).Distinct();

        private static string MakeKey(string? artist, string? title)
        {
            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title)) return "";
            return $"{artist.Trim()}|{title.Trim()}".ToLowerInvariant();
        }

        public void Dispose()
        {
            _disposed = true;
            try { _cts.Cancel(); } catch { }

            IScrobbler[] toDispose;
            lock (_lock)
            {
                foreach (var state in _deliveries.Values) state.Timer?.Dispose();
                toDispose = _scrobblers.ToArray();
                _scrobblers.Clear();
            }

            foreach (var s in toDispose)
            {
                try { s.Dispose(); } catch { }
            }
        }
    }
}
