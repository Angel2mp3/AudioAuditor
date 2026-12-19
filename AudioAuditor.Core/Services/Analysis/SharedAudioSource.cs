using NAudio.Wave;
using static AudioQualityChecker.Services.AudioAnalyzer;

namespace AudioQualityChecker.Services.Analysis;

internal sealed class SharedAudioSource : IDisposable
{
    private readonly AudioFileReader _reader;
    private SharedAudioSource(AudioFileReader reader) => _reader = reader;
    public IDisposable Reader => _reader;
    public ISampleProvider Samples => _reader;
    public WaveFormat Format => _reader.WaveFormat;
    /// <summary>
    /// Set false to make every pass open its own decoder, as they did before sharing
    /// existed. Exists so the parity tests can run both paths in one process and diff the
    /// resulting <see cref="AudioQualityChecker.Models.AudioFileInfo"/>, and doubles as a kill switch if reuse ever
    /// turns out to misbehave on a format in the wild.
    /// </summary>
    internal static bool Enabled { get; set; } = true;

    public static SharedAudioSource? TryCreate(string filePath) => TryCreate(filePath, default);
    public static SharedAudioSource? TryCreate(string filePath, CancellationToken ct)
    {
        if (!Enabled)
            return null;
        AudioLease? first = null;
        try
        {
            return OpenForAnalysis(filePath, ct, out first);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            first?.Dispose();
        }
    }

    internal static SharedAudioSource? OpenForAnalysis(string filePath, CancellationToken ct, out AudioLease? first, Func<string, CancellationToken, (IDisposable Reader, ISampleProvider Samples, WaveFormat Format)>? opener = null)
    {
        first = null;
        ct.ThrowIfCancellationRequested();
        var(reader, samples, format) = opener == null ? OpenAudioFile(filePath, ct) : opener(filePath, ct);
        // Wrapped converters retain buffers across stream seeks and must reopen between passes.
        if (Enabled && reader is AudioFileReader afr)
            return new SharedAudioSource(afr);
        // Preserve the factory's decoder/converter choice. A non-shareable first open is
        // consumed once by the spectral pass instead of being decoded and thrown away.
        first = AudioLease.Own(reader, samples, format);
        return null;
    }

    /// <summary>Seeks back to the start for the next pass. False means the caller must open its own.</summary>
    public bool TryRewind()
    {
        try
        {
            _reader.Position = 0;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        try
        {
            _reader.Dispose();
        }
        catch
        {
        }
    }
}
