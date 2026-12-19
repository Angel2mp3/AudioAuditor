using System.Runtime.InteropServices;
using NAudio.Wave;

namespace AudioQualityChecker.Services;

internal interface IPlaybackPcmDecoder : IDisposable
{
    WaveFormat WaveFormat { get; }
    long SampleFrames { get; }
    int Read(float[] samples, CancellationToken cancellation);
    void Seek(long sampleFrame, CancellationToken cancellation);
}

/// <summary>A bounded playback buffer. Its worker exclusively owns the compressed decoder.</summary>
public sealed class ProgressivePlaybackStream : WaveStream
{
    private readonly IPlaybackPcmDecoder _decoder;
    private readonly object _gate;
    private readonly byte[] _buffer;
    private readonly CancellationTokenSource _lifetime;
    private CancellationTokenSource _decodeCancellation;
    private readonly Task _worker;
    private readonly int _primeBytes;
    private int _head, _tail, _count, _generation;
    private long _position, _seekTarget;
    private bool _seekPending, _interruptRead, _eof, _ready, _disposed;
    private Exception? _failure;
    internal long DecodedFrames { get; private set; }
    internal int BufferCapacity => _buffer.Length;

    internal ProgressivePlaybackStream(IPlaybackPcmDecoder decoder, CancellationToken cancellation)
    {
        _decoder = decoder;
        try
        {
            _gate = new object();
            WaveFormat = decoder.WaveFormat;
            Length = checked(decoder.SampleFrames * WaveFormat.BlockAlign);
            _buffer = new byte[checked(WaveFormat.AverageBytesPerSecond * 2)];
            _primeBytes = (int)Math.Min(Length, WaveFormat.AverageBytesPerSecond / 4);
            _lifetime = new CancellationTokenSource();
            _decodeCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _worker = Task.Factory.StartNew(Produce, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch
        {
            _decodeCancellation?.Dispose();
            _lifetime?.Dispose();
            decoder.Dispose();
            throw;
        }
        try
        {
            using var registration = cancellation.Register(Cancel);
            lock (_gate)
            {
                while (!_ready && _failure == null && !_lifetime.IsCancellationRequested) Monitor.Wait(_gate);
                cancellation.ThrowIfCancellationRequested();
                ThrowFailure();
            }
        }
        catch { Dispose(); throw; }
    }

    public override WaveFormat WaveFormat { get; }
    public override long Length { get; }
    public override long Position
    {
        get { lock (_gate) return _position; }
        set
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _position = Math.Clamp(value, 0, Length) / WaveFormat.BlockAlign * WaveFormat.BlockAlign;
                _seekTarget = _position / WaveFormat.BlockAlign;
                _generation++;
                _seekPending = true; _interruptRead = false; _eof = false;
                _count = _head = _tail = 0;
                _decodeCancellation.Cancel();
                Monitor.PulseAll(_gate);
            }
        }
    }

    // Wake a Read holding AudioPlayer's reader lock before Seek attempts to acquire that lock.
    public void PrepareSeek()
    {
        lock (_gate)
        {
            if (_disposed || _lifetime.IsCancellationRequested) return;
            _interruptRead = true; _decodeCancellation.Cancel(); Monitor.PulseAll(_gate);
        }
    }

    public void Cancel()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _lifetime.Cancel(); _decodeCancellation.Cancel(); Monitor.PulseAll(_gate);
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (offset > buffer.Length - count) throw new ArgumentException("Buffer range is invalid.");
        count -= count % WaveFormat.BlockAlign;
        if (count == 0) return 0;
        lock (_gate)
        {
            // Large reads must drain a partial buffer before the producer runs out of room.
            while (_count < Math.Min(count, _buffer.Length / 2) && !_eof && _failure == null && !_lifetime.IsCancellationRequested && !_interruptRead)
                Monitor.Wait(_gate);
            if (_lifetime.IsCancellationRequested) return 0;
            ThrowFailure();
            if (_interruptRead) { Array.Clear(buffer, offset, count); return count; }
            int read = Math.Min(count, _count);
            int first = Math.Min(read, _buffer.Length - _head);
            Buffer.BlockCopy(_buffer, _head, buffer, offset, first);
            Buffer.BlockCopy(_buffer, 0, buffer, offset + first, read - first);
            _head = (_head + read) % _buffer.Length;
            _count -= read; _position += read;
            Monitor.PulseAll(_gate);
            return read;
        }
    }

    private void Produce()
    {
        try
        {
            var samples = new float[checked(Math.Max(1, WaveFormat.SampleRate / 50) * WaveFormat.Channels)];
            while (true)
            {
                int generation;
                long? seek;
                CancellationToken cancellation;
                lock (_gate)
                {
                    while (!_lifetime.IsCancellationRequested && !_seekPending
                        && (_interruptRead || _eof || _buffer.Length - _count < samples.Length * sizeof(float))) Monitor.Wait(_gate);
                    if (_lifetime.IsCancellationRequested) return;
                    seek = _seekPending ? _seekTarget : null;
                    _seekPending = false;
                    if (_decodeCancellation.IsCancellationRequested)
                    {
                        _decodeCancellation.Dispose();
                        _decodeCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                    }
                    cancellation = _decodeCancellation.Token;
                    generation = _generation;
                }
                try
                {
                    if (seek is { } target) _decoder.Seek(target, cancellation);
                    int read = _decoder.Read(samples, cancellation);
                    lock (_gate)
                    {
                        if (generation != _generation || cancellation.IsCancellationRequested) continue;
                        if (read == 0) _eof = true;
                        else
                        {
                            var bytes = MemoryMarshal.AsBytes(samples.AsSpan(0, read));
                            int first = Math.Min(bytes.Length, _buffer.Length - _tail);
                            bytes[..first].CopyTo(_buffer.AsSpan(_tail));
                            bytes[first..].CopyTo(_buffer);
                            _tail = (_tail + bytes.Length) % _buffer.Length;
                            _count += bytes.Length;
                            DecodedFrames += read / WaveFormat.Channels;
                        }
                        if (_count >= _primeBytes || _eof) _ready = true;
                        Monitor.PulseAll(_gate);
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            }
        }
        catch (Exception ex) { lock (_gate) { _failure = ex; Monitor.PulseAll(_gate); } }
        finally { _decoder.Dispose(); }
    }

    private void ThrowFailure()
    {
        if (_failure != null) throw new IOException("Audio decoding failed.", _failure);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Cancel();
            lock (_gate) { if (_disposed) return; _disposed = true; }
            _worker.GetAwaiter().GetResult();
            _decodeCancellation.Dispose(); _lifetime.Dispose();
        }
        base.Dispose(disposing);
    }
}
