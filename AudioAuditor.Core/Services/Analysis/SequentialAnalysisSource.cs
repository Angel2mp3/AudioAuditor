using NAudio.Wave;

namespace AudioQualityChecker.Services.Analysis;

// Analysis owns the decoder directly, independently of playback's buffering and lifetime.
internal sealed class SequentialAnalysisSource : ISampleProvider, IDisposable
{
    private readonly IDisposable _owner;
    private readonly ISampleProvider? _samples;
    private readonly IPlaybackPcmDecoder? _pcm; // FLAC, or FFmpeg's output streamed from its process
    private readonly CancellationToken _token;
    private readonly float[] _scratch;
    private int _offset, _available;
    private bool _disposed;
    private SequentialAnalysisSource(IDisposable owner, ISampleProvider? samples, IPlaybackPcmDecoder? flac, WaveFormat format, long frames, CancellationToken token, bool exactLength = true)
    {
        _owner = owner;
        _samples = samples;
        _pcm = flac;
        WaveFormat = format;
        TotalFrames = frames;
        ExactLength = exactLength;
        _token = token;
        _scratch = flac == null ? [] : new float[4096 * format.Channels];
    }

    public WaveFormat WaveFormat { get; }
    internal long TotalFrames { get; }
    internal bool ExactLength { get; }
    /// <summary>The decoder underneath, so callers can tell whether it narrows the declared bit depth.</summary>
    internal IDisposable Owner => _owner;

    /// <param name="noTrueHd">True once the TrueHD probe found no TrueHD track, which lets a container
    /// such as .m4a or .mp4 stream through FFmpeg; the TrueHD decoder handles the rest.</param>
    internal static SequentialAnalysisSource? TryOpen(string path, CancellationToken token, out string reason, bool noTrueHd = false)
    {
        token.ThrowIfCancellationRequested();
        reason = "";
        IDisposable? owner = null;
        try
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            SequentialAnalysisSource source;
            if (extension is ".flac" or ".fla")
            {
                var decoder = new PlaybackFlacDecoder(path, token);
                owner = decoder;
                source = new(decoder, null, decoder, decoder.WaveFormat, decoder.SampleFrames, token);
                if (OperatingSystem.IsWindows())
                {
                    AudioFileReader? native = null;
                    try
                    {
                        native = new AudioFileReader(path);
                        if (native.WaveFormat.SampleRate == decoder.WaveFormat.SampleRate
                            && native.WaveFormat.Channels == decoder.WaveFormat.Channels)
                        {
                            source = new(native, native, null, native.WaveFormat, decoder.SampleFrames, token);
                            owner = native;
                            native = null;
                            decoder.Dispose();
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { /* The streaming managed decoder still owns the untouched input. */ }
                    finally { native?.Dispose(); }
                }
            }
            else if (extension is ".mp3" or ".wav")
            {
                var opened = AudioAnalyzer.OpenAudioFile(path, token);
                owner = opened.reader;
                // Retain this decoder's window schedule rather than using tag duration.
                if (owner is not WaveStream stream || stream.Length <= 0)
                {
                    reason = "unknown-decoded-length";
                    owner.Dispose();
                    return null;
                }

                source = new(owner, opened.samples, null, opened.samples.WaveFormat,
                    stream.Length / stream.WaveFormat.BlockAlign, token, exactLength: extension != ".mp3");
            }
            else if (noTrueHd && StreamsThroughFfmpeg(path, extension))
            {
                var decoder = FfmpegPlaybackDecoder.TryCreate(path, token, strictDecode: true);
                if (decoder == null || decoder.SampleFrames <= 0 || decoder.SourceChannels > 2)
                {
                    // Multichannel would arrive downmixed; the compatibility path measures it as-is.
                    reason = decoder == null ? "ffmpeg-unavailable" : decoder.SourceChannels > 2 ? "unsupported-layout" : "unknown-decoded-length";
                    decoder?.Dispose();
                    return null;
                }
                owner = decoder;
                // The probed duration is an estimate; a decode that ends short of a window is retried
                // on the compatibility path, which decodes to a temp file first.
                source = new(decoder, null, decoder, decoder.WaveFormat, decoder.SampleFrames, token, exactLength: false);
            }
            else
            {
                reason = "unsupported-format";
                return null;
            }

            if (source.WaveFormat.Channels is < 1 or > 2 || source.WaveFormat.SampleRate < 8000)
            {
                reason = "unsupported-layout";
                source.Dispose();
                return null;
            }

            return source;
        }
        catch (OperationCanceledException)
        {
            owner?.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            owner?.Dispose();
            reason = "decoder-open: " + ex.GetType().Name;
            return null;
        }
    }

    /// <summary>
    /// Formats whose compatibility decoder is FFmpeg's temp-file decode, so streaming the same FFmpeg
    /// output saves the temp file and nothing else changes. Linux and macOS only: a Windows anonymous
    /// pipe holds 4 KB, so FFmpeg stalls on every block and a 9-minute WavPack file analyzed about 10%
    /// slower than through the temp file. Unix pipes hold 64 KB. Windows also decodes the lossy
    /// formats in-process through Media Foundation.
    /// </summary>
    internal static bool StreamsThroughFfmpeg(string path, string extension) =>
        !OperatingSystem.IsWindows() && !TrueHdAudio.IsRaw(path)
        && extension is ".ape" or ".wv" or ".tak" or ".m4a" or ".m4b" or ".m4r" or ".mp4" or ".aac" or ".alac" or ".wma"
            or ".tta" or ".mpc" or ".mp+" or ".spx";

    internal float[]? Prefix { get; private set; }
    internal int Captured { get; private set; }
    private int _prefixLength;

    internal void CapturePrefix(int length)
    {
        _prefixLength = length;
        Prefix = System.Buffers.ArrayPool<float>.Shared.Rent(length);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _token.ThrowIfCancellationRequested();
        if (_samples != null)
        {
            int received = _samples.Read(buffer, offset, count);
            if (Captured < _prefixLength && received > 0)
            {
                int copy = Math.Min(_prefixLength - Captured, received);
                Array.Copy(buffer, offset, Prefix!, Captured, copy);
                Captured += copy;
            }
            return received;
        }
        if (_available == 0)
        {
            _available = _pcm!.Read(_scratch, _token);
            _offset = 0;
        }

        int read = Math.Min(count, _available);
        Array.Copy(_scratch, _offset, buffer, offset, read);
        _offset += read;
        _available -= read;
        return read;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (Prefix != null) System.Buffers.ArrayPool<float>.Shared.Return(Prefix);
        Prefix = null;
        _owner.Dispose();
    }
}
