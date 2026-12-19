using System.Diagnostics;
using System.Text;
using AudioAuditor.TrueHd.Decoder;
namespace AudioAuditor.TrueHd.Worker;

public sealed record WorkerLimits(TimeSpan Timeout, long MaximumWorkingSetBytes, TimeSpan? CancellationGrace = null);
public sealed class WorkerException(string message) : IOException(message);
public sealed class WorkerLimitException(string message) : IOException(message);

public sealed class WorkerClient(string workerAssemblyPath)
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, Process> ActiveProcesses = new();
    static WorkerClient()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            foreach (var process in ActiveProcesses.Values)
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
        };
    }
    public Task<WorkerCompletion> RunAsync(WorkerRequest request, WorkerLimits limits,
        Func<WorkerMessage, CancellationToken, ValueTask>? onMessage = null, CancellationToken cancellationToken = default)
        => RunWithParsedMessagesAsync(request, limits,
            onMessage == null ? null : (message, _, token) => onMessage(message, token), cancellationToken);

    public async Task<WorkerCompletion> RunWithParsedMessagesAsync(WorkerRequest request, WorkerLimits limits,
        Func<WorkerMessage, PcmBlock?, CancellationToken, ValueTask>? onMessage, CancellationToken cancellationToken = default)
    {
        if (limits.Timeout <= TimeSpan.Zero || limits.Timeout.TotalMilliseconds > uint.MaxValue - 1 || limits.MaximumWorkingSetBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(limits));
        TimeSpan grace = limits.CancellationGrace ?? TimeSpan.FromSeconds(2);
        if (grace <= TimeSpan.Zero || grace > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(limits));
        cancellationToken.ThrowIfCancellationRequested();
        bool assembly = Path.GetExtension(workerAssemblyPath).Equals(".dll", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(assembly ? "dotnet" : Path.GetFullPath(workerAssemblyPath)) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        if (assembly) start.ArgumentList.Add(Path.GetFullPath(workerAssemblyPath));
        start.ArgumentList.Add("serve");
        using var process = Process.Start(start) ?? throw new WorkerException("Unable to start the TrueHD worker.");
        ActiveProcesses.TryAdd(process.Id, process);
        using var timeout = new CancellationTokenSource(limits.Timeout);
        using var memory = new CancellationTokenSource();
        using var completed = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token, memory.Token);
        var stderr = DrainStderrAsync(process.StandardError, completed.Token);
        var monitor = MonitorMemoryAsync(process, limits.MaximumWorkingSetBytes, memory, completed.Token);
        bool success = false;
        try
        {
            await WorkerProtocol.WriteJsonAsync(process.StandardInput.BaseStream, MessageKind.Request, request, linked.Token);
            WorkerCompletion? result = null;
            while (await WorkerProtocol.ReadAsync(process.StandardOutput.BaseStream, linked.Token) is { } message)
            {
                if (message.Kind == MessageKind.Failure) { var failure = message.Json<WorkerFailure>(); throw new WorkerException(failure.Code + ": " + failure.Message); }
                if (message.Kind == MessageKind.Completed) { result = message.Json<WorkerCompletion>(); break; }
                if (message.Kind is MessageKind.Request or MessageKind.Cancel) throw new InvalidDataException("Unexpected worker response.");
                var pcm = message.Kind == MessageKind.Pcm ? message.ReadPcm() : null;
                if (onMessage != null) await onMessage(message, pcm, linked.Token);
            }
            if (result != null && (request.Operation == WorkerOperation.Probe ? result.Probe == null || result.Verification != null : result.Verification == null || result.Probe != null))
                throw new InvalidDataException("Worker result does not match its requested operation.");
            process.StandardInput.Close();
            await process.WaitForExitAsync(linked.Token);
            if (result == null || process.ExitCode != 0) throw new WorkerException("Worker exited without a complete result. " + await stderr);
            success = true; return result;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException)
        {
            if (memory.IsCancellationRequested) throw new WorkerLimitException("Worker memory limit exceeded.");
            if (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested) throw new WorkerLimitException("Worker time limit exceeded.");
            cancellationToken.ThrowIfCancellationRequested(); throw;
        }
        finally
        {
            if (!success) await StopAsync(process, grace);
            ActiveProcesses.TryRemove(process.Id, out _);
            completed.Cancel();
            try { await monitor; } catch (OperationCanceledException) { }
            try { await stderr; } catch (OperationCanceledException) { }
        }
    }
    private static async Task MonitorMemoryAsync(Process process, long limit, CancellationTokenSource exceeded, CancellationToken cancellationToken)
    {
        try
        {
            while (!process.HasExited)
            {
                process.Refresh();
                if (process.WorkingSet64 > limit) { exceeded.Cancel(); return; }
                await Task.Delay(50, cancellationToken);
            }
        }
        catch (InvalidOperationException) { }
    }
    private static async Task<string> DrainStderrAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        char[] buffer = new char[1024]; var result = new StringBuilder();
        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0) break;
            if (result.Length < 8192) result.Append(buffer, 0, Math.Min(read, 8192 - result.Length));
        }
        return result.ToString();
    }
    private static async Task StopAsync(Process process, TimeSpan grace)
    {
        if (process.HasExited) return;
        using var cancellation = new CancellationTokenSource(grace);
        try
        {
            await WorkerProtocol.WriteAsync(process.StandardInput.BaseStream, MessageKind.Cancel, ReadOnlyMemory<byte>.Empty, cancellation.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(cancellation.Token);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }
}
