using System.Security.Cryptography;
using AudioAuditor.TrueHd.Verifier;
namespace AudioAuditor.TrueHd.Worker;

public static class WorkerServer
{
    public static async Task<int> RunAsync(Stream input, Stream output, CancellationToken cancellationToken = default)
    {
        WorkerRequest? request = null;
        string? controlFailure = null;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var controls = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var first = await WorkerProtocol.ReadAsync(input, cancellationToken);
            if (first?.Kind != MessageKind.Request) throw new InvalidDataException("The first message must be a request.");
            request = first.Json<WorkerRequest>();
            Validate(request);
            _ = ReadControlsAsync(input, cancellation, controls.Token, message => controlFailure = message);
            await using var source = new FileStream(request.InputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (request.Operation == WorkerOperation.Probe)
            {
                var result = await TrueHdProbe.IdentifyAsync(source, request.ProbeByteLimit, cancellation.Token);
                await WorkerProtocol.WriteJsonAsync(output, MessageKind.Completed, new WorkerCompletion(result, null), cancellation.Token);
                return 0;
            }
            var options = new AnalysisOptions
            {
                Decode = request.Operation == WorkerOperation.Decode,
                Strict = request.Strict,
                Presentations = request.Presentations ?? [3],
                DiagnosticLimit = request.DiagnosticLimit,
                ProtectionKey = request.ProtectionKey == null ? null : new ReadOnlyMemory<byte>(request.ProtectionKey)
            };
            var session = new TrueHdSession(options); bool facts = false;
            await foreach (var unit in session.AnalyzeAsync(source, cancellation.Token))
            {
                if (!facts) { await WorkerProtocol.WriteJsonAsync(output, MessageKind.Facts, unit.AccessUnit.Header, cancellation.Token); facts = true; }
                var frame = unit.AccessUnit.Frame;
                if (request.Operation is WorkerOperation.Parse or WorkerOperation.Decode)
                    await WorkerProtocol.WriteJsonAsync(output, MessageKind.AccessUnit, new AccessUnitMessage(frame.Index, frame.Offset, frame.Data.Length, unit.AccessUnit.InputTiming, unit.AccessUnit.Segments.Count, unit.AccessUnit.HasValidBranch, unit.AccessUnit.HasInvalidBranch), cancellation.Token);
                if (unit.ExtraData.Evolution != null && request.Operation is WorkerOperation.Parse or WorkerOperation.Decode)
                    await WorkerProtocol.WriteJsonAsync(output, MessageKind.Metadata, new MetadataMessage(frame.Index, unit.AccessUnit.InputTiming, unit.ExtraData.Evolution, unit.Pcm.SelectMany(p => p.Metadata).ToArray()), cancellation.Token);
                foreach (var block in unit.Pcm) await WorkerProtocol.WritePcmAsync(output, block, cancellation.Token);
            }
            await WorkerProtocol.WriteJsonAsync(output, MessageKind.Completed, new WorkerCompletion(null, session.Result), cancellation.Token);
            return 0;
        }
        catch (Exception error) when (error is IOException or ArgumentException or System.Text.Json.JsonException or OperationCanceledException)
        {
            string code = controlFailure != null ? "protocol" : error is OperationCanceledException ? "cancelled" : error is InvalidDataException or System.Text.Json.JsonException ? "protocol" : "input";
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await WorkerProtocol.WriteJsonAsync(output, MessageKind.Failure, new WorkerFailure(code, controlFailure ?? error.Message), deadline.Token); }
            catch (Exception failure) when (failure is IOException or OperationCanceledException) { }
            return 1;
        }
        finally
        {
            controls.Cancel();
            if (request?.ProtectionKey != null) CryptographicOperations.ZeroMemory(request.ProtectionKey);
        }
    }
    private static async Task ReadControlsAsync(Stream input, CancellationTokenSource cancellation, CancellationToken token, Action<string> failure)
    {
        try
        {
            while (await WorkerProtocol.ReadAsync(input, token) is { } message)
            {
                if (message.Kind != MessageKind.Cancel || !message.Payload.IsEmpty) throw new InvalidDataException("Only cancellation is allowed after a request.");
                cancellation.Cancel(); return;
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        { if (error is not OperationCanceledException && !token.IsCancellationRequested) { failure(error.Message); cancellation.Cancel(); } }
    }
    private static void Validate(WorkerRequest request)
    {
        if (!Enum.IsDefined(request.Operation) || string.IsNullOrWhiteSpace(request.InputPath)) throw new InvalidDataException("Invalid worker operation or input path.");
        if (request.DiagnosticLimit is < 0 or > 4096 || request.ProbeByteLimit is < 8 or > 1048576 || request.ProtectionKey?.Length > 4096)
            throw new InvalidDataException("Request limits exceed their allowed range.");
        if (request.Presentations != null && (request.Presentations.Length is < 1 or > 4 || request.Presentations.Any(p => p is < 0 or > 3)))
            throw new InvalidDataException("Select presentations from 0 through 3.");
    }
}
