using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using NAudio.Wave;

namespace AudioQualityChecker.Services;

/// <summary>
/// Last-resort playback decoder: streams 32-bit float PCM from an <c>ffmpeg</c> child process.
/// It exists for formats nothing in-process can decode — IAMF, xHE-AAC on systems whose Media
/// Foundation lacks it, APE, WavPack, TAK, DTS and friends — and only runs after every managed and
/// Media Foundation decoder has declined the file.
///
/// Unlike <see cref="FfmpegDecoder"/> (analysis), nothing is written to disk: playback starts as
/// soon as the first block arrives. A seek restarts the process at the new position. Multichannel
/// sources are downmixed to stereo by FFmpeg, the same way TrueHD plays; IAMF plays its first
/// substream (the base layer), so immersive rendering is not attempted.
/// </summary>
internal sealed class FfmpegPlaybackDecoder : IPlaybackPcmDecoder
{
    private readonly string _ffmpeg;
    private readonly string _path;
    private readonly StringBuilder _errors = new();
    private Process? _process;
    private Stream? _output;
    private long _startFrame;
    private long _framesRead;
    private byte[] _bytes = [];

    public WaveFormat WaveFormat { get; }
    public long SampleFrames { get; }
    /// <summary>The source's channel count; <see cref="WaveFormat"/> is downmixed to stereo above two.</summary>
    internal int SourceChannels { get; }

    /// <summary>
    /// Set by analysis, which must grade only complete, clean decodes: a failed exit fails the read
    /// even after audio arrived, and errors FFmpeg reports while still exiting cleanly are recorded
    /// the way <see cref="FfmpegDecoder"/> records them.
    /// </summary>
    internal bool StrictDecode { get; init; }

    private FfmpegPlaybackDecoder(string ffmpeg, string path, int sampleRate, int channels, long frames, int sourceChannels)
    {
        _ffmpeg = ffmpeg;
        _path = path;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        SampleFrames = frames;
        SourceChannels = sourceChannels;
    }

    /// <summary>
    /// Probes the file's first audio stream. Returns null when ffmpeg/ffprobe are missing or the
    /// file has no audio stream ffprobe can describe.
    /// </summary>
    internal static FfmpegPlaybackDecoder? TryCreate(string path, CancellationToken cancellation, bool strictDecode = false)
    {
        string? ffmpeg = AudioConversionService.FindFfmpeg();
        string? probe = TrueHdAudio.FindProbe();
        if (ffmpeg == null || probe == null) return null;
        string full = Path.GetFullPath(path);
        string json = ExternalMediaTool.RunAsync(probe,
            ["-v", "error", "-select_streams", "a:0", "-show_entries", "stream=sample_rate,channels,duration:format=duration",
                "-of", "json", full], TimeSpan.FromSeconds(30), cancellation).GetAwaiter().GetResult();
        if (!TryParseProbe(json, out int sampleRate, out int sourceChannels, out double seconds)) return null;
        int channels = sourceChannels == 1 ? 1 : 2;
        long frames = seconds > 0 && double.IsFinite(seconds) ? (long)Math.Round(seconds * sampleRate) : 0;
        return new FfmpegPlaybackDecoder(ffmpeg, full, sampleRate, channels, frames, sourceChannels) { StrictDecode = strictDecode };
    }

