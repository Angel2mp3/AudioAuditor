using AudioQualityChecker.Services;
using AudioQualityChecker.Services.Analysis;
using NAudio.Wave;

namespace AudioAuditor.Core.Tests;

[Collection("Analyzer pause state")]
public sealed class AuditCoreRegressionTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("aa-audit-core-");

    [Fact]
    public void LegacySurroundWaveAppliesKWeightingWithoutLfe()
    {
        var mono = AudioAnalyzer.MeasureTrackReplayGain(WriteTone(1, 0));
        var stereo = AudioAnalyzer.MeasureTrackReplayGain(WriteTone(2, 0));
        var front = AudioAnalyzer.MeasureTrackReplayGain(WriteTone(6, 0));
        var surround = AudioAnalyzer.MeasureTrackReplayGain(WriteTone(6, 4));
        Assert.Equal(mono, stereo with { SourceLength = mono.SourceLength, LastWriteUtc = mono.LastWriteUtc });
        Assert.Equal(front.IntegratedLufs, mono.IntegratedLufs, 10);
        Assert.Equal(10 * Math.Log10(1.41), surround.IntegratedLufs - front.IntegratedLufs, 8);
        Assert.Throws<InvalidDataException>(() => AudioAnalyzer.MeasureTrackReplayGain(WriteTone(6, 3)));
    }

    [Theory]
    [InlineData(0x3Fu, true)]
    [InlineData(0x60Fu, true)]
    [InlineData(0xC0Fu, false)]
    public void ReplayGainHonorsExplicitSurroundLayouts(uint mask, bool supported)
    {
        string path = WriteTone(6, 4, new WaveFormatExtensible(48000, 16, 6));
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Write))
        using (var header = new BinaryWriter(file))
        {
            file.Position = 40;
            header.Write(mask);
        }
        if (supported)
        {
            var front = AudioAnalyzer.MeasureTrackReplayGain(WriteTone(6, 0));
            Assert.Equal(10 * Math.Log10(1.41), AudioAnalyzer.MeasureTrackReplayGain(path).IntegratedLufs - front.IntegratedLufs, 8);
        }
        else Assert.Throws<NotSupportedException>(() => AudioAnalyzer.MeasureTrackReplayGain(path));
    }

    [Fact]
    public void BoundedJsonLoadsAtTheLimitAndRejectsOversize()
    {
        string path = Path.Combine(_directory.FullName, "bounded.json.gz");
        Assert.True(CompressedJsonStore.Save(path, new[] { "test" }));
        const int jsonLength = 8;
        Assert.Equal(new[] { "test" }, CompressedJsonStore.LoadBounded<string[]>(path, 100, 100, jsonLength, out bool skipped));
        Assert.False(skipped);
        Assert.Null(CompressedJsonStore.LoadBounded<string[]>(path, 100, 100, jsonLength - 1, out skipped));
        Assert.True(skipped);
    }

    [Fact]
    public void BoundedReaderStopsAfterTheFirstByteBeyondItsLimit()
    {
        using var source = new MemoryStream(new byte[150]);
        using var bounded = new CompressedJsonStore.BoundedReadStream(source, 17);
        byte[] buffer = new byte[64];
        Assert.Equal(17, bounded.Read(buffer));
        Assert.ThrowsAny<IOException>(() => bounded.Read(buffer));
        Assert.Equal(18, source.Position);
    }

    [Theory]
    [InlineData("overflow")]
    [InlineData("cancel")]
    [InlineData("read")]
    public void ProgressiveFailureClosesTheDecoderExactlyOnce(string failure)
    {
        string path = Path.Combine(_directory.FullName, "decoder.pcm");
        using var cancellation = new CancellationTokenSource();
        if (failure == "cancel") cancellation.Cancel();
        var decoder = new TrackedDecoder(path, failure);
        Exception? error = Record.Exception(() => new ProgressivePlaybackStream(decoder, cancellation.Token));
        switch (failure)
        {
            case "overflow": Assert.IsType<OverflowException>(error); break;
            case "cancel": Assert.IsType<OperationCanceledException>(error); break;
            default: Assert.IsType<IOException>(error); break;
        }
        Assert.Equal(1, decoder.DisposeCount);
        File.Move(path, path + ".moved");
    }

    [Fact]
    public async Task OptimizerSkipsInOrderAcrossPauseAndCancelsBetweenReads()
    {
        using var cancellation = new CancellationTokenSource();
        var cancelled = new SkipProvider((_, _, reads) => { if (reads == 3) cancellation.Cancel(); });
        Assert.Throws<OperationCanceledException>(() => OptimizerAnalysis.SkipSamples(cancelled, 30_000, 1, cancellation.Token));
        Assert.Equal(12_288, cancelled.Position);

        using var pause = new ManualResetEventSlim(true);
        using var paused = new ManualResetEventSlim();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var previous = AudioAnalyzer.PauseEvent;
        AudioAnalyzer.PauseEvent = pause;
        try
        {
            var samples = new SkipProvider((_, _, reads) =>
            {
                if (reads != 1) return;
                pause.Reset();
                paused.Set();
            });
            // Both sides of this handshake block. A queued worker can otherwise starve behind
            // the test thread waiting for the first read on a busy machine.
            var skip = Task.Factory.StartNew(() => OptimizerAnalysis.SkipSamples(samples, 8193, 1, timeout.Token),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                Assert.True(paused.Wait(TimeSpan.FromSeconds(3)));
                Assert.Equal(4096, samples.Position);
                Assert.False(skip.IsCompleted);
            }
            finally { pause.Set(); await skip; }
            Assert.Equal(8193, samples.Position);
        }
        finally { AudioAnalyzer.PauseEvent = previous; }
    }

    private string WriteTone(int channels, int activeChannel, WaveFormat? format = null)
    {
        string path = Path.Combine(_directory.FullName, Guid.NewGuid() + ".wav");
        using var wave = new WaveFileWriter(path, format ?? new WaveFormat(48000, 16, channels));
        var samples = new short[48000 * channels];
        for (int frame = 0; frame < 48000; frame++)
            samples[frame * channels + activeChannel] = (short)(4000 * Math.Sin(2 * Math.PI * frame / 48));
        wave.WriteSamples(samples, 0, samples.Length);
        return path;
    }

    private sealed class TrackedDecoder(string path, string failure) : IPlaybackPcmDecoder
    {
        private readonly FileStream _handle = new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        public int DisposeCount { get; private set; }
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        public long SampleFrames => failure == "overflow" ? long.MaxValue : 48_000;
        public int Read(float[] samples, CancellationToken cancellation)
        {
            if (failure == "read") throw new InvalidDataException();
            cancellation.WaitHandle.WaitOne();
            cancellation.ThrowIfCancellationRequested();
            return 0;
        }
        public void Seek(long sampleFrame, CancellationToken cancellation) => throw new NotSupportedException();
        public void Dispose() { DisposeCount++; _handle.Dispose(); }
    }

    private sealed class SkipProvider(Action<int, int, int> afterRead) : ISampleProvider
    {
        private int _reads;
        public int Position { get; private set; }
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            int start = Position;
            Position += count;
            afterRead(start, count, ++_reads);
            return count;
        }
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
