using AudioQualityChecker.Services.Analysis;
using System.Numerics;

namespace AudioQualityChecker.Services;

public static partial class AudioAnalyzer
{
    // Scoped injection keeps experiments out of saved settings and concurrent production scans.
    internal static readonly AsyncLocal<IAnalysisDspBackend?> DspBackend = new();
    internal static readonly AsyncLocal<bool> ReferenceDsp = new();

    internal interface IAnalysisDspBackend
    {
        double[]? TryBpmFlux(ReadOnlySpan<float> mono, int rate, int hop, CancellationToken token);
        IFullFileAnalysisContributor? CreateTruePeak(int channels, CancellationToken token);
    }

    internal static void BpmFft(double[] real, double[] imag)
    {
        if (!Vector.IsHardwareAccelerated || ReferenceDsp.Value) { FFT(real, imag); return; }
        int[] indices = BitReversal1024.Value;
        for (int i = 0; i < 1024; i++)
        {
            int j = indices[i];
            if (j <= i) continue;
            (real[i], real[j]) = (real[j], real[i]);
            (imag[i], imag[j]) = (imag[j], imag[i]);
        }
        int width = Vector<double>.Count;
        for (int size = 2; size <= 1024; size *= 2)
        {
            int half = size / 2;
            var (cos, sin) = GetTwiddle(half);
            for (int start = 0; start < 1024; start += size)
            {
                int j = 0;
                for (; j <= half - width; j += width)
                {
                    int e = start + j, o = e + half;
                    var c = new Vector<double>(cos, j); var s = new Vector<double>(sin, j);
                    var r = new Vector<double>(real, o); var im = new Vector<double>(imag, o);
                    var tr = r * c - im * s; var ti = r * s + im * c;
                    var er = new Vector<double>(real, e); var ei = new Vector<double>(imag, e);
                    (er - tr).CopyTo(real, o); (ei - ti).CopyTo(imag, o);
                    (er + tr).CopyTo(real, e); (ei + ti).CopyTo(imag, e);
                }
                for (; j < half; j++)
                {
                    int e = start + j, o = e + half;
                    double tr = real[o] * cos[j] - imag[o] * sin[j];
                    double ti = real[o] * sin[j] + imag[o] * cos[j];
                    real[o] = real[e] - tr; imag[o] = imag[e] - ti;
                    real[e] += tr; imag[e] += ti;
                }
            }
        }
    }

    internal static void AnalysisFft4096(double[] real, double[] imag)
    {
        if (!Vector.IsHardwareAccelerated || ReferenceDsp.Value) { FFT(real, imag); return; }
        int[] indices = BitReversal4096.Value;
        for (int i = 0; i < 4096; i++)
        {
            int j = indices[i];
            if (j <= i) continue;
            (real[i], real[j]) = (real[j], real[i]);
            (imag[i], imag[j]) = (imag[j], imag[i]);
        }
        int width = Vector<double>.Count;
        for (int size = 2; size <= 4096; size *= 2)
        {
            int half = size / 2;
            var (cos, sin) = GetTwiddle(half);
            for (int start = 0; start < 4096; start += size)
            {
                int j = 0;
                for (; j <= half - width; j += width)
                {
                    int e = start + j, o = e + half;
                    var c = new Vector<double>(cos, j); var s = new Vector<double>(sin, j);
                    var r = new Vector<double>(real, o); var im = new Vector<double>(imag, o);
                    var tr = r * c - im * s; var ti = r * s + im * c;
                    var er = new Vector<double>(real, e); var ei = new Vector<double>(imag, e);
                    (er - tr).CopyTo(real, o); (ei - ti).CopyTo(imag, o);
                    (er + tr).CopyTo(real, e); (ei + ti).CopyTo(imag, e);
                }
                for (; j < half; j++)
                {
                    int e = start + j, o = e + half;
                    double tr = real[o] * cos[j] - imag[o] * sin[j];
                    double ti = real[o] * sin[j] + imag[o] * cos[j];
                    real[o] = real[e] - tr; imag[o] = imag[e] - ti;
                    real[e] += tr; imag[e] += ti;
                }
            }
        }
    }

    internal static void BpmMagnitudes(double[] real, double[] imag, double[] magnitude)
    {
        int i = 0, width = Vector<double>.Count;
        if (Vector.IsHardwareAccelerated && !ReferenceDsp.Value)
            for (; i <= magnitude.Length - width; i += width)
            {
                var r = new Vector<double>(real, i); var im = new Vector<double>(imag, i);
                Vector.SquareRoot(r * r + im * im).CopyTo(magnitude, i);
            }
        for (; i < magnitude.Length; i++) magnitude[i] = Math.Sqrt(real[i] * real[i] + imag[i] * imag[i]);
    }

    internal static double BpmCorrelation(double[] onset, int lag, bool scalar = false)
    {
        double sum = 0, left = 0, right = 0;
        int i = 0, count = onset.Length - lag, width = Vector<double>.Count;
        if (!scalar && !ReferenceDsp.Value && Vector.IsHardwareAccelerated)
        {
            var sums = Vector<double>.Zero; var ls = Vector<double>.Zero; var rs = Vector<double>.Zero;
            for (; i <= count - width; i += width)
            {
                var a = new Vector<double>(onset, i); var b = new Vector<double>(onset, i + lag);
                sums += a * b; ls += a * a; rs += b * b;
            }
            sum = Vector.Sum(sums); left = Vector.Sum(ls); right = Vector.Sum(rs);
        }
        for (; i < count; i++)
        {
            double a = onset[i], b = onset[i + lag];
            sum += a * b; left += a * a; right += b * b;
        }
        return left > 1e-16 && right > 1e-16 ? sum / Math.Sqrt(left * right) : 0;
    }
}
