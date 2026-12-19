using NAudio.Wave;
using static AudioQualityChecker.Services.AudioAnalyzer;

namespace AudioQualityChecker.Services.Analysis;

internal readonly struct AudioLease : IDisposable
{
    private readonly bool _owned;
    private AudioLease(IDisposable reader, ISampleProvider samples, WaveFormat format, bool owned)
    {
        Reader = reader;
        Samples = samples;
        Format = format;
        _owned = owned;
    }

    internal static AudioLease Own(IDisposable reader, ISampleProvider samples, WaveFormat format) => new(reader, samples, format, owned: true);
    public IDisposable Reader { get; }
    public ISampleProvider Samples { get; }
    public WaveFormat Format { get; }

    public static AudioLease Open(string filePath, SharedAudioSource? shared) => Open(filePath, shared, default);
    public static AudioLease Open(string filePath, SharedAudioSource? shared, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (shared != null && shared.TryRewind())
            return new AudioLease(shared.Reader, shared.Samples, shared.Format, owned: false);
        var(reader, samples, format) = OpenAudioFile(filePath, ct);
        return new AudioLease(reader, samples, format, owned: true);
    }

    public void Dispose()
    {
        if (_owned)
            Reader.Dispose();
    }
}
