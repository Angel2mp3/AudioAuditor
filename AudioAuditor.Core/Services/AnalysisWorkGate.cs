using System.Diagnostics;
using System.Text.Json;

namespace AudioQualityChecker.Services;

/// <summary>Limits physical analysis work even if a caller has already timed out.</summary>
public sealed class AnalysisWorkGate
{
    private readonly object _sync = new();
    private TaskCompletionSource? _slotReleased;
    private int _running;
    private static readonly object TraceLock = new();
    private static readonly TimeSpan BudgetSlice = TimeSpan.FromMilliseconds(250);
    private static long _nextWorkId;
    private readonly string? _traceFile = Environment.GetEnvironmentVariable("AUDIOAUDITOR_DECODER_TRACE_FILE");

    public Task<T> RunAsync<T>(Func<CancellationToken, T> analyze, int capacity,
        TimeSpan timeout, CancellationToken cancellationToken)
        => RunAsync(analyze, capacity, timeout, cancellationToken, null);

    public async Task<T> RunAsync<T>(Func<CancellationToken, T> analyze, int capacity,
        TimeSpan timeout, CancellationToken cancellationToken, string? extension)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var finished = new CancellationTokenSource();
        Task clock = Task.CompletedTask;
        Task<T>? work = null;
        long workId = _traceFile == null ? 0 : Interlocked.Increment(ref _nextWorkId);
        long start = _traceFile == null ? 0 : Stopwatch.GetTimestamp();
        try
        {
            clock = SpendBudgetAsync(budget, timeout, finished.Token);
            CancellationToken token = budget.Token;
            await ReserveAsync(capacity, token).ConfigureAwait(false);
            work = Task.Run(() =>
            {
                try
                {
                    Trace("started", workId, start, extension);
                    token.ThrowIfCancellationRequested();
                    return analyze(token);
                }
                finally
                {
                    Release();
                    Trace("exited", workId, start, extension);
                }
            });
            return await work.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            Trace(cancellationToken.IsCancellationRequested ? "cancelled" : work == null ? "queue-timeout" : "timeout",
                workId, start, extension);
            throw;
        }
        finally
        {
            finished.Cancel();
            // The native decoder can still be unwinding after the caller returns.
            _ = Task.WhenAll(clock, work ?? Task.CompletedTask).ContinueWith(completed =>
            {
                _ = completed.Exception;
                _ = work?.Exception;
                budget.Dispose();
                finished.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Cancels <paramref name="budget"/> once <paramref name="remaining"/> has been spent. Time while the
    /// scan is paused is free, so a long pause cannot time out the files that were being read.
    /// </summary>
    private static async Task SpendBudgetAsync(CancellationTokenSource budget, TimeSpan remaining, CancellationToken finished)
    {
        while (remaining > TimeSpan.Zero)
        {
            bool paused = AudioAnalyzer.PauseEvent is { IsSet: false };
            long start = Stopwatch.GetTimestamp();
            await Task.Delay(remaining < BudgetSlice ? remaining : BudgetSlice, finished)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (finished.IsCancellationRequested) return;
            if (!paused && AudioAnalyzer.PauseEvent is not { IsSet: false }) remaining -= Stopwatch.GetElapsedTime(start);
        }
        budget.Cancel();
    }

    private void Trace(string outcome, long id, long start, string? extension)
    {
        if (string.IsNullOrWhiteSpace(_traceFile)) return;
        try
        {
            using var process = Process.GetCurrentProcess();
            string line = JsonSerializer.Serialize(new
            {
                timeUtc = DateTime.UtcNow,
                outcome,
                id,
                extension,
                elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                outstanding = Volatile.Read(ref _running),
                handles = process.HandleCount
            });
            lock (TraceLock) File.AppendAllText(_traceFile, line + "\n");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or NotSupportedException or ArgumentException or System.ComponentModel.Win32Exception) { }
    }

    private async Task ReserveAsync(int capacity, CancellationToken token)
    {
        while (true)
        {
            Task released;
            lock (_sync)
            {
                token.ThrowIfCancellationRequested();
                if (_running < capacity)
                {
                    _running++;
                    return;
                }
                released = (_slotReleased ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await released.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private void Release()
    {
        lock (_sync)
        {
            _running--;
            _slotReleased?.TrySetResult();
            _slotReleased = null;
        }
    }
}
