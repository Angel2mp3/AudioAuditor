using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Threading;
using Windows.Media;
using Windows.Storage.Streams;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Integrates with Windows SystemMediaTransportControls (SMTC) so media overlays
    /// like FluentFlyout, EarTrumpet, and the Win+G bar show now-playing info.
    /// </summary>
    public class SmtcService : IDisposable
    {
        private SystemMediaTransportControls? _smtc;
        private Dispatcher? _dispatcher;
        private Action<Metadata>? _publish;
        private IRandomAccessStream? _publishedCover;
        private long _metadataGeneration;
        private bool _disposed;
        private bool _enabled = true;

        internal sealed record Metadata(string? Artist, string? Title, RandomAccessStreamReference? Thumbnail,
            IRandomAccessStream? OwnedCover = null);

        public SmtcService() { }

        internal SmtcService(Dispatcher dispatcher, Action<Metadata> publish)
        {
            _dispatcher = dispatcher;
            _publish = publish;
        }

        /// <summary>
        /// When false, the SMTC session is switched off (IsEnabled=false) so AudioAuditor
        /// disappears from the OS media session — and from Pano Scrobbler. All publish calls
        /// no-op while disabled. Toggling back on re-enables the session; the next track update
        /// re-populates it.
        /// </summary>
        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (_disposed || _enabled == value) return;
                _enabled = value;
                if (!value) _metadataGeneration++;
                if (_smtc != null)
                {
                    _smtc.IsEnabled = value;
                    if (!value) _smtc.PlaybackStatus = MediaPlaybackStatus.Closed;
                }
                if (!value) ClearPublishedCover();
            }
        }

        public event EventHandler? PlayRequested;
        public event EventHandler? PauseRequested;
        public event EventHandler? NextRequested;
        public event EventHandler? PreviousRequested;
        public event EventHandler? StopRequested;

        // COM interop to get SMTC for a Win32 window handle
        [DllImport("api-ms-win-media-sysmt-l1-1-0.dll", EntryPoint = "GetForWindow",
            ExactSpelling = true, PreserveSig = false)]
        private static extern void GetSmtcForWindow(IntPtr appWindow,
            [In] ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object smtc);

        public bool Initialize(IntPtr hwnd)
        {
            try
            {
                Guid guid = typeof(SystemMediaTransportControls).GUID;
                GetSmtcForWindow(hwnd, ref guid, out object result);
                _smtc = (SystemMediaTransportControls)result;

                _smtc.IsEnabled = _enabled;
                _smtc.IsPlayEnabled = true;
                _smtc.IsPauseEnabled = true;
                _smtc.IsNextEnabled = true;
                _smtc.IsPreviousEnabled = true;
                _smtc.IsStopEnabled = true;

                _smtc.ButtonPressed += Smtc_ButtonPressed;
                _dispatcher = Dispatcher.CurrentDispatcher;
                _publish = PublishToSystem;
                return true;
            }
            catch
            {
                _smtc = null;
                return false;
            }
        }

        private void Smtc_ButtonPressed(SystemMediaTransportControls sender,
            SystemMediaTransportControlsButtonPressedEventArgs args) => HandleButton(args.Button);

        internal void HandleButton(SystemMediaTransportControlsButton button)
        {
            switch (button)
            {
                case SystemMediaTransportControlsButton.Stop:
                    StopRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case SystemMediaTransportControlsButton.Play:
                    PlayRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case SystemMediaTransportControlsButton.Pause:
                    PauseRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case SystemMediaTransportControlsButton.Next:
                    NextRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case SystemMediaTransportControlsButton.Previous:
                    PreviousRequested?.Invoke(this, EventArgs.Empty);
                    break;
            }
        }

        public void UpdatePlaybackState(bool isPlaying, bool isPaused)
        {
            if (!isPlaying && !isPaused) _metadataGeneration++;
            if (_smtc == null || !_enabled) return;
            if (isPlaying)
                _smtc.PlaybackStatus = MediaPlaybackStatus.Playing;
            else if (isPaused)
                _smtc.PlaybackStatus = MediaPlaybackStatus.Paused;
            else
                _smtc.PlaybackStatus = MediaPlaybackStatus.Stopped;
        }

        /// <summary>
        /// Publishes the current playback timeline (length + position) to SMTC. Pano Scrobbler
        /// desktop and other consumers need this to compute scrobble thresholds and draw a moving
        /// seek bar — without it the session looks "static" and never scrobbles. Cheap; safe to
        /// call ~once a second from the playback tick. Durations are clamped to non-negative.
        /// </summary>
        public void UpdateTimeline(double positionSec, double durationSec)
        {
            if (_smtc == null || !_enabled) return;
            if (durationSec <= 0) return;

            double pos = Math.Clamp(positionSec, 0, durationSec);
            try
            {
                _smtc.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
                {
                    StartTime = TimeSpan.Zero,
                    MinSeekTime = TimeSpan.Zero,
                    Position = TimeSpan.FromSeconds(pos),
                    MaxSeekTime = TimeSpan.FromSeconds(durationSec),
                    EndTime = TimeSpan.FromSeconds(durationSec)
                });
            }
            catch { /* timeline is best-effort */ }
        }

        public Task UpdateNowPlaying(string? artist, string? title, string? albumCoverPath) =>
            PublishLatestAsync(async () =>
            {
                RandomAccessStreamReference? thumbnail = null;
                if (!string.IsNullOrEmpty(albumCoverPath))
                {
                    try
                    {
                        var file = await global::Windows.Storage.StorageFile.GetFileFromPathAsync(albumCoverPath);
                        thumbnail = RandomAccessStreamReference.CreateFromFile(file);
                    }
                    catch { /* Publish the text even if the thumbnail cannot be opened. */ }
                }
                return new Metadata(artist, title, thumbnail);
            });

        /// <summary>
        /// Publishes a file's tags and cover. A CUE track passes its own artist and title, which win over
        /// the album file's tags.
        /// </summary>
        public void UpdateNowPlayingFromTags(string filePath, string? artistOverride = null, string? titleOverride = null)
            => _ = PublishLatestAsync(() => ReadMetadataAsync(filePath, artistOverride, titleOverride));

        private static async Task<Metadata> ReadMetadataAsync(string filePath, string? artistOverride, string? titleOverride)
        {
            string? artist = null, title = null;
            byte[]? picture = null;
            try
            {
                using var file = TagLib.File.Create(filePath);
                var tag = TagFields.Of(file);
                artist = TagFields.Artist(tag);
                title = tag.Title;
                if (tag.Pictures is { Length: > 0 } pictures) picture = pictures[0].Data.Data;
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(artistOverride)) artist = artistOverride;
            if (!string.IsNullOrWhiteSpace(titleOverride)) title = titleOverride;
            if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileNameWithoutExtension(filePath);
            if (picture is not { Length: > 0 }) return new Metadata(artist, title, null);

            var cover = new InMemoryRandomAccessStream();
            try
            {
                using var writer = new DataWriter(cover);
                writer.WriteBytes(picture);
                await writer.StoreAsync();
                writer.DetachStream();
                cover.Seek(0);
                return new Metadata(artist, title, RandomAccessStreamReference.CreateFromStream(cover), cover);
            }
            catch
            {
                cover.Dispose();
                return new Metadata(artist, title, null);
            }
        }

        internal async Task PublishLatestAsync(Func<Task<Metadata>> prepare)
        {
            var dispatcher = _dispatcher;
            if (dispatcher == null) return;
            Metadata? metadata = null;
            try
            {
                if (!dispatcher.CheckAccess())
                {
                    await dispatcher.InvokeAsync(() => PublishLatestAsync(prepare)).Task.Unwrap();
                    return;
                }
                var publish = _publish;
                if (_disposed || !_enabled || publish == null) return;
                long generation = ++_metadataGeneration;
                var prepared = await Task.Run(prepare).ConfigureAwait(false);
                metadata = prepared;
                await dispatcher.InvokeAsync(() =>
                {
                    if (generation != _metadataGeneration) return;
                    publish(prepared);
                    var previousCover = _publishedCover;
                    _publishedCover = prepared.OwnedCover;
                    metadata = null;
                    previousCover?.Dispose();
                });
            }
            catch { /* The media session is optional and can disappear during shutdown. */ }
            finally { metadata?.OwnedCover?.Dispose(); }
        }

        private void PublishToSystem(Metadata metadata)
        {
            var updater = _smtc!.DisplayUpdater;
            updater.Type = MediaPlaybackType.Music;
            updater.MusicProperties.Title = metadata.Title ?? "Unknown Title";
            updater.MusicProperties.Artist = metadata.Artist ?? "Unknown Artist";
            updater.Thumbnail = metadata.Thumbnail;
            updater.Update();
        }

        private void ClearPublishedCover()
        {
            try
            {
                if (_smtc != null) _smtc.DisplayUpdater.ClearAll();
            }
            catch { /* The OS may already have closed this session. */ }
            finally
            {
                _publishedCover?.Dispose();
                _publishedCover = null;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _metadataGeneration++;
            try
            {
                if (_smtc != null)
                {
                    _smtc.IsEnabled = false;
                    _smtc.ButtonPressed -= Smtc_ButtonPressed;
                }
            }
            finally { ClearPublishedCover(); }
        }
    }
}
