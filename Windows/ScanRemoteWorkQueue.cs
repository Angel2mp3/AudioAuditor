using System;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AudioQualityChecker.Models;

namespace AudioQualityChecker;

// Only worker tasks are created; pending files occupy queue records, not suspended tasks.
internal sealed class ScanRemoteWorkQueue
{
    private readonly Channel<Func<Task>> _jobs = Channel.CreateUnbounded<Func<Task>>();
    public Task Completion { get; }

    public ScanRemoteWorkQueue(int workers, CancellationToken ct, Action<Exception> onError)
    {
        Completion = Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
        {
            await foreach (var job in _jobs.Reader.ReadAllAsync(ct))
            {
                ct.ThrowIfCancellationRequested();
                try { await job(); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { onError(ex); }
            }
        }, ct)));
    }

    public void Enqueue(Func<Task> job)
    {
        if (!_jobs.Writer.TryWrite(job)) throw new InvalidOperationException("Remote queue is closed.");
    }

    public void Complete() => _jobs.Writer.TryComplete();

    // The caller dispatches this operation to the UI thread before touching a published row.
    public static bool ApplyResult(AudioFileInfo row, AiDetectionReport report,
        int generation, int currentGeneration, CancellationToken ct)
    {
        if (generation != currentGeneration || ct.IsCancellationRequested) return false;
        foreach (var record in report.Evidence) row.AiEvidenceReport.Replace(record);
        row.NotifyAiEvidenceChanged();
        return true;
    }
}
