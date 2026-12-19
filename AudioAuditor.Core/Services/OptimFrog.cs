using System.Buffers.Binary;
using AudioQualityChecker.Models;

namespace AudioQualityChecker.Services;

/// <summary>
/// OptimFROG (.ofr lossless, .ofs DualStream). The stream format has no open decoder, so files are
/// identified from their header here and decoded only through the user's own OptimFROG
/// installation, run as a separate program. AudioAuditor never ships OptimFROG.
///
/// Header layout (little-endian), per the reverse-engineered description at
/// wiki.multimedia.cx/index.php/OptimFROG: "OFR " chunk id, 4-byte header size (12, 15 or 17),
/// 6-byte sample count across all channels, 1-byte sample format, 1-byte channel configuration
/// (0 mono, 1 stereo), 4-byte sample rate, then encoder version and method fields.
/// </summary>
public static class OptimFrog
{
    public const string OfficialSite = "https://www.losslessaudio.org/";
    private const string OptionKey = "OptimFrogPath";
    private static string SettingsPath => AppPaths.AppDataPath("options.txt");

    public static bool IsOptimFrogExtension(string extension) => extension.ToLowerInvariant() is ".ofr" or ".ofs";

    public sealed record Header(long TotalSamples, int SampleFormat, int Channels, int SampleRate)
    {
        /// <summary>Integer formats 0-7 are u8, s8, u16, s16, u24, s24, u32, s32; higher codes are float.</summary>
        public int BitsPerSample => SampleFormat is >= 0 and <= 7 ? 8 * (SampleFormat / 2 + 1) : 32;
        public double DurationSeconds => Channels > 0 && SampleRate > 0 ? (double)TotalSamples / Channels / SampleRate : 0;
    }

    public static Header? ReadHeader(string path)
    {
        try
        {
            using var input = File.OpenRead(path);
            Span<byte> bytes = stackalloc byte[24];
            int read = input.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return ParseHeader(bytes[..read]);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static Header? ParseHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < 20 || !data[..4].SequenceEqual("OFR "u8)) return null;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        if (size is < 12 or > 64) return null;
        long samples = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]) | (long)BinaryPrimitives.ReadUInt16LittleEndian(data[12..]) << 32;
        int format = data[14];
        int channels = data[15] switch { 0 => 1, 1 => 2, _ => 0 };
        int rate = BinaryPrimitives.ReadInt32LittleEndian(data[16..]);
        if (rate is <= 0 or > 768_000 || channels == 0 || format > 15) return null;
        return new Header(samples, format, channels, rate);
    }

    /// <summary>Fills format fields TagLib cannot read for OptimFROG.</summary>
    internal static void PopulateInfo(string path, AudioFileInfo info)
    {
        if (ReadHeader(path) is not { } header) return;
        info.SampleRate = info.Frequency = header.SampleRate;
        info.Channels = header.Channels;
        info.BitsPerSample = header.BitsPerSample;
        info.DurationSeconds = header.DurationSeconds;
        info.Duration = TimeSpan.FromSeconds(header.DurationSeconds).ToString(@"hh\:mm\:ss");
        if (info.DurationSeconds > 0 && info.FileSizeBytes > 0)
            info.ReportedBitrate = (int)(info.FileSizeBytes * 8.0 / info.DurationSeconds / 1000.0);
    }

    /// <summary>The user-chosen decoder from Settings, if any.</summary>
    public static string? SelectedExecutable
    {
        get
        {
            try { return File.ReadLines(SettingsPath).LastOrDefault(l => l.StartsWith(OptionKey + "=", StringComparison.Ordinal))?[(OptionKey.Length + 1)..] is { Length: > 0 } value ? value : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    public static void SelectExecutable(string? path)
    {
        if (path != null)
        {
            path = Path.GetFullPath(path);
            if (!File.Exists(path)) throw new FileNotFoundException("The selected OptimFROG program does not exist.", path);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        OptionsFileStore.Merge(SettingsPath, new Dictionary<string, string?> { [OptionKey] = path });
    }

    /// <summary>Settings choice first, then the AudioAuditor tools folder, then PATH. Null when OptimFROG is not installed.</summary>
    public static string? FindDecoder()
    {
        if (SelectedExecutable is { } selected && File.Exists(selected)) return selected;
        string name = OperatingSystem.IsWindows() ? "ofr.exe" : "ofr";
        string tools = Path.Combine(AppPaths.LocalAppDataDirectory, "tools", "optimfrog", name);
        if (File.Exists(tools)) return tools;
        return ExternalToolPath.FindOnPath(name);
    }

    public static bool IsAvailable => FindDecoder() != null;

    /// <summary>
    /// Decodes through the installed OptimFROG command-line program into a temp WAV that is
    /// deleted when the returned stream is disposed. False when OptimFROG is not installed or fails.
    /// </summary>
    public static bool TryOpen(string path, out FfmpegWaveStream? stream, CancellationToken token = default)
    {
        stream = null;
        if (FindDecoder() is not { } decoder) return false;
        string temp = Path.Combine(Path.GetTempPath(), "audioauditor-dec-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            ExternalMediaTool.RunAsync(decoder, ["--decode", Path.GetFullPath(path), "--output", temp],
                TimeSpan.FromMinutes(10), token).GetAwaiter().GetResult();
            if (!File.Exists(temp)) return false;
            var reader = new NAudio.Wave.WaveFileReader(temp);
            try { stream = new FfmpegWaveStream(reader, temp); }
            catch { reader.Dispose(); throw; }
            return true;
        }
        catch (OperationCanceledException) { TryDelete(temp); throw; }
        catch (Exception error) when (error is IOException or InvalidDataException or FormatException or System.ComponentModel.Win32Exception)
        {
            TryDelete(temp);
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
