using System.Reflection;
using AudioQualityChecker.Services;
using NAudio.Wave;

namespace AudioAuditor.Windows.RegressionTests;

public sealed class VisualizerCaptureTests
{
    private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VisualizerCaptureKeepsNewestSamplesAcrossRingWrap(bool pcm16)
    {
        using var player = new AudioPlayer(new PlaybackSettingsSnapshot());
        var capture = typeof(AudioPlayer).GetMethod("CaptureVisualizerSamples", PrivateInstance)!
            .CreateDelegate<Action<byte[], int, int, WaveFormat>>(player);
        short[] values = Enumerable.Range(-5_000, 10_000).Select(value => (short)value).ToArray();
        var expected = values.Select(value => value / 32768f).ToArray();
        WaveFormat format = pcm16 ? new WaveFormat(48000, 16, 2) : WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        int bytesPerSample = format.BitsPerSample / 8;
        var bytes = new byte[(values.Length + 1) * bytesPerSample];
        Buffer.BlockCopy(pcm16 ? values : (Array)expected, 0, bytes, bytesPerSample, values.Length * bytesPerSample);

        capture(bytes, bytesPerSample, 5 * bytesPerSample, format);
        capture(bytes, bytesPerSample, values.Length * bytesPerSample, format);
        Assert.Equal(expected[^8192..], player.GetVisualizerSnapshot(8192).Samples);

        capture(bytes, 6 * bytesPerSample, 19 * bytesPerSample, format);
        Assert.Equal(expected[^13..].Concat(expected[5..24]), player.GetVisualizerSnapshot(32).Samples);
    }

    [Fact]
    public async Task BusyVisualizerCaptureCannotBlockResetSnapshotsOrAudioCallback()
    {
        using var player = new AudioPlayer(new PlaybackSettingsSnapshot());
        var gate = typeof(AudioPlayer).GetField("_vizLock", PrivateInstance)!.GetValue(player)!;
        var capture = typeof(AudioPlayer).GetMethod("CaptureVisualizerSamples", PrivateInstance)!;
        void Capture(float value)
        {
            float[] samples = [value, value, value, value];
            byte[] bytes = new byte[samples.Length * sizeof(float)];
            Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
            capture.Invoke(player, [bytes, 0, bytes.Length, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2)]);
        }
        player.Volume = .5f;
        Capture(.8f);
        player.Volume = .25f;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = Task.Run(() =>
        {
            lock (gate) { entered.TrySetResult(); release.Wait(); }
        });
        Task? accesses = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            accesses = Task.Run(() =>
            {
                player.ResetVisualizerCapture();
                player.ResetVisualizerCapture();
                var legacy = player.GetVisualizerSnapshot(8);
                Assert.Equal(new float[8], legacy.Samples);
                Assert.Equal(.5f, legacy.UserVolume);
                var destination = Enumerable.Repeat(9f, 8).ToArray();
                Assert.Equal(8, player.GetVisualizerSnapshot(destination, out float volume));
                Assert.Equal(new float[8], destination);
                Assert.Equal(.5f, volume);
                Capture(9f);
            });
            await accesses.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            release.Set();
            await owner.WaitAsync(TimeSpan.FromSeconds(5));
            if (accesses != null) await accesses.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Capture(.2f);
        var result = player.GetVisualizerSnapshot(8);
        Assert.Equal(new[] { 0f, 0f, 0f, 0f, .2f, .2f, .2f, .2f }, result.Samples);
        Assert.Equal(.25f, result.UserVolume);
        player.ResetVisualizerCapture();
        Assert.Equal(new float[8], player.GetVisualizerSnapshot(8).Samples);
    }
}
