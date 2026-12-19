using System.Diagnostics;
using System.Text;

namespace AudioQualityChecker.Services;

public static partial class C2paProvenanceDetector
{
    private const int MaxToolOutputChars = 4 * 1024 * 1024;
    private const long MaxToolWorkingSetBytes = 512L * 1024 * 1024;
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(30);
    private static async Task<ToolResult> RunToolAsync(
        ToolIdentity tool,
        string filePath,
        CancellationToken cancellationToken)
    {
        if (tool.NativeSha256 is { } nativeHash) return await RunNativeToolAsync(tool, filePath, nativeHash, cancellationToken).ConfigureAwait(false);
        if (!VerifyPinnedFile(tool.Path, WindowsX64Sha256, out string error)
            || !VerifyPinnedFile(tool.TrustListPath, TrustListSha256, out error)
            || !VerifyPinnedFile(tool.SettingsPath, SettingsSha256, out error))
            throw new InvalidOperationException(error);

        var psi = new ProcessStartInfo
        {
            FileName = tool.Path,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(tool.Path)!
        };
        psi.ArgumentList.Add("--settings");
        psi.ArgumentList.Add(tool.SettingsPath);
        psi.ArgumentList.Add(filePath);
        psi.Environment["C2PATOOL_TRUST_ANCHORS"] = tool.TrustListPath;

        using var process = new Process { StartInfo = psi };
        var result = await RunVerifierProcessAsync(process, ToolTimeout, MaxToolWorkingSetBytes, cancellationToken).ConfigureAwait(false);
        if (!VerifyPinnedFile(tool.Path, WindowsX64Sha256, out error)
            || !VerifyPinnedFile(tool.TrustListPath, TrustListSha256, out error)
            || !VerifyPinnedFile(tool.SettingsPath, SettingsSha256, out error))
            throw new InvalidOperationException(error);
        return new ToolResult(result.ExitCode, result.Output, result.Error);
    }

    internal static async Task<(int ExitCode, string Output, string Error)> RunVerifierProcessAsync(
        Process process, TimeSpan timeLimit, long memoryLimit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Could not start the verified C2PA verifier.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException("Could not start the verified C2PA verifier.", ex);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeLimit);
        Task<string> outputTask = ReadLimitedAsync(process.StandardOutput, timeout.Token);
        Task<string> errorTask = ReadLimitedAsync(process.StandardError, timeout.Token);
        try
        {
            while (!process.HasExited)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (ToolWorkingSet(process) > memoryLimit)
                    throw new InvalidOperationException("The C2PA verifier exceeded its memory limit.");
                // Propagate bounded-reader failures while the child is still writing.
                if (outputTask.IsFaulted) await outputTask.ConfigureAwait(false);
                if (errorTask.IsFaulted) await errorTask.ConfigureAwait(false);
                await Task.Delay(100, timeout.Token).ConfigureAwait(false);
            }
            string output = await outputTask.ConfigureAwait(false);
            string stderr = await errorTask.ConfigureAwait(false);
            return (process.ExitCode, output, stderr);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            throw new TimeoutException("The C2PA verifier timed out.");
        }
        catch
        {
            TryKill(process);
            throw;
        }
        finally
        {
            timeout.Cancel();
            // Killing a failed child must also release both redirected pipe readers.
            try { await Task.WhenAll(outputTask, errorTask).ConfigureAwait(false); } catch { }
        }
    }

    internal static long ToolWorkingSet(Process process)
    {
        try
        {
            process.Refresh();
            return process.WorkingSet64;
        }
        // The verifier can exit between HasExited and the operating system's memory query.
        catch (InvalidOperationException) when (process.HasExited) { return 0; }
        catch (System.ComponentModel.Win32Exception) when (process.HasExited) { return 0; }
    }

    private static async Task<string> ReadLimitedAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        var buffer = new char[4096];
        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (builder.Length + read > MaxToolOutputChars)
                throw new InvalidOperationException("C2PA verifier output exceeded the safety limit.");
            builder.Append(buffer, 0, read);
        }
        return builder.ToString();
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
    }

}
