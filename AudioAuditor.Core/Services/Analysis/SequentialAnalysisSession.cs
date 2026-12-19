using AudioQualityChecker.Models;
using NAudio.Wave;

namespace AudioQualityChecker.Services.Analysis;

internal sealed class SequentialAnalysisSession : ISampleProvider, IDisposable
{
    private readonly ISampleProvider _source;
    private readonly IDisposable _owner;
    private readonly long _expectedFrames;
    private readonly bool _exactLength;
    private readonly CancellationToken _token;
    private readonly Action<CancellationToken> _checkpoint;
    private readonly IReadOnlyList<IFullFileAnalysisContributor> _contributors;
    private readonly SampleWindowCollector _spectral, _optimizer;
    private readonly AudioAnalyzer.PhaseTotals? _timings;
    private readonly float[] _buffer, _maxAbs;
    private bool _ended, _disposed;
    private Exception? _failure;
    internal long FramesRead { get; private set; }

    internal SequentialAnalysisSession(ISampleProvider source, IDisposable owner, long expectedFrames, IReadOnlyList<IFullFileAnalysisContributor> contributors, SampleWindowCollector spectral, SampleWindowCollector optimizer, bool needsMaxima, Action<CancellationToken> checkpoint, CancellationToken token, bool exactLength = true, AudioAnalyzer.PhaseTotals? timings = null)
    {
        _source = source;
        _owner = owner;
        _expectedFrames = expectedFrames;
        _exactLength = exactLength;
        _contributors = contributors;
        _spectral = spectral;
        _optimizer = optimizer;
        _checkpoint = checkpoint;
        _token = token;
        _timings = timings;
        _buffer = new float[4096 * WaveFormat.Channels];
        _maxAbs = needsMaxima ? new float[4096] : [];
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (offset > buffer.Length - count || count % WaveFormat.Channels != 0)
            throw new ArgumentException("Analysis reads must contain complete sample frames.");
        return ReadCore(buffer, offset, count);
    }

    private int ReadCore(float[]? output, int offset, int count)
    {
        if (_failure != null)
            throw new InvalidDataException("Sequential decoding failed.", _failure);
        int copied = 0;
        try
        {
            while (copied < count && !_ended)
            {
                using (_timings?.Measure(4))
                    _checkpoint(_token);
                int wanted = Math.Min(_buffer.Length, count - copied), available = 0;
                while (available < wanted)
                {
                    _token.ThrowIfCancellationRequested();
                    int read;
                    using (_timings?.Measure(0))
                        read = _source.Read(_buffer, available, wanted - available);
                    _token.ThrowIfCancellationRequested();
                    if (read < 0 || read > wanted - available)
                        throw new InvalidDataException("Invalid decoder read count.");
                    if (read == 0)
                    {
                        _ended = true;
                        break;
                    }

                    available += read;
                }

                if (available == 0) break;
                int channels = WaveFormat.Channels, frames = available / channels;
                if (available % channels != 0)
                    throw new InvalidDataException("Incomplete final sample frame.");
                using (_timings?.Measure(6))
                    for (int i = 0; i < available; i++)
                        if (!float.IsFinite(_buffer[i]))
                            throw new InvalidDataException("Non-finite decoded sample.");
                if (_exactLength && FramesRead + frames > _expectedFrames)
                    throw new InvalidDataException("Decoded audio exceeds its declared length.");
                if (_maxAbs.Length > 0)
                {
                    using var measurement = _timings?.Measure(1);
                    for (int i = 0; i < frames; i++)
                    {
                        float maximum = 0;
                        for (int ch = 0; ch < channels; ch++)
                            maximum = Math.Max(maximum, Math.Abs(_buffer[i * channels + ch]));
                        _maxAbs[i] = maximum;
                    }
                }

                for (int i = 0; i < _contributors.Count; i++)
                {
                    using var measurement = _timings?.Measure(i + 8);
                    _contributors[i].ProcessBlock(_buffer, _maxAbs, frames, channels);
                }
                using (_timings?.Measure(2))
                    _spectral.Process(_buffer, frames);
                using (_timings?.Measure(3))
                    _optimizer.Process(_buffer, frames);
                FramesRead += frames;
                if (output != null)
                {
                    using (_timings?.Measure(5))
                        Array.Copy(_buffer, 0, output, offset + copied, available);
                }
                copied += available;
            }

            return copied;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _failure = ex;
            throw;
        }
    }

    internal void Finish(AudioFileInfo measurements)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        while (ReadCore(null, 0, _buffer.Length) > 0)
        {
        }

        _token.ThrowIfCancellationRequested();
        // MP3 duration schedules the existing windows; EOF defines full-file coverage.
        // WAV and FLAC additionally require their exact frame count.
        if ((_exactLength && FramesRead != _expectedFrames) || !_spectral.Complete || !_optimizer.Complete)
            throw new InvalidDataException("Decoded audio ended before all analysis windows were read.");
        for (int i = 0; i < _contributors.Count; i++)
        {
            using var measurement = _timings?.Measure(i + 8);
            _contributors[i].Complete(measurements);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _owner.Dispose();
    }
}