    internal static bool TryParseProbe(string json, out int sampleRate, out int channels, out double seconds)
    {
        sampleRate = channels = 0;
        seconds = 0;
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array
            || streams.GetArrayLength() == 0) return false;
        var stream = streams[0];
        sampleRate = ReadInt(stream, "sample_rate");
        channels = ReadInt(stream, "channels");
        seconds = ReadDouble(stream, "duration");
        if (seconds <= 0 && document.RootElement.TryGetProperty("format", out var format)) seconds = ReadDouble(format, "duration");
        return sampleRate is > 0 and <= 768_000 && channels is > 0 and <= 64;
    }

    private static int ReadInt(JsonElement element, string name) => !element.TryGetProperty(name, out var value) ? 0
        : value.ValueKind == JsonValueKind.Number ? value.GetInt32()
        : int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;

    private static double ReadDouble(JsonElement element, string name) => !element.TryGetProperty(name, out var value) ? 0
        : value.ValueKind == JsonValueKind.Number ? value.GetDouble()
        : double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed : 0;

    public void Seek(long sampleFrame, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        Stop();
        _startFrame = Math.Max(0, sampleFrame);
    }

    public int Read(float[] samples, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (_process == null) Start();
        int wanted = samples.Length / WaveFormat.Channels * WaveFormat.Channels * sizeof(float);
        if (_bytes.Length < wanted) _bytes = new byte[wanted];
        int read;
        // Killing the process is the only way to interrupt a blocked pipe read.
        using (cancellation.Register(Stop))
        {
            try { read = _output!.ReadAtLeast(_bytes.AsSpan(0, wanted), wanted, throwOnEndOfStream: false); }
            catch (Exception) when (cancellation.IsCancellationRequested) { throw new OperationCanceledException(cancellation); }
        }
        cancellation.ThrowIfCancellationRequested();
        int frameBytes = WaveFormat.Channels * sizeof(float);
        read -= read % frameBytes;
        if (read == 0)
        {
            var process = _process;
            process?.WaitForExit();
            if (process is { ExitCode: not 0 } && (StrictDecode || _framesRead == 0 && _startFrame == 0))
                throw new IOException("FFmpeg could not decode this file: " + LastError());
            if (StrictDecode && process != null)
            {
                string reported;
                lock (_errors) reported = _errors.ToString();
                FfmpegDecoder.RecordDecodeWarning(_path, reported);
            }
            return 0;
        }
        Buffer.BlockCopy(_bytes, 0, samples, 0, read);
        _framesRead += read / frameBytes;
        return read / sizeof(float);
    }

    private void Start()
    {
        var info = new ProcessStartInfo(_ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = false
        };
        foreach (string argument in Arguments()) info.ArgumentList.Add(argument);
        var process = Process.Start(info) ?? throw new IOException("Unable to start FFmpeg.");
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (_errors) { if (_errors.Length < 4096) _errors.AppendLine(e.Data); }
        };
        process.BeginErrorReadLine();
        _process = process;
        _output = process.StandardOutput.BaseStream;
        _framesRead = 0;
    }

    internal IEnumerable<string> Arguments()
    {
        yield return "-hide_banner";
        yield return "-loglevel"; yield return "error";
        // Without -nostdin ffmpeg reads the console's stdin and fights the interactive CLI for it.
        yield return "-nostdin";
        if (_startFrame > 0)
        {
            yield return "-ss";
            yield return ((double)_startFrame / WaveFormat.SampleRate).ToString("0.######", CultureInfo.InvariantCulture);
        }
        yield return "-i"; yield return _path;
        yield return "-map"; yield return "0:a:0";
        yield return "-vn"; yield return "-sn"; yield return "-dn";
        yield return "-ac"; yield return WaveFormat.Channels.ToString(CultureInfo.InvariantCulture);
        yield return "-ar"; yield return WaveFormat.SampleRate.ToString(CultureInfo.InvariantCulture);
        yield return "-f"; yield return "f32le";
        yield return "pipe:1";
    }

    private string LastError()
    {
        string text;
        lock (_errors) text = _errors.ToString().Trim();
        if (text.Length == 0) return "no error output";
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return lines[^1].Trim();
    }

    private void Stop()
    {
        var process = Interlocked.Exchange(ref _process, null);
        if (process == null) return;
        // A restart without an explicit seek resumes where this process left off.
        _startFrame += _framesRead;
        _framesRead = 0;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            // Kill is asynchronous; until the process is gone it still holds the source file open,
            // which blocks a rename or delete issued right after playback stops.
            process.WaitForExit(5000);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        try { _output?.Dispose(); } catch { }
        process.Dispose();
    }

    public void Dispose() => Stop();
}
