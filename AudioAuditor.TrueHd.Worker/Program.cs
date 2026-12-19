using System.Text.Json;
using AudioAuditor.TrueHd;
using AudioAuditor.TrueHd.Worker;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
if (args.Length == 1 && args[0] == "serve")
{
    using var input = Console.OpenStandardInput(); using var output = Console.OpenStandardOutput();
    return await WorkerServer.RunAsync(input, output, cancellation.Token);
}
if (args.Length != 2 || args[0] != "probe")
{
    Console.Error.WriteLine("Usage: AudioAuditor.TrueHd.Worker probe <raw-stream> | serve"); return 2;
}
try
{
    await using var input = File.OpenRead(args[1]);
    var result = await TrueHdProbe.IdentifyAsync(input, cancellationToken: cancellation.Token);
    Console.WriteLine(JsonSerializer.Serialize(result, WorkerProtocol.JsonOptions));
    return result.Status == IdentificationStatus.Identified ? 0 : 1;
}
catch (OperationCanceledException) { return 130; }
catch (IOException error) { Console.Error.WriteLine(error.Message); return 1; }
