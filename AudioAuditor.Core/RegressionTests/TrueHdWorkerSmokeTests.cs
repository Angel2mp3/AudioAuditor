using AudioAuditor.TrueHd.Decoder;
using AudioAuditor.TrueHd.Worker;

namespace AudioAuditor.Core.Tests;

public sealed class TrueHdWorkerSmokeTests
{
    [Fact]
    public async Task PcmRoundTripsThroughTheBinaryProtocol()
    {
        int[] samples = [0, -1, -8388608, 8388607];
        var source = new PcmBlock(0, 48000, 2, 4, 12, [ChannelLabel.L, ChannelLabel.R], samples, false, []);
        using var stream = new MemoryStream();
        await WorkerProtocol.WritePcmAsync(stream, source);
        stream.Position = 0;

        var message = Assert.IsType<WorkerMessage>(await WorkerProtocol.ReadAsync(stream));
        var decoded = message.ReadPcm();
        Assert.Equal(samples, decoded.Samples.ToArray());
        Assert.Equal(source.ChannelLabels.ToArray(), decoded.ChannelLabels.ToArray());
        Assert.Equal(source.SamplePosition, decoded.SamplePosition);
        Assert.Throws<InvalidDataException>(() => new WorkerMessage(MessageKind.Pcm, message.Payload[..^1]).ReadPcm());
    }

    [Fact]
    public async Task BuiltWorkerProbesGeneratedInputAndExits()
    {
        var directory = Directory.CreateTempSubdirectory("aa-truehd-smoke-");
        try
        {
            string file = Path.Combine(directory.FullName, "probe.mlp");
            await File.WriteAllBytesAsync(file, new byte[4096]);
            string worker = Path.Combine(AppContext.BaseDirectory, "tools", "truehd", "AudioAuditor.TrueHd.Worker.dll");
            var result = await new WorkerClient(worker).RunAsync(new(WorkerOperation.Probe, file),
                new(TimeSpan.FromSeconds(15), 512L * 1024 * 1024));
            Assert.NotNull(result.Probe);
            Assert.Null(result.Probe.Header);
        }
        finally { directory.Delete(recursive: true); }
    }
}
