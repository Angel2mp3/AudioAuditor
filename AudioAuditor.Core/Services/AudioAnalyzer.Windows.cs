namespace AudioQualityChecker.Services;

public static partial class AudioAnalyzer
{
    // Private coefficient arrays are read-only by convention and never exposed to callers.
    internal static readonly double[] SpectralHann = CreateHannWindow(FftSize);
    private static readonly double[] BpmHann = CreateHannWindow(1024);

    private static double[] CreateHannWindow(int size)
    {
        var window = new double[size];
        for (int i = 0; i < size; i++) window[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (size - 1)));
        return window;
    }
}
