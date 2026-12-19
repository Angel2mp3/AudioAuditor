using System.Numerics;
using System.Threading.Channels;
using AudioQualityChecker.Models;

namespace AudioQualityChecker;

// The grid already retains every result. Pending work adds one compact record per row, not a
// closure/task per provider. Only the fixed feeders wait for bounded execution-channel space.
internal sealed class ScanRemoteScheduler
{
    internal const int ChannelCapacity = 128;
    private readonly object _gate = new();
    private readonly List<Row?> _rows = new();
    private const int ProviderCount = 4;
    private readonly int[] _next = new int[ProviderCount];
    private readonly int[] _pending = new int[ProviderCount];
    private readonly SemaphoreSlim[] _changed = Enumerable.Range(0, ProviderCount).Select(_ => new SemaphoreSlim(0, 1)).ToArray();
    private readonly Channel<Row>[] _channels = Enumerable.Range(0, ProviderCount).Select(_ =>
        Channel.CreateBounded<Row>(new BoundedChannelOptions(ChannelCapacity) { SingleWriter = true, FullMode = BoundedChannelFullMode.Wait })).ToArray();
    private readonly CancellationTokenSource _shutdown;
    private readonly CancellationToken _ct;
    private readonly Action<Exception> _onError;
    private readonly Func<Row, Task>? _cancelPending;
    internal Task Completion { get; }
    internal int Pending(int provider) => Volatile.Read(ref _pending[provider]);
    internal int Queued(int provider) => _channels[provider].Reader.Count;

    internal sealed class Batch(Func<Row, int, CancellationToken, Task> run, Func<Row, Task> finish)
    {
        private int _remaining = 1;
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Completion => _done.Task;
        internal void Add() => Interlocked.Increment(ref _remaining);
        internal void Seal() { if (Interlocked.Decrement(ref _remaining) == 0) _done.TrySetResult(); }
        internal Task Run(Row row, int provider, CancellationToken ct) => run(row, provider, ct);
        internal async Task Finish(Row row)
        {
            try { await finish(row); }
            finally { Seal(); }
        }
    }

    internal sealed class Row(AudioFileInfo file, Batch batch, int providers, bool cacheable,
        long size, DateTime written, bool hasStamp, IDisposable? neuralProtection = null)
    {
        internal readonly AudioFileInfo File = file;
        internal readonly string SourcePath = file.FilePath;
        internal readonly Batch Batch = batch;
        internal readonly int Providers = providers;
        internal readonly long Size = size;
        internal readonly DateTime Written = written;
        internal readonly bool HasStamp = hasStamp;
        internal bool Cacheable = cacheable;
        internal int Remaining = BitOperations.PopCount((uint)providers);
        internal int Index;
        private IDisposable? _neuralProtection = neuralProtection;
        internal void ReleaseNeuralProtection() => Interlocked.Exchange(ref _neuralProtection, null)?.Dispose();

        internal bool SourceUnchanged()
        {
            if (!HasStamp) return false;
            try
            {
                var stat = new System.IO.FileInfo(SourcePath);
                return stat.Exists && stat.Length == Size && stat.LastWriteTimeUtc == Written;
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { return false; }
        }
    }

    internal ScanRemoteScheduler(CancellationToken ct, Action<Exception> onError, Func<Row, Task>? cancelPending = null)
    {
        _shutdown = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ct = _shutdown.Token;
        _onError = onError;
        _cancelPending = cancelPending;
        var tasks = new List<Task>();
        for (int provider = 0; provider < ProviderCount; provider++)
        {
            int selected = provider;
            tasks.Add(Task.Run(() => Feed(selected)));
            for (int worker = 0; worker < (provider == 0 ? 3 : 1); worker++)
                tasks.Add(Task.Run(() => Work(selected)));
        }
        Completion = FinishScheduler(tasks);
    }

    internal void Register(Row row)
    {
        if (row.Providers == 0) throw new ArgumentException("At least one provider is required.", nameof(row));
        lock (_gate)
        {
            _ct.ThrowIfCancellationRequested();
            row.Batch.Add();
            row.Index = _rows.Count;
            _rows.Add(row);
            for (int provider = 0; provider < ProviderCount; provider++)
            {
                if ((row.Providers & (1 << provider)) == 0) continue;
                Interlocked.Increment(ref _pending[provider]);
                if (_changed[provider].CurrentCount == 0) _changed[provider].Release();
            }
        }
    }

    internal void Stop()
    {
        lock (_gate)
        {
            if (!_ct.IsCancellationRequested) _shutdown.Cancel();
        }
    }

    private async Task Feed(int provider)
    {
        try
        {
            while (true)
            {
                _ct.ThrowIfCancellationRequested();
                Row? row = null;
                lock (_gate)
                {
                    while (_next[provider] < _rows.Count)
                    {
                        var candidate = _rows[_next[provider]++];
                        if (candidate == null || (candidate.Providers & (1 << provider)) == 0) continue;
                        row = candidate;
                        break;
                    }
                }
                if (row == null) await _changed[provider].WaitAsync(_ct);
                else await _channels[provider].Writer.WriteAsync(row, _ct);
            }
        }
        finally { _channels[provider].Writer.TryComplete(); }
    }

    private async Task Work(int provider)
    {
        await foreach (var row in _channels[provider].Reader.ReadAllAsync(_ct))
        {
            try { await row.Batch.Run(row, provider, _ct); }
            catch (OperationCanceledException) when (_ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { row.Cacheable = false; _onError(ex); }
            finally
            {
                if (provider == 3) row.ReleaseNeuralProtection();
                if (_ct.IsCancellationRequested && _cancelPending != null)
                    try { await _cancelPending(row); }
                    catch (Exception ex) { _onError(ex); }
                Interlocked.Decrement(ref _pending[provider]);
                if (Interlocked.Decrement(ref row.Remaining) == 0)
                {
                    try { await row.Batch.Finish(row); }
                    catch (Exception ex) { _onError(ex); }
                    finally { lock (_gate) _rows[row.Index] = null; }
                }
            }
        }
    }

    private async Task FinishScheduler(List<Task> tasks)
    {
        try { await Task.WhenAll(tasks); }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested) { }
        finally
        {
            Row[] unfinished;
            lock (_gate)
            {
                unfinished = _rows.OfType<Row>().ToArray();
                foreach (var row in _rows) row?.ReleaseNeuralProtection();
                _rows.Clear();
                Array.Clear(_pending);
                foreach (var channel in _channels) while (channel.Reader.TryRead(out _)) { }
                foreach (var signal in _changed) signal.Dispose();
                _shutdown.Dispose();
            }
            if (_cancelPending != null)
                foreach (var row in unfinished)
                    try { await _cancelPending(row); }
                    catch (Exception ex) { _onError(ex); }
        }
    }
}
