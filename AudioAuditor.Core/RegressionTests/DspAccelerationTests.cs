using AudioQualityChecker.Services.Analysis;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;

namespace AudioAuditor.Core.Tests;

public sealed class DspAccelerationTests
{
    internal static void Close(double expected, double actual) =>
        Assert.True(Math.Abs(expected - actual) <= 1e-9 + 1e-10 * Math.Abs(expected), $"{expected:R} != {actual:R}");

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(6)] [InlineData(8)]
    public void SimdTruePeakPreservesEveryBlockBoundary(int channels)
    {
        foreach (int signal in new[] { 0, 1, 2, 3 })
        {
            var scalar = new TruePeakContributor(channels);
            var candidate = new AudioAnalyzer.SimdTruePeakContributor(channels);
            var random = new Random(51);
            int position = 0;
            foreach (int frames in new[] { 1, 2, 7, 31, 32, 33, 4096, 17, 65536, 137 })
            {
                var buffer = new float[frames * channels];
                for (int i = 0; i < buffer.Length; i++) buffer[i] = signal switch
                {
                    0 => 0, 1 => i == buffer.Length / 2 ? .999999f : 0,
                    2 => (float)(.999 * Math.Sin((position + i) * .713)),
                    _ => (float)(random.NextDouble() * 2 - 1)
                };
                position += buffer.Length;
                scalar.ProcessBlock(buffer, [], frames, channels);
                candidate.ProcessBlock(buffer, [], frames, channels);
                var expected = new AudioFileInfo(); var actual = new AudioFileInfo();
                scalar.Complete(expected); candidate.Complete(actual);
                Assert.Equal(expected.HasTruePeak, actual.HasTruePeak);
                Assert.Equal(expected.TruePeakDbTP, actual.TruePeakDbTP);
                Assert.Equal(expected.TruePeakDisplay, actual.TruePeakDisplay);
            }
        }
    }

    [Fact]
    public void BpmMathPreservesReferenceAndScratchIsolation()
    {
        Parallel.For(0, 12, iteration =>
        {
            var random = new Random(iteration);
            var real = Enumerable.Range(0, 1024).Select(_ => random.NextDouble() - .5).ToArray();
            var imag = new double[1024]; var expectedReal = (double[])real.Clone(); var expectedImag = new double[1024];
            AudioAnalyzer.FFT(expectedReal, expectedImag); AudioAnalyzer.BpmFft(real, imag);
            Assert.Equal(expectedReal, real); Assert.Equal(expectedImag, imag);
            var expectedMagnitude = Enumerable.Range(0, 512).Select(i => Math.Sqrt(real[i] * real[i] + imag[i] * imag[i])).ToArray();
            var magnitude = new double[512]; AudioAnalyzer.BpmMagnitudes(real, imag, magnitude);
            Assert.Equal(expectedMagnitude, magnitude);
            foreach (int lag in new[] { 1, 17, 93, 511 })
                Close(AudioAnalyzer.BpmCorrelation(magnitude, lag, scalar: true), AudioAnalyzer.BpmCorrelation(magnitude, lag));
        });
    }

    [Fact]
    public void FailedBackendRetriesUnmodifiedBpmInputAndCancellationEscapes()
    {
        var mono = Enumerable.Range(0, 4096).Select(i => (float)Math.Sin(i * .13)).ToArray();
        var expected = AudioAnalyzer.ComputeBpmSpectralFluxAtHop(mono, 22050, 128);
        var previous = AudioAnalyzer.DspBackend.Value;
        try
        {
            AudioAnalyzer.DspBackend.Value = new FailingBackend();
            Assert.Equal(expected, AudioAnalyzer.ComputeBpmSpectralFluxAtHop(mono, 22050, 128));
            Assert.NotNull(AudioAnalyzer.CreateTruePeakContributor(2, CancellationToken.None));
            Assert.ThrowsAny<OperationCanceledException>(() => AudioAnalyzer.ComputeBpmSpectralFluxAtHop(mono, 22050, 128, new(true)));
        }
        finally { AudioAnalyzer.DspBackend.Value = previous; }
    }

    private sealed class FailingBackend : AudioAnalyzer.IAnalysisDspBackend
    {
        public double[]? TryBpmFlux(ReadOnlySpan<float> mono, int rate, int hop, CancellationToken token) => throw new InvalidOperationException();
        public IFullFileAnalysisContributor? CreateTruePeak(int channels, CancellationToken token) => throw new InvalidOperationException();
    }
}
