using AudioQualityChecker.Abstractions;
using NAudio.Wave;

namespace AudioQualityChecker.Services;

public partial class AudioPlayer
{
    private OutputSession? _outputSession;
    private bool _retainOutputOnStop;
    private long _outputGeneration;
    private int _stoppingPlayback;

    private OutputSession? PrepareOutputSession(DecoderResult decoder, IPlaybackSettings settings)
    {
#if CROSS_PLATFORM
        return null;
#else
        if (settings.CrossfadeEnabled || settings.GaplessEnabled
            || Environment.GetEnvironmentVariable("AUDIOAUDITOR_LEGACY_OUTPUT") == "1") return null;
        var format = decoder.Reader?.WaveFormat ?? decoder.SampleChannel?.WaveFormat;
        if (format == null) return null;
        bool largeBuffers = decoder.MfReader != null || decoder.WaveStreamReader != null;
        int latency = format.SampleRate > 48000 || largeBuffers ? 300 : 200;
        int buffers = format.SampleRate > 48000 || largeBuffers ? 4 : 3;
        if (_outputSession?.Compatible(format, latency, buffers) == true) return null;
        // Init opens the device but writes no audio until the dispatcher accepts and starts the track.
        try { return new OutputSession(format, latency, buffers); }
        catch { return null; } // Preserve Play's native-rate and resampling fallbacks.
#endif
    }

    public void BeginTrackReplacement() => _retainOutputOnStop = true;

    private void ReleaseOutputSessionForCrossfade()
    {
        var session = _outputSession;
        _outputSession = null;
        session?.Detach();
    }

    private void StopOutputSession()
    {
        bool retain = _retainOutputOnStop;
        _retainOutputOnStop = false;
        var session = _outputSession;
        if (session == null) return;
        Interlocked.Increment(ref _outputGeneration);
        session.SuppressEvents = true;
        bool stopped = session.Stop();
        if (ReferenceEquals(_waveOut, session.Output)) _waveOut = null;
        if (!retain || !stopped || session.Failed)
        {
            _outputSession = null;
            session.Dispose();
        }
    }

    private bool TryStartOutputSession(IWaveProvider source, int latency, int buffers)
    {
#if CROSS_PLATFORM
        return false;
#else
        bool eligible = OutputOverride == null && !_currentPlaybackSettings.CrossfadeEnabled && !_currentPlaybackSettings.GaplessEnabled
            && Environment.GetEnvironmentVariable("AUDIOAUDITOR_LEGACY_OUTPUT") != "1";
        var session = _outputSession;
        if (!eligible || (session != null && !session.Compatible(source.WaveFormat, latency, buffers)))
        {
            _outputSession = null; session?.Dispose(); session = null;
        }
        if (!eligible) return false;
        try
        {
            if (session == null)
            {
                session = new OutputSession(source.WaveFormat, latency, buffers);
                _outputSession = session;
            }
            else PlaybackStartupTrace.Mark("device-reused");
            long generation = Interlocked.Increment(ref _outputGeneration);
            var active = session;
            _waveOut = session.Output;
            session.Start(source, args =>
            {
                lock (_readerLock)
                {
                    if (generation != Volatile.Read(ref _outputGeneration) || !ReferenceEquals(_outputSession, active)) return;
                    OnPlaybackStopped(active.Output, args);
                }
            });
            PlaybackStartupTrace.Mark("device-play-returned");
            return true;
        }
        catch
        {
            _outputSession = null; session?.Dispose(); _waveOut = null;
            return false;
        }
#endif
    }

    internal sealed class OutputSession : IDisposable
    {
        private readonly ReplaceableProvider _provider;
        private readonly ManualResetEventSlim _stopped = new(true);
        private readonly int _latency, _buffers;
        private readonly string? _deviceId;
        private Action<StoppedEventArgs>? _onStopped;
        private bool _disposed;
        internal readonly WaveOutEvent Output;
        internal volatile bool SuppressEvents = true;
        internal bool Failed { get; private set; }

        internal OutputSession(WaveFormat format, int latency, int buffers)
        {
            _provider = new(format); _latency = latency; _buffers = buffers;
            _deviceId = DefaultDeviceId();
            var context = SynchronizationContext.Current;
            try
            {
                // Stop waits for driver completion, so that callback must never depend on the UI dispatcher.
                SynchronizationContext.SetSynchronizationContext(null);
                Output = new WaveOutEvent { DesiredLatency = latency, NumberOfBuffers = buffers };
            }
            finally { SynchronizationContext.SetSynchronizationContext(context); }
            Output.PlaybackStopped += Stopped;
            try
            {
                PlaybackStartupTrace.Mark("device-init-begin", $"{format}; latency={latency}; buffers={buffers}; device={Output.DeviceNumber}");
                Output.Init(_provider);
                PlaybackStartupTrace.Mark("device-init-end");
            }
            catch { Dispose(); throw; }
        }

        internal bool Compatible(WaveFormat format, int latency, int buffers) => !Failed && !_disposed
            && _latency == latency && _buffers == buffers && _provider.WaveFormat.Equals(format)
            && _deviceId != null && _deviceId == DefaultDeviceId();

        private static string? DefaultDeviceId()
        {
            if (!OperatingSystem.IsWindows()) return null;
            try
            {
                using var devices = new NAudio.CoreAudioApi.MMDeviceEnumerator();
                using var device = devices.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Console);
                return device.ID;
            }
            catch { return null; }
        }

        internal void Start(IWaveProvider source, Action<StoppedEventArgs> onStopped)
        {
            if (!_stopped.IsSet) throw new InvalidOperationException("Previous output is still stopping.");
            _provider.Source = source; _onStopped = onStopped;
            SuppressEvents = false; _stopped.Reset();
            Output.Play();
        }

        private void Stopped(object? sender, StoppedEventArgs args)
        {
            var handler = SuppressEvents ? null : _onStopped;
            if (args.Exception != null) Failed = true;
            _stopped.Set();
            handler?.Invoke(args);
        }

        internal bool Stop()
        {
            SuppressEvents = true;
            try { Output.Stop(); }
            catch { Failed = true; return false; }
            bool stopped = _stopped.Wait(TimeSpan.FromSeconds(2));
            if (stopped) _provider.Source = null;
            return stopped;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true; SuppressEvents = true;
            try { Output.Stop(); } catch { }
            Output.PlaybackStopped -= Stopped;
            try { Output.Dispose(); } catch { }
            if (_stopped.IsSet) _stopped.Dispose();
        }

        internal void Detach()
        {
            SuppressEvents = true;
            Output.PlaybackStopped -= Stopped;
        }
    }

    internal sealed class ReplaceableProvider(WaveFormat format) : IWaveProvider
    {
        private IWaveProvider? _source;
        public WaveFormat WaveFormat => format;
        internal IWaveProvider? Source { get => Volatile.Read(ref _source); set => Volatile.Write(ref _source, value); }
        public int Read(byte[] buffer, int offset, int count) => Source?.Read(buffer, offset, count) ?? 0;
    }
}
