using System.Diagnostics;
using System.Text;

namespace AudioQualityChecker.Services;

internal static class ExternalMediaTool
{
    internal static async Task<string> RunAsync(string executable, IEnumerable<string> arguments,
        TimeSpan timeout, CancellationToken cancellationToken, Action<Process>? started = null, bool failOnErrorOutput = false)
    {
        using var deadline = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("Unable to start the media tool.");
        using var kill = linked.Token.Register(() => { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
        started?.Invoke(process);
        var output = ReadBoundedAsync(process.StandardOutput, 4 * 1024 * 1024, linked.Token);
        var errors = ReadBoundedAsync(process.StandardError, 8192, linked.Token);
        try
        {
            await Task.WhenAll(output, errors, process.WaitForExitAsync(linked.Token)).ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException((await errors).Trim() is { Length: > 0 } text ? text : "The media tool failed.");
            // Keep the tool's own words: integrity verification classifies damage from them.
            if (failOnErrorOutput && (await errors).Trim() is { Length: > 0 } reported)
                throw new IOException("The media probe reported invalid or incomplete data: " + reported);
            return await output;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new IOException("The media tool exceeded its time limit."); }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader input, int limit, CancellationToken token)
    {
        var result = new StringBuilder(); char[] buffer = new char[4096];
        while (true)
        {
            int read = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (read == 0) return result.ToString();
            if (result.Length < limit) result.Append(buffer, 0, Math.Min(read, limit - result.Length));
        }
    }
}
