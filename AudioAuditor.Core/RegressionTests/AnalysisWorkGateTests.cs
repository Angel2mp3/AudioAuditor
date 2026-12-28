using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

// The private suite also links these tests. PauseEvent is shared by every analyzer in the process.
[CollectionDefinition("Analyzer pause state", DisableParallelization = true)]
public sealed class AnalyzerPauseCollection { }

[Collection("Analyzer pause state")]
public sealed class AnalysisWorkGateTests
{
    [Fact]
    public async Task AbandonedDecoderRetainsItsSlotUntilItFinishes()
    {
        var gate = new AnalysisWorkGate();
        using var cancel = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifetime = TimeSpan.FromSeconds(10);
        Task<int> first = gate.RunAsync(_ =>
        {
            started.SetResult();
            finish.Task.GetAwaiter().GetResult();
            return 1;
        }, 1, lifetime, cancel.Token);

        try
        {
            await started.Task.WaitAsync(lifetime);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            int launches = 0;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                gate.RunAsync(_ => Interlocked.Increment(ref launches), 1, TimeSpan.FromMilliseconds(100), default));
            Assert.Equal(0, launches);
        }
        finally { finish.TrySetResult(); }
        Assert.Equal(2, await gate.RunAsync(_ => 2, 1, lifetime, default));
    }

    [Fact]
    public async Task PausedTimeDoesNotCountTowardTheBudget()
    {
        using var pause = new ManualResetEventSlim(true);
        var previous = AudioAnalyzer.PauseEvent;
        AudioAnalyzer.PauseEvent = pause;
        try
        {
            var gate = new AnalysisWorkGate();
            var budget = TimeSpan.FromMilliseconds(600);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pause.Reset();
            Task<int> work = gate.RunAsync(token =>
            {
                started.SetResult();
                AudioAnalyzer.WaitIfPaused(token);
                return 1;
            }, 1, budget, default);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(budget * 4);
            Assert.False(work.IsCompleted);
            pause.Set();
            Assert.Equal(1, await work.WaitAsync(TimeSpan.FromSeconds(10)));

            // Work that never finishes still runs out of time once the scan is running.
            using var finish = new ManualResetEventSlim();
            try
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    gate.RunAsync(_ => { finish.Wait(); return 1; }, 1, budget, default).WaitAsync(TimeSpan.FromSeconds(10)));
            }
            finally { finish.Set(); }

            // Cancelling works while paused.
            pause.Reset();
            using var cancel = new CancellationTokenSource(100);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                gate.RunAsync(token => { AudioAnalyzer.WaitIfPaused(token); return 1; }, 1, budget, cancel.Token).WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally { pause.Set(); AudioAnalyzer.PauseEvent = previous; }
    }
}
