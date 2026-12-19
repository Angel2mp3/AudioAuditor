using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private const long CoverBytesCacheMaxBytes = 32L * 1024 * 1024;
    private readonly Dictionary<string, Task<byte[]?>> _coverReads = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Length, DateTime Modified, bool HasCover)> _coverVersions = new();
    private readonly SemaphoreSlim _coverPaletteGate = new(1, 1);
    private CancellationTokenSource? _trackArtworkCts = new();
    private int _visualizerResetGeneration = -1;
    private PlaybackStartupTrace.Request? _visualizerStartupMeasurement;

    private void BeginTrackArtworkWork()
    {
        _trackArtworkCts?.Cancel();
        _trackArtworkCts?.Dispose();
        _trackArtworkCts = new();
    }

    private void CloseTrackArtworkWork()
    {
        _trackArtworkCts?.Cancel();
        _trackArtworkCts?.Dispose();
        _trackArtworkCts = null;
        _visualizerStartupMeasurement = null;
        lock (_coverBytesCacheLock) { _coverBytesCache.Clear(); _coverVersions.Clear(); }
    }

    private bool IsTrackArtworkCurrent(string path, int generation) => !_mainWindowClosed
        && generation == _npColorGeneration
        && (_player.CurrentFile == null || string.Equals(path, _player.CurrentFile, StringComparison.OrdinalIgnoreCase));

    internal Task<byte[]?> ReadTrackCoverBytesAsync(string path, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        Task<byte[]?> read;
        lock (_coverBytesCacheLock)
        {
            if (_mainWindowClosed) return Task.FromResult<byte[]?>(null);
            if (!_coverReads.TryGetValue(path, out read!))
            {
                read = Task.Run(() =>
                {
                    try
                    {
                        var file = new FileInfo(CueVirtualTracks.RealPath(path));
                        var version = (file.Length, file.LastWriteTimeUtc);
                        string hash = HashPath(path);
                        lock (_coverBytesCacheLock)
                        {
                            if (_coverVersions.TryGetValue(hash, out var cachedVersion)
                                && cachedVersion.Length == version.Length && cachedVersion.Modified == version.LastWriteTimeUtc)
                            {
                                if (_coverBytesCache.TryGetValue(hash, out var cachedBytes)) return cachedBytes;
                                if (!cachedVersion.HasCover) return null;
                            }
                        }
                        if (_mainWindowClosed) return null;
                        PlaybackStartupTrace.Mark("artwork-read");
                        byte[]? bytes = NpReadCoverImageData(path);
                        file.Refresh();
                        lock (_coverBytesCacheLock)
                        {
                            if (_mainWindowClosed || (file.Length, file.LastWriteTimeUtc) != version) return bytes;
                            _coverBytesCache.Remove(hash);
                            _coverVersions.Remove(hash);
                            long size = bytes?.LongLength ?? 0;
                            if (size > CoverBytesCacheMaxBytes) return bytes;
                            while (_coverVersions.Count >= CoverBytesCacheMaxEntries
                                || _coverBytesCache.Count >= CoverBytesCacheMaxEntries
                                || _coverBytesCache.Values.Sum(b => b.LongLength) + size > CoverBytesCacheMaxBytes)
                            {
                                string oldest = _coverVersions.Keys.FirstOrDefault() ?? _coverBytesCache.Keys.First();
                                _coverVersions.Remove(oldest);
                                _coverBytesCache.Remove(oldest);
                            }
                            _coverVersions[hash] = (version.Length, version.LastWriteTimeUtc, bytes != null);
                            if (bytes != null) _coverBytesCache[hash] = bytes;
                        }
                        return bytes;
                    }
                    finally { lock (_coverBytesCacheLock) _coverReads.Remove(path); }
                });
                _coverReads[path] = read;
            }
        }
        // Cancelling one consumer must not cancel the read shared by the other playback surfaces.
        return cancellation.CanBeCanceled ? read.WaitAsync(cancellation) : read;
    }

    internal async Task<AlbumColorExtractor.DominantColors> ReadTrackColorsAsync(byte[] bytes, string key, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (TryGetNpColorFromCache(key, out var cached)) return cached;
        await _coverPaletteGate.WaitAsync(cancellation);
        try
        {
            if (TryGetNpColorFromCache(key, out cached)) return cached;
            var colors = await Task.Run(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                PlaybackStartupTrace.Mark("artwork-palette");
                var bitmap = NpDecodeCoverBitmap(bytes);
                var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
                converted.Freeze();
                int stride = checked(converted.PixelWidth * 4);
                byte[] pixels = new byte[checked(stride * converted.PixelHeight)];
                converted.CopyPixels(pixels, stride, 0);
                return AlbumColorExtractor.Extract(pixels, converted.PixelWidth, converted.PixelHeight, stride);
            }, cancellation);
            if (!_mainWindowClosed) StoreNpColorInCache(key, colors);
            return colors;
        }
        finally { _coverPaletteGate.Release(); }
    }

    private async Task<bool> TryPreloadTrackArtworkAsync(string path, CancellationToken cancellation)
    {
        try
        {
            byte[]? bytes = await ReadTrackCoverBytesAsync(path, cancellation);
            if (bytes != null)
                await ReadTrackColorsAsync(bytes, NpResolveColorKey(path, bytes), cancellation);
            return true;
        }
        catch (OperationCanceledException) { return true; }
        catch { return false; }
    }

    private async Task<bool> TryUpdateNowPlayingCoverAsync(string path)
    {
        int generation = _npColorGeneration;
        var cancellation = _trackArtworkCts?.Token ?? new CancellationToken(true);
        try
        {
            byte[]? bytes = await ReadTrackCoverBytesAsync(path, cancellation);
            if (!IsTrackArtworkCurrent(path, generation)) return true;
            if (bytes == null) { NpClearCover(); return true; }
            string key = NpResolveColorKey(path, bytes);
            NpApplyDeferredCoverPicks(path, key);
            var bitmap = await Task.Run(() => NpDecodeCoverBitmap(bytes), cancellation);
            if (!IsTrackArtworkCurrent(path, generation)) return true;
            NpApplyCoverBitmap(bitmap, key);
            var colors = await ReadTrackColorsAsync(bytes, key, cancellation);
            if (!IsTrackArtworkCurrent(path, generation)) return true;
            Color primary = Color.FromRgb(colors.Primary.R, colors.Primary.G, colors.Primary.B);
            Color secondary = Color.FromRgb(colors.Secondary.R, colors.Secondary.G, colors.Secondary.B);
            Color tertiary = Color.FromRgb(colors.Tertiary.R, colors.Tertiary.G, colors.Tertiary.B);
            Color background = Color.FromRgb(colors.Background.R, colors.Background.G, colors.Background.B);
            if (_npAlbumPrimary == primary && _npAlbumSecondary == secondary
                && _npAlbumTertiary == tertiary && _npAlbumBackground == background)
                NpApplyColorMatchMode();
            else ApplyNpExtractedColors(colors);
            return true;
        }
        catch (OperationCanceledException) { return true; }
        catch { return !IsTrackArtworkCurrent(path, generation); }
    }

    private async Task<bool> TryUpdateMainCoverColorsAsync(string path)
    {
        int generation = _npColorGeneration;
        var cancellation = _trackArtworkCts?.Token ?? new CancellationToken(true);
        try
        {
            byte[]? bytes = await ReadTrackCoverBytesAsync(path, cancellation);
            if (!IsTrackArtworkCurrent(path, generation)) return true;
            if (bytes == null)
            {
                if (!ThemeManager.MainColorMatchEnabled)
                {
                    _mainAlbumPrimary = _mainAlbumSecondary = _mainAlbumTertiary = default;
                    RestoreMainColorMatch();
                }
                else if (_mainAlbumPrimary != default) ApplyMainColorMatch();
                return true;
            }
            var colors = await ReadTrackColorsAsync(bytes, NpResolveColorKey(path, bytes), cancellation);
            if (!IsTrackArtworkCurrent(path, generation)) return true;
            _mainAlbumPrimary = Color.FromRgb(colors.Primary.R, colors.Primary.G, colors.Primary.B);
            _mainAlbumSecondary = Color.FromRgb(colors.Secondary.R, colors.Secondary.G, colors.Secondary.B);
            _mainAlbumTertiary = Color.FromRgb(colors.Tertiary.R, colors.Tertiary.G, colors.Tertiary.B);
            ApplyMainColorMatch();
            if (_npVisible && _npColorMatchEnabled && _npAlbumPrimary != default) NpApplyColorMatchMode();
            return true;
        }
        catch (OperationCanceledException) { return true; }
        catch { return !IsTrackArtworkCurrent(path, generation); }
    }

    private async Task<bool> TryUpdatePlaybackCoverAsync(string path, int generation)
    {
        var cancellation = _trackArtworkCts?.Token ?? new CancellationToken(true);
        try
        {
            byte[]? bytes = await ReadTrackCoverBytesAsync(path, cancellation);
            if (!IsTrackArtworkCurrent(path, generation)) return true;
            BitmapSource? cover = bytes == null ? null : await Task.Run(() =>
            {
                using var stream = new MemoryStream(bytes);
                var bitmap = new BitmapImage();
                bitmap.BeginInit(); bitmap.StreamSource = stream; bitmap.CacheOption = BitmapCacheOption.OnLoad;
                int width = NpPeekPixelWidth(stream);
                if (width > 400) bitmap.DecodePixelWidth = 400;
                bitmap.EndInit(); bitmap.Freeze(); return bitmap;
            }, cancellation);
            if (IsTrackArtworkCurrent(path, generation) && _showAlbumCover) AlbumCoverImage.Source = cover;
            return true;
        }
        catch (OperationCanceledException) { return true; }
        catch { return !IsTrackArtworkCurrent(path, generation); }
    }
}
