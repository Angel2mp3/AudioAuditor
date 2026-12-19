using System;
using System.Collections.Generic;
using System.IO;
using AudioQualityChecker.Abstractions;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Time-left estimate for a running scan that accounts for what is actually left, not just
    /// how many files. Averaging time per file was badly wrong whenever the library was not
    /// uniform: cache hits finish in milliseconds, a 70-minute FLAC takes a hundred times longer
    /// than a 3-minute MP3, and folders are scanned in order, so a fast first half promised a
    /// time the slow second half could never meet.
    ///
    /// Model: each file costs worker-seconds roughly proportional to its size, at a rate that
    /// depends on its format. The rate starts from the measured cost table and is replaced by
    /// the rates this scan actually observes, per extension. Remaining work is spread across the
    /// workers, corrected by how efficiently the workers have really been kept busy, and the
    /// result is smoothed so the label does not jump on every file.
    ///
    /// Thread-safe. Files the background size pass has not reached yet are costed at the
    /// average of the files finished so far.
    /// </summary>
    public sealed class ScanEtaEstimator
    {
        private readonly object _gate = new();
        private readonly int _workers;
        private readonly Func<long> _clockMs;
        private readonly Func<string, double> _priorSecondsPerByte;

        private readonly Dictionary<string, Pending?> _pending;
        private readonly Dictionary<string, Rate> _rates = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _pendingBytes = new(StringComparer.OrdinalIgnoreCase);
        private int _unprofiled, _pendingCached, _pendingUncached;

        private double _workDone, _cachedWork, _priorWorkDone;
        private int _done, _cachedDone, _uncachedDone;
        private long _uncachedBytesDone;

        private bool _paused;
        private long _lastTickMs;
        private double _activeSeconds, _activeAtLastRead;
        private double? _smoothed;

        private sealed record Pending(long Bytes, bool Cached, string Extension);
        private sealed class Rate { public double Work; public long Bytes; public int Count; }

        /// <param name="workers">Files analysed at once.</param>
        /// <param name="priorSecondsPerByte">Worker-seconds per byte before any file of an extension
        /// has finished. Null uses one worker-second per audio-minute: the scale is wrong but the
        /// per-format shape is right, and the scan rescales it from its own timings.</param>
        /// <param name="clockMs">Monotonic milliseconds; injectable for tests.</param>
        public ScanEtaEstimator(int workers, Func<string, double>? priorSecondsPerByte = null, Func<long>? clockMs = null)
        {
            _workers = Math.Max(1, workers);
            _priorSecondsPerByte = priorSecondsPerByte ?? (ext => 1.0 / 60 / TypicalBytesPerSecond(ext));
            _clockMs = clockMs ?? (() => Environment.TickCount64);
            _pending = new Dictionary<string, Pending?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            _lastTickMs = _clockMs();
        }

        /// <summary>A file joined the scan. Its size arrives later through <see cref="Profile"/>.</summary>
        public void Add(string path)
        {
            lock (_gate)
            {
                if (_pending.TryAdd(path, null)) _unprofiled++;
            }
        }

        /// <summary>Size and expected cache hit for a file that has not finished yet.</summary>
        public void Profile(string path, long bytes, bool cached)
        {
            lock (_gate)
            {
                if (!_pending.TryGetValue(path, out var existing) || existing != null) return;
                var profile = new Pending(Math.Max(0, bytes), cached, Extension(path));
                _pending[path] = profile;
                _unprofiled--;
                Include(profile, +1);
            }
        }

        /// <summary>A file finished. <paramref name="workSeconds"/> is the time a worker spent on it.</summary>
        public void Complete(string path, bool cached, long bytes, double workSeconds)
        {
            lock (_gate)
            {
                Tick();
                if (_pending.Remove(path, out var profile))
                {
                    if (profile == null) _unprofiled--;
                    else Include(profile, -1);
                }
                workSeconds = Math.Max(0, workSeconds);
                _workDone += workSeconds;
                _done++;
                if (cached) { _cachedWork += workSeconds; _cachedDone++; return; }

                string ext = Extension(path);
                if (!_rates.TryGetValue(ext, out var rate)) _rates[ext] = rate = new Rate();
                rate.Work += workSeconds;
                rate.Bytes += Math.Max(0, bytes);
                rate.Count++;
                _uncachedDone++;
                _uncachedBytesDone += Math.Max(0, bytes);
                _priorWorkDone += PriorRate(ext) * Math.Max(0, bytes);
            }
        }

        /// <summary>Paused time is not working time: it neither counts toward throughput nor ages the estimate.</summary>
        public void SetPaused(bool paused)
        {
            lock (_gate)
            {
                Tick();
                _paused = paused;
            }
        }

        /// <summary>Smoothed time left, or null until there is enough to go on.</summary>
        public TimeSpan? Remaining()
        {
            lock (_gate)
            {
                Tick();
                double dt = _activeSeconds - _activeAtLastRead;   // excludes paused time
                _activeAtLastRead = _activeSeconds;
                int left = _pending.Count;
                if (left == 0) { _smoothed = null; return null; }

                // Nothing finished yet: the prior alone is only a guess at scale, so wait for one file.
                if (_uncachedDone == 0 && _pendingUncached + _unprofiled > 0) return null;

                double work = RemainingWork();
                double parallel = Math.Min(_workers, left);
                // Work is measured per file under real contention, so a full pool of workers
                // finishes it at `parallel` worker-seconds per second.
                double raw = work / parallel;

                if (_paused && _smoothed is { } frozen) return TimeSpan.FromSeconds(frozen);
                // Time-based smoothing (about 4 s) so frequent updates do not make it twitchy,
                // after first counting down the time that has passed since the last reading.
                // This is the exact solution of "count down one second per second while being pulled
                // toward the raw estimate with a 4 s time constant", so the result is the same however
                // often the label is read. A stepwise blend (and the per-reading alpha floor before
                // it) drifted with the refresh rate, and fast cached scans refresh many times a second.
                if (_smoothed is not { } previous) _smoothed = raw;
                else
                {
                    const double Tau = 4.0;
                    double decay = Math.Exp(-Math.Max(0, dt) / Tau);
                    _smoothed = Math.Max(0, raw - Tau + (previous - raw + Tau) * decay);
                }
                return TimeSpan.FromSeconds(Math.Max(0, _smoothed.Value));
            }
        }

        /// <summary>"~1h 25m left" style label with precision that matches how far out the estimate is.</summary>
        public static string Format(TimeSpan? remaining)
        {
            if (remaining is not { } r) return "Estimating time left…";
            double s = r.TotalSeconds;
            if (s < 10) return "< 10s left";
            if (s < 60) return $"~{(int)(Math.Round(s / 5) * 5)}s left";
            if (s < 600)
            {
                int total = (int)(Math.Round(s / 10) * 10);
                return total % 60 == 0 ? $"~{total / 60}m left" : $"~{total / 60}m {total % 60}s left";
            }
            if (s < 3600) return $"~{(int)Math.Round(s / 60)}m left";
            if (s < 86400)
            {
                int minutes = (int)(Math.Round(s / 300) * 5);
                return minutes % 60 == 0 ? $"~{minutes / 60}h left" : $"~{minutes / 60}h {minutes % 60}m left";
            }
            int hours = (int)Math.Round(s / 3600);
            return hours % 24 == 0 ? $"~{hours / 24}d left" : $"~{hours / 24}d {hours % 24}h left";
        }

        // ── internals (caller holds _gate) ──────────────────────────────

        private void Include(Pending p, int sign)
        {
            if (p.Cached) { _pendingCached += sign; return; }
            _pendingUncached += sign;
            _pendingBytes.TryGetValue(p.Extension, out long bytes);
            _pendingBytes[p.Extension] = bytes + sign * p.Bytes;
        }

        private void Tick()
        {
            long now = _clockMs();
            double dt = Math.Max(0, (now - _lastTickMs) / 1000.0);
            _lastTickMs = now;
            if (!_paused) _activeSeconds += dt;
        }

        private double RemainingWork()
        {
            double work = 0;
            foreach (var (ext, bytes) in _pendingBytes)
                if (bytes > 0) work += bytes * RateFor(ext);

            double cachedCost = _cachedDone > 0 ? _cachedWork / _cachedDone : 0.01;
            work += _pendingCached * cachedCost;

            if (_unprofiled > 0)
            {
                // Not sized yet: assume they look like the files finished so far.
                double perFile = _done > 0 ? _workDone / _done
                    : _pendingUncached > 0 ? work / Math.Max(1, _pendingUncached + _pendingCached)
                    : 1;
                work += _unprofiled * perFile;
            }
            return work;
        }

        /// <summary>
        /// Observed worker-seconds per byte for the extension, blended with the prior so one odd
        /// file cannot swing it; the prior itself is rescaled by how the whole scan compares to it.
        /// </summary>
        private double RateFor(string ext)
        {
            double prior = PriorRate(ext) * PriorScale();
            if (prior <= 0) prior = _uncachedBytesDone > 0 ? _workDone / _uncachedBytesDone : 0;
            if (!_rates.TryGetValue(ext, out var rate) || rate.Bytes <= 0) return prior;
            const int pseudoFiles = 2;
            double meanBytes = rate.Bytes / (double)rate.Count;
            return (rate.Work + pseudoFiles * meanBytes * prior) / (rate.Bytes + pseudoFiles * meanBytes);
        }

        /// <summary>Observed/predicted across all finished files: corrects the cost table for this PC.</summary>
        private double PriorScale()
        {
            double observed = _workDone - _cachedWork;
            if (_priorWorkDone <= 0) return 1;
            double pseudo = _priorWorkDone / Math.Max(1, _uncachedDone) * 2;
            return (observed + pseudo) / (_priorWorkDone + pseudo);
        }

        private double PriorRate(string ext) => _priorSecondsPerByte(ext);

        private static string Extension(string path)
        {
            // Cue virtual tracks ("album.flac#CUE5") share their album's format.
            int hash = path.LastIndexOf("#CUE", StringComparison.OrdinalIgnoreCase);
            string real = hash > 0 ? path[..hash] : path;
            try { return Path.GetExtension(real).ToLowerInvariant(); }
            catch (ArgumentException) { return ""; }
        }

        /// <summary>
        /// Worker-seconds per byte from the measured cost table: its seconds per audio-minute for
        /// these settings, over the typical bytes per audio-second of each format.
        /// </summary>
        public static Func<string, double> PriorFromCostTable(IAnalysisSettings settings)
        {
            double perAudioSecond = AnalysisCostTable.Estimate(1, settings, 1, averageTrackMinutes: 1).Duration.TotalSeconds / 60;
            return ext => perAudioSecond / TypicalBytesPerSecond(ext);
        }

        internal static double TypicalBytesPerSecond(string ext) => ext switch
        {
            ".wav" or ".aiff" or ".aif" or ".w64" or ".rf64" => 176_400,   // 16-bit/44.1 kHz stereo PCM
            ".flac" or ".wv" or ".ape" or ".tta" or ".alac" or ".ofr" or ".tak" => 100_000,
            ".dsf" or ".dff" => 705_600,                                  // DSD64 stereo
            ".mp3" or ".m4a" or ".aac" or ".mp4" or ".wma" => 32_000,      // ~256 kbps
            ".ogg" or ".oga" => 24_000,
            ".opus" => 16_000,
            ".mka" or ".mkv" or ".thd" or ".mlp" or ".ac3" or ".eac3" or ".dts" => 80_000,
            _ => 100_000
        };
    }
}
