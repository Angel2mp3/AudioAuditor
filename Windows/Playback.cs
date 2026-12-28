using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using IOPath = System.IO.Path;
using AudioQualityChecker.Models;
using AudioQualityChecker.Services;
using AudioQualityChecker.Services.Scrobbling;

namespace AudioQualityChecker
{
    public partial class MainWindow
    {        // ═══════════════════════════════════════════
        //  Audio Player
        // ═══════════════════════════════════════════

        private void PlayPause_Click(object sender, RoutedEventArgs e)
            => TogglePlayback();

        private void RequestMediaPlay()
        {
            if (!_player.IsPlaying) TogglePlayback();
        }

        private void RequestMediaPause()
        {
            if (_player.IsPlaying) TogglePlayback();
        }

        private void TogglePlayback()
        {
            if (_mainWindowClosed) return;
            if (_player.IsPlaying)
            {
                _player.Pause();
                _playbackPausedSince ??= DateTime.UtcNow;
                _playerTimer.Stop();
                _pendingPlaybackVisual = false; // explicit pause overrides any in-flight skip visual

                // Fix: update cached playing state immediately to stop waveform progress advancing
                _isPlayingCached = false;

                UpdatePlayerUI();

                // Discord: show paused — use the actual playing file, not the grid selection
                var discordFile = _player.CurrentFile != null
                    ? _files.FirstOrDefault(f => string.Equals(f.FilePath, _player.CurrentFile, StringComparison.OrdinalIgnoreCase))
                    : null;
                _discord.UpdatePresence(discordFile?.Artist, discordFile?.Title, discordFile?.FileName,
                    _player.TotalDuration, _player.CurrentPosition, true);

                _smtc?.UpdatePlaybackState(false, true);
            }
            else if (_player.IsPaused)
            {
                _player.Resume();
                if (_playbackPausedSince is { } pausedAt) _playbackPausedTotal += DateTime.UtcNow - pausedAt;
                _playbackPausedSince = null;

                // Fix: restore cached playing state for smooth waveform interpolation
                _cachedPositionSec = _player.CurrentPosition.TotalSeconds;
                _cachedDurationSec = _player.TotalDuration.TotalSeconds;
                _cachedPositionTime = DateTime.UtcNow;
                _isPlayingCached = true;

                _playerTimer.Start();
                UpdatePlayerUI();

                // Discord: show playing again — use the actual playing file, not the grid selection
                var discordFile = _player.CurrentFile != null
                    ? _files.FirstOrDefault(f => string.Equals(f.FilePath, _player.CurrentFile, StringComparison.OrdinalIgnoreCase))
                    : null;
                _discord.UpdatePresence(discordFile?.Artist, discordFile?.Title, discordFile?.FileName,
                    _player.TotalDuration, _player.CurrentPosition, false);

                _smtc?.UpdatePlaybackState(true, false);
            }
            else if (!_pendingPlaybackVisual && _pendingPlayRequest == null && FileGrid.SelectedItem is AudioFileInfo file2)
            {
                PlayFile(file2, isManualSkip: true);
            }
        }

        private void Stop_Click(object sender, RoutedEventArgs e)
        {
            ClearEarlyCrossfade();
            _pendingPlaybackVisual = false; // explicit stop overrides any in-flight skip visual
            CancelPendingSkip();            // ...and a queued burst target must not fire afterwards
            _player.Stop();
            _playerTimer.Stop();
            StopWaveformAnimation();
            WaveformCanvas.Children.Clear();
            UpdatePlayerUI();
            _discord.ClearPresence();
            _smtc?.UpdatePlaybackState(false, false);
            _scrobbler.OnTrackEnded();
        }

        private void Rewind_Click(object sender, RoutedEventArgs e)
        {
            if (_player.IsPlaying || _player.IsPaused)
            {
                _player.SeekRelative(-5);
                _lastSeekTime = DateTime.UtcNow;
                _lastSeekTargetPosition = _player.CurrentPosition;
                // Immediately update the UI slider to reflect new position
                if (_player.TotalDuration.TotalSeconds > 0)
                    SeekSlider.Value = _player.CurrentPosition.TotalSeconds;
                UpdatePlayerTimeText();
            }
        }

        private void Forward_Click(object sender, RoutedEventArgs e)
        {
            if (_player.IsPlaying || _player.IsPaused)
            {
                _player.SeekRelative(5);
                _lastSeekTime = DateTime.UtcNow;
                _lastSeekTargetPosition = _player.CurrentPosition;
                // Immediately update the UI slider to reflect new position
                if (_player.TotalDuration.TotalSeconds > 0)
                    SeekSlider.Value = _player.CurrentPosition.TotalSeconds;
                UpdatePlayerTimeText();
            }
        }

        private void Shuffle_Click(object sender, RoutedEventArgs e)
        {
            _shuffleMode = !_shuffleMode;
            if (_shuffleMode)
            {
                // Reset the deck so a fresh shuffle starts immediately
                _shuffleEngine.Reset();
            }
            UpdateShuffleUI();
        }

        private void Loop_Click(object sender, RoutedEventArgs e)
        {
            CycleLoopMode();
        }

        private void CycleLoopMode()
        {
            ThemeManager.LoopMode = ThemeManager.LoopMode switch
            {
                LoopMode.Off => LoopMode.All,
                LoopMode.All => LoopMode.One,
                _ => LoopMode.Off
            };
            ThemeManager.SavePlayOptions();
            UpdateLoopUI();
        }

        private void UpdateLoopUI()
        {
            var mode = ThemeManager.LoopMode;
            var accent = (System.Windows.Media.Brush)FindResource("PlaybarAccentColor");
            var muted = (System.Windows.Media.Brush)FindResource("TextMuted");
            bool active = mode != LoopMode.Off;

            if (LoopIcon != null)
            {
                LoopIcon.Stroke = active ? accent : muted;
                LoopIcon.StrokeThickness = active ? 2.0 : 1.6;
            }
            if (LoopOneIndicator != null)
            {
                LoopOneIndicator.Visibility = mode == LoopMode.One ? Visibility.Visible : Visibility.Collapsed;
                LoopOneIndicator.Foreground = accent;
            }
            if (BtnLoop != null)
            {
                string tip = mode switch { LoopMode.All => "Loop: All", LoopMode.One => "Loop: One", _ => "Loop: Off" };
                BtnLoop.ToolTip = tip;
                System.Windows.Automation.AutomationProperties.SetName(BtnLoop, tip);
                if (active && accent is System.Windows.Media.SolidColorBrush scb)
                {
                    var glowColor = scb.Color;
                    glowColor.A = 40;
                    BtnLoop.Background = new System.Windows.Media.SolidColorBrush(glowColor);
                }
                else
                {
                    BtnLoop.Background = System.Windows.Media.Brushes.Transparent;
                }
            }

            // NP panel
            NpUpdateLoopIcon();
        }

        private void NpUpdateLoopIcon()
        {
            if (NpLoopIcon == null) return;
            var mode = ThemeManager.LoopMode;
            var activeColor = NpGetIconBrush(true);
            var inactiveColor = NpGetIconBrush(false);
            bool active = mode != LoopMode.Off;
            NpLoopIcon.Stroke = active ? activeColor : inactiveColor;
            if (NpLoopOneIndicator != null)
            {
                NpLoopOneIndicator.Visibility = mode == LoopMode.One ? Visibility.Visible : Visibility.Collapsed;
                NpLoopOneIndicator.Foreground = activeColor;
            }
            if (NpLoopBtn != null)
            {
                NpLoopBtn.ToolTip = mode switch { LoopMode.All => "Loop: All", LoopMode.One => "Loop: One", _ => "Loop: Off" };
                NpSetToggleBg(NpLoopBtn, active);
            }
        }

        private void UpdateShuffleUI()
        {
            if (ShuffleIcon != null)
            {
                var accent = (System.Windows.Media.Brush)FindResource("PlaybarAccentColor");
                var muted = (System.Windows.Media.Brush)FindResource("TextMuted");
                ShuffleIcon.Stroke = _shuffleMode ? accent : muted;
                ShuffleIcon.StrokeThickness = _shuffleMode ? 2.6 : 2.2;

                // Update the button background to clearly show active state
                if (BtnShuffle != null)
                {
                    if (_shuffleMode && accent is System.Windows.Media.SolidColorBrush scb)
                    {
                        var glowColor = scb.Color;
                        glowColor.A = 40; // ~15% opacity
                        BtnShuffle.Background = new System.Windows.Media.SolidColorBrush(glowColor);
                    }
                    else
                    {
                        BtnShuffle.Background = System.Windows.Media.Brushes.Transparent;
                    }
                }
            }

            _miniPlayerWindow?.UpdateShuffleState(_shuffleMode);
        }

        /// <summary>
        /// Picks the next track from the shuffled deck. Rebuilds the deck when exhausted,
        /// ensuring every track plays once before any repeats.
        /// </summary>
        private AudioFileInfo? PickRandomTrack(List<AudioFileInfo> items)
        {
            return _shuffleEngine.PickNext(items, FindCurrentTrack(items));
        }

        private List<AudioFileInfo> GetUpcomingTracks(int maxCount)
        {
            var upcoming = new List<AudioFileInfo>();
            if (maxCount <= 0)
                return upcoming;

            for (int i = FindPlayableQueueIndex(_queue); i >= 0; i = FindPlayableQueueIndex(_queue, i + 1))
            {
                upcoming.Add(_queue[i]);
                if (upcoming.Count >= maxCount)
                    return upcoming;
            }

            var view = _filteredView;
            if (view == null)
                return upcoming;

            var loop = ThemeManager.LoopMode;
            if (loop == LoopMode.One)
            {
                var current = FindCurrentTrack(EnumeratePreviewRows(view));
                if (current != null && current.Status != AudioStatus.Corrupt)
                {
                    while (upcoming.Count < maxCount)
                        upcoming.Add(current);
                }
                return upcoming;
            }

            if (_shuffleMode)
            {
                var items = view.Cast<AudioFileInfo>().ToList();
                if (items.Count == 0) return upcoming;
                foreach (var track in PeekShuffleTracks(items, maxCount - upcoming.Count))
                    upcoming.Add(track);
                return upcoming;
            }

            string? currentPath = _player.CurrentFile;
            if (currentPath == null)
                return upcoming;

            bool foundCurrent = false;
            var rows = EnumeratePreviewRows(view);
            foreach (var candidate in rows)
            {
                if (!foundCurrent)
                {
                    foundCurrent = string.Equals(candidate.FilePath, currentPath, StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (candidate.Status == AudioStatus.Corrupt)
                    continue;
                upcoming.Add(candidate);
                if (upcoming.Count >= maxCount)
                    return upcoming;
            }

            // A filtered-out track starts from the head. Loop All wraps through the anchor once.
            if (!foundCurrent || loop == LoopMode.All)
            {
                foreach (var candidate in rows)
                {
                    if (candidate.Status != AudioStatus.Corrupt)
                        upcoming.Add(candidate);
                    if (upcoming.Count >= maxCount || foundCurrent && string.Equals(candidate.FilePath, currentPath, StringComparison.OrdinalIgnoreCase))
                        break;
                }
            }

            return upcoming;
        }

        private static IEnumerable<AudioFileInfo> EnumeratePreviewRows(ICollectionView view)
        {
            // The library's folder groups have one level. Walk the leaves directly, since the
            // grouped view's enumerator traverses the grouping hierarchy for every preview.
            if (view.Groups is { } groups && view.GroupDescriptions.Count == 1
                && view.GroupDescriptions[0] is PropertyGroupDescription { PropertyName: nameof(AudioFileInfo.FolderPath) })
            {
                foreach (CollectionViewGroup group in groups)
                {
                    var items = group.Items;
                    for (int i = 0; i < items.Count; i++)
                        yield return (AudioFileInfo)items[i];
                }
            }
            else
            {
                foreach (AudioFileInfo row in view)
                    yield return row;
            }
        }

        private AudioFileInfo? FindCurrentTrack(IEnumerable<AudioFileInfo> items)
        {
            string? currentPath = CurrentTrackAnchorPath();
            if (currentPath == null)
                return null;

            return items.FirstOrDefault(f => string.Equals(f.FilePath, currentPath, StringComparison.OrdinalIgnoreCase));
        }

        private IEnumerable<AudioFileInfo> PeekShuffleTracks(List<AudioFileInfo> items, int count)
        {
            return _shuffleEngine.PeekUpcoming(
                items,
                count,
                FindCurrentTrack(items),
                ThemeManager.LoopMode == LoopMode.All);
        }

        private void PrevTrack_Click(object sender, RoutedEventArgs e)
        {
            ClearEarlyCrossfade();
            var now = DateTime.UtcNow;
            bool isPlaying = _player.IsPlaying || _player.IsPaused;

            // If currently playing and more than 1.5s since last prev-click,
            // restart the current song instead of going back
            if (isPlaying && _player.CurrentPosition.TotalSeconds > 3
                && (now - _lastPrevClickTime).TotalSeconds > 1.5)
            {
                _lastPrevClickTime = now;
                _player.Seek(0);
                SeekSlider.Value = 0;
                UpdatePlayerTimeText();
                return;
            }

            _lastPrevClickTime = now;

            // Use playback history to go back to the previously played track
            if (_playHistoryIndex > 0)
            {
                _playHistoryIndex--;
                var prevFile = _playHistory[_playHistoryIndex];
                FileGrid.SelectedItem = prevFile;
                FileGrid.ScrollIntoView(prevFile);
                if (prevFile.Status != AudioStatus.Corrupt)
                {
                    _navigatingHistory = true;
                    PlayFile(prevFile, isManualSkip: true);
                    _navigatingHistory = false;
                }
                return;
            }

            // No history available — fall back to list-based navigation
            var items = _filteredView?.Cast<AudioFileInfo>().ToList();
            if (items == null || items.Count == 0) return;

            int currentIdx = -1;
            string? anchorPath = CurrentTrackAnchorPath();
            if (anchorPath != null)
                currentIdx = items.FindIndex(f => string.Equals(f.FilePath, anchorPath, StringComparison.OrdinalIgnoreCase));
            else if (FileGrid.SelectedItem is AudioFileInfo sel)
                currentIdx = items.IndexOf(sel);

            int prevIdx = currentIdx - 1;
            if (prevIdx < 0) prevIdx = items.Count - 1;

            var prevListFile = items[prevIdx];
            FileGrid.SelectedItem = prevListFile;
            FileGrid.ScrollIntoView(prevListFile);
            if (prevListFile.Status != AudioStatus.Corrupt)
                PlayFile(prevListFile, isManualSkip: true);
        }

        private void NextTrack_Click(object sender, RoutedEventArgs e)
        {
            AdvanceToNextTrack(isManualSkip: true, preserveCrossfadeGuard: false);
        }

        private static int FindPlayableQueueIndex(IReadOnlyList<AudioFileInfo> queue, int start = 0)
        {
            for (int i = start; i < queue.Count; i++)
                if (queue[i].Status != AudioStatus.Corrupt) return i;
            return -1;
        }

        internal static AudioFileInfo? ConsumePlayableQueueHead(ObservableCollection<AudioFileInfo> queue, AudioFileInfo? expected = null)
        {
            int index = FindPlayableQueueIndex(queue);
            var next = index < 0 ? null : queue[index];
            if (expected != null && !ReferenceEquals(next, expected)) return null;
            int count = index < 0 ? queue.Count : index + 1;
            for (int i = 0; i < count; i++) queue.RemoveAt(0);
            return next;
        }

        internal static AudioFileInfo? ConsumePreparedQueueTrack(ObservableCollection<AudioFileInfo> queue, AudioFileInfo expected)
        {
            if (ConsumePlayableQueueHead(queue, expected) is { } head) return head;
            for (int index = 0; index < queue.Count; index++)
            {
                if (!ReferenceEquals(queue[index], expected)) continue;
                queue.RemoveAt(index);
                return expected;
            }
            return null;
        }

        internal static AudioFileInfo? FindNextSequentialTrack(IReadOnlyList<AudioFileInfo> items, int currentIndex, bool wrap)
        {
            int index = currentIndex + 1;
            for (int inspected = 0; inspected < items.Count; inspected++, index++)
            {
                if (index >= items.Count)
                {
                    if (!wrap) return null;
                    index = 0;
                }
                if (items[index].Status != AudioStatus.Corrupt) return items[index];
            }
            return null;
        }

        private void ClearEarlyCrossfade()
        {
            _crossfadeEarlyTriggered = false;
            _crossfadeTargetPath = null;
        }

        private void AdvanceToNextTrack(bool isManualSkip, bool preserveCrossfadeGuard, AudioFileInfo? failed = null)
        {
            if (!preserveCrossfadeGuard)
                ClearEarlyCrossfade();
            // Check queue first
            if (ConsumePlayableQueueHead(_queue) is { } nextFile)
            {
                FileGrid.SelectedItem = nextFile;
                FileGrid.ScrollIntoView(nextFile);
                PlayFile(nextFile, isManualSkip, preserveCrossfadeGuard);
                return;
            }

            var items = _filteredView?.Cast<AudioFileInfo>().ToList();
            if (items == null || items.Count == 0) return;

            if (_shuffleMode)
            {
                if (failed != null) items.RemoveAll(row => ReferenceEquals(row, failed));
                var candidate = PickRandomTrack(items);
                if (candidate != null)
                {
                    FileGrid.SelectedItem = candidate;
                    FileGrid.ScrollIntoView(candidate);
                    if (candidate.Status != AudioStatus.Corrupt)
                        PlayFile(candidate, isManualSkip, preserveCrossfadeGuard);
                }
                return;
            }

            int currentIdx = failed == null ? -1 : items.IndexOf(failed);
            if (currentIdx < 0)
            {
                string? anchorPath = failed?.FilePath ?? CurrentTrackAnchorPath();
                if (anchorPath != null)
                    currentIdx = items.FindIndex(f => string.Equals(f.FilePath, anchorPath, StringComparison.OrdinalIgnoreCase));
                else if (FileGrid.SelectedItem is AudioFileInfo sel)
                    currentIdx = items.IndexOf(sel);
            }

            var nextInList = FindNextSequentialTrack(items, currentIdx,
                wrap: isManualSkip || ThemeManager.LoopMode == LoopMode.All);
            if (nextInList == null) return;
            FileGrid.SelectedItem = nextInList;
            FileGrid.ScrollIntoView(nextInList);
            PlayFile(nextInList, isManualSkip, preserveCrossfadeGuard);
        }

        private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            _player.Volume = (float)(VolumeSlider.Value / 100.0);

            // Raising the volume IS an unmute. Without this _isMuted stayed latched until the icon
            // was clicked again: the Now Playing icon (which ORs in _isMuted) kept drawing the muted
            // glyph at full volume, the new level was never persisted, and the next icon click
            // "unmuted" back to the stale pre-mute level.
            if (_isMuted && VolumeSlider.Value > 0)
                _isMuted = false;

            // Persist volume so it's restored across sessions. Skip the save while muted
            // (mute writes 0 to the slider — we want the user's pre-mute level to survive).
            // Also skip it while the window is being built: the XAML default of 100 raises this event
            // before the saved level is restored, and used to overwrite it on every launch.
            if (!_isMuted && IsInitialized)
            {
                ThemeManager.Volume = VolumeSlider.Value;
                ThemeManager.SavePlayOptionsDebounced();
            }
            if (VolumeLabel != null)
                VolumeLabel.Text = $"{(int)VolumeSlider.Value}%";
            if (VolumeIconPath != null)
            {
                double v = VolumeSlider.Value;
                VolumeIconPath.Data = v <= 0 ? VolumeIconMuted
                                    : v < 34  ? VolumeIconLow
                                    : v < 67  ? VolumeIconMedium
                                              : VolumeIconHigh;
            }

            // Mirror onto the Now Playing slider. Both screens share one volume, but only NP pushed
            // its value down to here — dragging the main slider left the NP icon on the old level.
            // Setting an identical value raises no ValueChanged, so the NP handler's write back to
            // this slider terminates instead of looping.
            if (NpVolumeSlider != null && NpVolumeSlider.Value != VolumeSlider.Value)
                NpVolumeSlider.Value = VolumeSlider.Value;
            NpUpdateVolumeIcon();
            _miniPlayerWindow?.SyncVolume(VolumeSlider.Value);
        }

        // Parsed once and frozen. Geometry.Parse walks the path mini-language and builds a fresh
        // PathGeometry every call — it was running on every volume ValueChanged, i.e. per pixel of
        // drag, to produce one of four constant shapes.
        private static readonly Geometry VolumeIconMuted =
            ParseFrozen("M 2,5 L 5,5 L 9,2 L 9,14 L 5,11 L 2,11 Z M 12,5 L 15,8 M 15,5 L 12,8");
        private static readonly Geometry VolumeIconLow =
            ParseFrozen("M 2,5 L 5,5 L 9,2 L 9,14 L 5,11 L 2,11 Z M 11,6 Q 12.5,8 11,10");
        private static readonly Geometry VolumeIconMedium =
            ParseFrozen("M 2,5 L 5,5 L 9,2 L 9,14 L 5,11 L 2,11 Z M 11,5 Q 13,8 11,11 M 13,3.5 Q 15.5,8 13,12.5");
        private static readonly Geometry VolumeIconHigh =
            ParseFrozen("M 2,5 L 5,5 L 9,2 L 9,14 L 5,11 L 2,11 Z M 11,5 Q 13,8 11,11 M 13,3 Q 16,8 13,13 M 15,1 Q 19,8 15,15");

        private static Geometry ParseFrozen(string path)
        {
            var g = Geometry.Parse(path);
            g.Freeze();
            return g;
        }

        private void VolumeIcon_Click(object sender, MouseButtonEventArgs e)
        {
            if (_isMuted)
            {
                // Unmute: restore previous volume
                _isMuted = false;
                VolumeSlider.Value = _preMuteVolume;
            }
            else
            {
                // Mute: save current volume and set to 0
                _isMuted = true;
                _preMuteVolume = VolumeSlider.Value;
                VolumeSlider.Value = 0;
            }
        }

        private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            // During drag, only update visual position — actual seek happens on release
            // This prevents audio stuttering from rapid seek calls
            UpdateWaveformProgress();
        }

        private void SeekSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            // Detect thumb click vs track click by checking if the mouse is over the thumb
            var thumb = FindVisualChild<System.Windows.Controls.Primitives.Thumb>(SeekSlider);
            if (thumb != null)
            {
                var pos = e.GetPosition(thumb);
                // Add a small padding around the thumb for easier grabbing
                if (pos.X >= -4 && pos.X <= thumb.ActualWidth + 4 &&
                    pos.Y >= -4 && pos.Y <= thumb.ActualHeight + 4)
                {
                    _isSeeking = true;
                    return; // Let the Slider handle thumb drag normally
                }
            }

            // Track click — compute position and seek immediately to avoid snap-back races
            if (SeekSlider.ActualWidth > 0 && _player.TotalDuration.TotalSeconds > 0)
            {
                _isSeeking = true;
                CommitPlayerSeek(SeekBarInput.PositionSeconds(SeekSlider, e, _player.TotalDuration.TotalSeconds));
            }
            e.Handled = true;
        }

        private void SeekSlider_MouseUp(object sender, MouseButtonEventArgs e)
        {
            // For track clicks, the seek already happened on mouse down — just clear the flag.
            // For thumb drags, DragCompleted handles the seek and clears the flag.
            var thumb = FindVisualChild<System.Windows.Controls.Primitives.Thumb>(SeekSlider);
            if (thumb == null || !thumb.IsDragging)
            {
                _isSeeking = false;
                UpdateWaveformProgress();
                NpRenderPlaybarStyle();
            }
        }

        private void SeekSlider_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (_player.TotalDuration.TotalSeconds > 0 && SeekSlider.Maximum > 0)
            {
                double pos = SeekSlider.Value / SeekSlider.Maximum * _player.TotalDuration.TotalSeconds;
                CommitPlayerSeek(pos);
            }
            _isSeeking = false;
            UpdateWaveformProgress();
            NpRenderPlaybarStyle();
        }

        private void SeekSlider_MouseMove(object sender, MouseEventArgs e)
        {
            UpdateSeekTooltip(SeekSlider, e);
        }

        private void CommitPlayerSeek(double seconds)
        {
            _player.Seek(seconds);
            _lastSeekTime = DateTime.UtcNow;
            _lastSeekTargetPosition = TimeSpan.FromSeconds(seconds);
            _cachedPositionSec = seconds;
            _cachedPositionTime = _lastSeekTime;
            SeekSlider.Maximum = NpSeekSlider.Maximum = _player.TotalDuration.TotalSeconds;
            SeekSlider.Value = NpSeekSlider.Value = seconds;
            _npCurrentLyricIndex = -1;
            NpUpdateLyricHighlight(_lastSeekTargetPosition);
            UpdatePlayerTimeText();
            UpdateWaveformProgress();
            NpRenderPlaybarStyle();
        }

        private void UpdateSeekTooltip(Slider slider, MouseEventArgs e)
        {
            if (_player.TotalDuration.TotalSeconds <= 0 || slider.ActualWidth <= 0) return;
            double mouseX = e.GetPosition(slider).X;
            double ratio = Math.Clamp(mouseX / slider.ActualWidth, 0, 1);
            var hoverTime = TimeSpan.FromSeconds(ratio * _player.TotalDuration.TotalSeconds);
            slider.ToolTip = FormatTime(hoverTime);
        }

        // Tracks consecutive PlayFile failures so a single bad file doesn't stop the queue
        // and a queue full of bad files doesn't cause unbounded recursion.
        private int _consecutiveFailedPlays;
        private const int MaxConsecutiveFailedPlays = 3;

        // Serialize decoder preparation and collapse rapid requests to the latest target.
        // A deliberate skip starts immediately; a burst settles for 80 ms before opening its final decoder.
        private int _playFileBusy;
        private AudioFileInfo? _pendingPlayRequest;
        private bool _pendingIsManualSkip;
        private bool _pendingPreserveCrossfade;
        // Prev walks _playHistory and sets _navigatingHistory around its PlayFile call so the track
        // isn't re-appended. A collapsed skip loads later, long after that flag has been cleared, so
        // the flag has to travel with the queued request or a Prev burst rewrites its own history.
        private bool _pendingNavigatingHistory;
        // Stamped when a real load STARTS (not when it finishes) — it answers "how long since the
        // last track the user actually got", which is what decides whether a click is a fresh skip
        // or part of a burst. Stamping it at completion instead made a slow load push every later
        // click into burst mode, and made the drain fight its own cooldown.
        private long _lastPlayFileTickMs;
        // Absolute deadline for the queued burst target: the last click's time + SkipSettleMs.
        private long _pendingDeadlineMs;
        private const int SkipSettleMs = 80;
        private DispatcherTimer? _skipSettleTimer;

        // True while a PlayFile load is in flight. PlayFile stops the current track and loads the
        // next decoder on a background thread, so _player.IsPlaying briefly reads false mid-skip.
        // Without this, the 50ms NP/player UI tick flips the play→pause icon backward for that
        // window (the "skip makes the play button look paused, then jumps" report). The icon
        // honours this flag so it keeps showing the playing state through the load.
        private bool _pendingPlaybackVisual;

        private static PlaybackSettingsSnapshot CreatePlaybackSettingsSnapshot()
        {
            return PlaybackSettingsSnapshot.From(new ThemeManagerSettings());
        }

        // Memo for the currently playing row. PlayerTimer_Tick fires every 50ms and the Discord
        // block used to scan the entire _files list on every one of them — 20·N ordinal string
        // comparisons per second on the UI thread for a value that only changes on track change.
        private string? _playingFileLookupPath;
        private AudioFileInfo? _playingFileLookupResult;

        private AudioFileInfo? FindPlayingFileCached()
        {
            string? current = _player.CurrentFile;
            if (current == null)
            {
                _playingFileLookupPath = null;
                _playingFileLookupResult = null;
                return null;
            }

            if (!string.Equals(_playingFileLookupPath, current, StringComparison.OrdinalIgnoreCase))
            {
                _playingFileLookupPath = current;
                _playingFileLookupResult = _files.FirstOrDefault(
                    f => string.Equals(f.FilePath, current, StringComparison.OrdinalIgnoreCase));
            }
            return _playingFileLookupResult;
        }

        // Bumped for every request, including queued requests and explicit cancellation.
        private int _loadGeneration;
        private PlaybackStartupTrace.Request? _pendingStartMeasurement;

        internal Func<string, CancellationToken, AudioPlayer.PreparedTrack>? PlaybackPreparer { get; set; }
        internal Action<AudioPlayer.PreparedTrack, PlaybackSettingsSnapshot, bool>? PlaybackStarter { get; set; }
        private CancellationTokenSource? _playbackLoadCts;
        private int _pendingPlayGeneration;

        private void PlayFile(AudioFileInfo file, bool isManualSkip = false, bool preserveCrossfadeGuard = false)
        {
            if (_mainWindowClosed || !CanUseReportAudio(file)) return;
            if (preserveCrossfadeGuard) _crossfadeTargetPath = file.FilePath;
            int generation = Interlocked.Increment(ref _loadGeneration);
            AudioDefectMarkersCanvas.Children.Clear();
            _playbackLoadCts?.Cancel();
            _npColorGeneration++;
            _npPreloadCts?.Cancel();
            StartPlaybackRequest(file, generation, isManualSkip, preserveCrossfadeGuard);
        }

        private void StartPlaybackRequest(AudioFileInfo file, int generation, bool isManualSkip, bool preserveCrossfadeGuard)
        {
            using var startupMeasurement = PlaybackStartupTrace.Begin(file.FilePath);
            PlaybackStartupTrace.Mark("selection");
            if (_mainWindowClosed || generation != Volatile.Read(ref _loadGeneration)) return;
            long nowMs = Environment.TickCount64;
            if (Interlocked.Exchange(ref _playFileBusy, 1) == 1)
            {
                QueuePendingPlay(file, generation, isManualSkip, preserveCrossfadeGuard);
                return;
            }
            if (nowMs - _lastPlayFileTickMs < SkipSettleMs)
            {
                Interlocked.Exchange(ref _playFileBusy, 0);
                QueuePendingPlay(file, generation, isManualSkip, preserveCrossfadeGuard);
                return;
            }

            _lastPlayFileTickMs = nowMs;
            PlaybackStartupTrace.Mark("load-begin");
            _pendingPlayRequest = null;
            _skipSettleTimer?.Stop();
            if (!preserveCrossfadeGuard) ClearEarlyCrossfade();
            BeginTrackArtworkWork();
            NpBeginTrackTransition(file.FilePath);
            _pendingPlaybackVisual = true;
            bool navigatingHistory = _navigatingHistory;
            var cancellation = new CancellationTokenSource();
            _playbackLoadCts = cancellation;
            bool asyncHandoff = false;
            try
            {
                var settings = CreatePlaybackSettingsSnapshot();
                if (_defectPlaybackRequest is { } inspection && inspection.Generation == generation && ReferenceEquals(inspection.Row, file))
                    settings = settings with { CrossfadeEnabled = false };
                bool crossfade = settings.CrossfadeEnabled && _player.IsPlaying
                    && (!isManualSkip || settings.CrossfadeOnManualSkip);
                if (!crossfade)
                {
                    PlaybackStartupTrace.Mark("stop-begin");
                    // Stop on the dispatcher before opening a decoder, so the outgoing track cannot advance the queue.
                    _player.BeginTrackReplacement();
                    _player.Stop();
                    PlaybackStartupTrace.Mark("stop-end");
                    _playerTimer.Stop();
                }
                _player.SetUserVolume((float)(VolumeSlider.Value / 100.0));
                asyncHandoff = true;
                Task.Run(() =>
                {
                    AudioPlayer.PreparedTrack? prepared = null;
                    Exception? error = null;
                    PlaybackStartupTrace.Mark("worker-begin", generation.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    try
                    {
                        prepared = PlaybackPreparer != null
                            ? PlaybackPreparer(file.FilePath, cancellation.Token)
                            : _player.PreparePlayback(file.FilePath, cancellation.Token, settings);
                    }
                    catch (Exception ex) { error = ex; }

                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            if (_mainWindowClosed || generation != Volatile.Read(ref _loadGeneration)
                                || cancellation.IsCancellationRequested) return;
                            if (error != null) { HandlePlayFailure(file, error, generation); return; }
                            if (prepared == null) return;
                            PlaybackStartupTrace.Mark("ui-handoff-begin");
                            // Only an accepted request may activate an output device; workers never start playback.
                            if (PlaybackStarter != null) PlaybackStarter(prepared, settings, crossfade);
                            else _player.PlayPrepared(prepared, settings.AudioNormalization, settings, crossfade);
                            if (!navigatingHistory)
                            {
                                if (_playHistoryIndex >= 0 && _playHistoryIndex < _playHistory.Count - 1)
                                    _playHistory.RemoveRange(_playHistoryIndex + 1, _playHistory.Count - _playHistoryIndex - 1);
                                _playHistory.Add(file);
                                _playHistoryIndex = _playHistory.Count - 1;
                            }
                            ApplyPlaybackTrackUi(file);
                            PlaybackStartupTrace.Mark("ui-handoff-end");
                            _consecutiveFailedPlays = 0;
                            PreloadNextTrackData();
                        }
                        catch (Exception ex)
                        {
                            if (generation == Volatile.Read(ref _loadGeneration))
                                HandlePlayFailure(file, ex, generation);
                        }
                        finally
                        {
                            prepared?.Dispose();
                            if (ReferenceEquals(_playbackLoadCts, cancellation)) _playbackLoadCts = null;
                            cancellation.Dispose();
                            Interlocked.Exchange(ref _playFileBusy, 0);
                            RestartSkipSettleTimer();
                        }
                    }), DispatcherPriority.Input);
                });
            }
            catch (Exception ex) { HandlePlayFailure(file, ex, generation); }
            finally
            {
                if (!asyncHandoff)
                {
                    _playbackLoadCts = null;
                    cancellation.Dispose();
                    Interlocked.Exchange(ref _playFileBusy, 0);
                    RestartSkipSettleTimer();
                }
            }
        }

        /// <summary>Shared playback-failure handling: auto-skip a few bad files, then surface a dialog.</summary>
        private void HandlePlayFailure(AudioFileInfo file, Exception ex, int generation)
        {
            if (_mainWindowClosed || generation != Volatile.Read(ref _loadGeneration)) return;
            ClearEarlyCrossfade();
            _pendingPlaybackVisual = false;
            _consecutiveFailedPlays++;
            string fileName = file?.FileName ?? Path.GetFileName(file?.FilePath ?? "(unknown)");
            string filePath = file?.FilePath ?? "";

            if (_consecutiveFailedPlays < MaxConsecutiveFailedPlays)
            {
                // Auto-advance past the bad file so a single unsupported track doesn't halt the queue.
                System.Diagnostics.Debug.WriteLine($"[PlayFile] '{fileName}' failed ({ex.GetType().Name}: {ex.Message}) — auto-skipping ({_consecutiveFailedPlays}/{MaxConsecutiveFailedPlays})");
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_mainWindowClosed || generation != Volatile.Read(ref _loadGeneration)) return;
                    FileGrid.SelectedItem = file;
                    AdvanceToNextTrack(isManualSkip: false, preserveCrossfadeGuard: false, failed: file);
                }));
            }
            else
            {
                _consecutiveFailedPlays = 0;
                // Give up — clear the optimistic playing visual so the icon reflects reality.
                _pendingPlaybackVisual = false;
                ErrorDialog.Show(
                    "Playback Error",
                    $"Cannot play this file:\n{fileName}\n\n{ex.Message}\n\nPath: {filePath}",
                    this);
            }
        }

        /// <summary>
        /// Records the latest target of a click burst without loading it. The grid selection was
        /// already moved by the caller; here we mirror it in the playbar/Now Playing text so the
        /// skip looks instant and push the settle deadline out.
        /// </summary>
        private void QueuePendingPlay(AudioFileInfo file, int generation, bool isManualSkip, bool preserveCrossfade)
        {
            // A genuinely new click pushes the deadline out. A re-queue of the SAME target (the
            // settle timer fired while a load was still in flight) must not, or a long load would
            // keep resetting the clock and the target would never get to play.
            bool sameTarget = ReferenceEquals(_pendingPlayRequest, file);
            if (!sameTarget)
                _pendingDeadlineMs = Environment.TickCount64 + SkipSettleMs;

            _pendingPlayRequest = file;
            _pendingPlayGeneration = generation;
            _pendingStartMeasurement = PlaybackStartupTrace.Current.Value;
            PlaybackStartupTrace.Mark("queued");
            _pendingIsManualSkip = isManualSkip;
            _pendingPreserveCrossfade = preserveCrossfade;
            _pendingNavigatingHistory = _navigatingHistory;
            _player.CancelPendingDecoderOpen();

            ShowPendingTrackText(file);
            RestartSkipSettleTimer();
        }

        /// <summary>
        /// (Re)arms the settle timer. Every collapsed click restarts it, so the queued target only
        /// loads once the user stops clicking. A no-op when nothing is queued.
        /// </summary>
        private void RestartSkipSettleTimer()
        {
            if (_pendingPlayRequest == null) return;

            if (_skipSettleTimer == null)
            {
                _skipSettleTimer = new DispatcherTimer(DispatcherPriority.Input)
                {
                    Interval = TimeSpan.FromMilliseconds(SkipSettleMs)
                };
                _skipSettleTimer.Tick += (_, _) =>
                {
                    _skipSettleTimer!.Stop();
                    DrainPendingPlayRequest();
                };
            }

            // Fire on the deadline set by the last click, not SkipSettleMs from now — otherwise a
            // load finishing after the deadline has already passed would add another full window.
            // The cooldown gate in PlayFile has to be part of that deadline too: arming purely off
            // _pendingDeadlineMs meant that once it had passed, remaining went negative, the timer
            // re-armed at 1ms, the drain bounced straight back off the cooldown, and the pair spun
            // at ~1kHz on the dispatcher for the rest of the settle window.
            long earliest = Math.Max(_pendingDeadlineMs, _lastPlayFileTickMs + SkipSettleMs);
            long remaining = earliest - Environment.TickCount64;
            _skipSettleTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, remaining));
            _skipSettleTimer.Stop();
            _skipSettleTimer.Start();
        }


        /// <summary>
        /// Cheap text-only feedback for a queued skip — no cover, palette, lyrics or waveform work.
        /// ApplyPlaybackTrackUi overwrites all of it when the real load lands.
        /// </summary>
        private void ShowPendingTrackText(AudioFileInfo file)
        {
            _pendingPlaybackVisual = true;

            if (!string.IsNullOrEmpty(file.FilePath))
                PlayerFileText.Text = file.IsCueVirtualTrack ? file.FileName : IOPath.GetFileName(file.FilePath);

            var displayTitle = file.Title
                ?? (file.FileName != null ? IOPath.GetFileNameWithoutExtension(file.FileName) : null)
                ?? "Unknown";
            NpSongTitle.Text = displayTitle;
            NpBigTitle.Text = displayTitle;
            NpSongArtist.Text = file.Artist ?? "";
        }

        /// <summary>
        /// Drops a queued burst target. Called whenever the user explicitly takes playback over
        /// (Stop, Clear All, or closing the window) so a stale load cannot restart playback.
        /// </summary>
        private void CancelPendingSkip()
        {
            Interlocked.Increment(ref _loadGeneration);
            _npColorGeneration++;
            _playbackLoadCts?.Cancel();
            _npPreloadCts?.Cancel();
            _pendingPlaybackVisual = false;
            _skipSettleTimer?.Stop();
            _pendingStartMeasurement = null;
            _pendingPlayRequest = null;
            try { _player.DisposePreparedDecoder(); } catch { }
        }

        // Replays the latest queued PlayFile target once the burst settles.
        private void DrainPendingPlayRequest()
        {
            var pending = _pendingPlayRequest;
            if (pending == null) return;
            // A load is still in flight — PlayFile would only bounce off the busy guard and re-queue
            // this same request, re-arming the timer for another immediate tick. Its continuation
            // already calls RestartSkipSettleTimer(), so dropping this tick loses nothing.
            if (System.Threading.Volatile.Read(ref _playFileBusy) == 1) return;
            bool manual = _pendingIsManualSkip;
            bool preserve = _pendingPreserveCrossfade;
            bool navigatingHistory = _pendingNavigatingHistory;
            // Deliberately NOT cleared here — PlayFile clears it when it commits to a real load. If
            // the load guard is still held, PlayFile re-queues this same instance and QueuePendingPlay
            // recognises it by reference, keeping the original deadline instead of pushing it out.

            bool previous = _navigatingHistory;
            _navigatingHistory = navigatingHistory;
            using var pendingMeasurement = new PlaybackStartupTrace.Scope(_pendingStartMeasurement);
            try { StartPlaybackRequest(pending, _pendingPlayGeneration, manual, preserve); }
            finally { _navigatingHistory = previous; }
        }

        /// <summary>
        /// Track that navigation should advance from. While a burst target is queued the player is
        /// still on the previous track, so anchoring on <see cref="AudioPlayer.CurrentFile"/> alone
        /// would re-pick the track already pending and the burst would under-advance.
        /// </summary>
        private string? CurrentTrackAnchorPath() => _pendingPlayRequest?.FilePath ?? _player.CurrentFile;

        private void ApplyPlaybackTrackUi(AudioFileInfo file, bool updateQueuePopup = false, bool deferHeavyUi = true)
        {
            int requestGeneration = Volatile.Read(ref _loadGeneration);
            Dispatcher.BeginInvoke(new Action(() => AudioDefectPlaybackReady(file, requestGeneration)));
            // Load finished and real playback state is now established — drop the optimistic
            // playing-state visual used to suppress the mid-skip icon flicker.
            _pendingPlaybackVisual = false;

            // Record previous track stats before switching
            RecordPlaybackStats();

            double duration = _player.TotalDuration.TotalSeconds;
            _cachedPositionSec = _player.CurrentPosition.TotalSeconds;
            _cachedDurationSec = duration;
            _cachedPositionTime = DateTime.UtcNow;
            _isPlayingCached = _player.IsPlaying;
            _playbackStartTime = DateTime.UtcNow;
            _playbackPausedTotal = TimeSpan.Zero;
            _playbackPausedSince = null;
            _playbackTrack = file;

            // Update taskbar description
            string artist = string.IsNullOrEmpty(file.Artist) ? "Unknown Artist" : file.Artist;
            string title = string.IsNullOrEmpty(file.Title) ? file.FileName ?? "Unknown" : file.Title;
            TaskbarInfo.Description = $"{title} — {artist}";

            SeekSlider.Maximum = duration;
            if (!_isSeeking)
                SeekSlider.Value = Math.Clamp(_cachedPositionSec, 0, Math.Max(0, duration));

            NpSeekSlider.ValueChanged -= NpSeekSlider_ValueChanged;
            NpSeekSlider.Maximum = duration;
            NpSeekSlider.Value = Math.Clamp(_cachedPositionSec, 0, Math.Max(0, duration));
            NpSeekSlider.ValueChanged += NpSeekSlider_ValueChanged;

            _playerTimer.Start();
            UpdatePlayerTimeText();

            // Cheap and essential: the play/pause icon + filename must reflect the new track
            // immediately. Keep this OUT of the deferred block below — that block runs at
            // Background priority, which the per-frame CompositionTarget.Rendering lyric loop
            // (render priority) can starve during gapless/timed-lyric playback, leaving the
            // playbar frozen on the old track ("the next song plays but the UI doesn't update").
            UpdatePlayerUI();

            // Publish to Windows' media session (SMTC) immediately — NOT in the deferred block below.
            // That block runs at Background priority, which the per-frame lyric render loop can starve,
            // leaving the OS media session (and therefore Pano Scrobbler) stuck on the old track or
            // never populated at all. The heavy tag/cover read is offloaded inside the service.
            if (file.IsCueVirtualTrack)
                _smtc?.UpdateNowPlayingFromTags(CueVirtualTracks.AudioPath(file), file.Artist, file.Title.Length > 0 ? file.Title : file.FileName);
            else
                _smtc?.UpdateNowPlayingFromTags(file.FilePath);
            _smtc?.UpdatePlaybackState(true, false);

            // Heavy UI rebuilds. Normally deferred so rapid manual skips feel instant. For
            // automatic transitions (gapless) the caller passes deferHeavyUi:false so the full
            // refresh runs synchronously and can't be starved by the render loop.
            int visualGeneration = _npColorGeneration;
            var applyHeavyUi = new Action(() =>
            {
                if (_mainWindowClosed || requestGeneration != Volatile.Read(ref _loadGeneration) || visualGeneration != _npColorGeneration
                    || !string.Equals(_player.CurrentFile, file.FilePath, StringComparison.OrdinalIgnoreCase)) return;
                PlaybackStartupTrace.Mark("visual-refresh-begin");
                var heavyWatch = Stopwatch.StartNew();
                DrawWaveformBackground();

                _currentSpectrogramFile = file;
                SpectrogramTitle.Text = BuildSpectrogramTitle(file);

                ResetVisualizerForTrackChange();

                _discord.UpdatePresence(file.Artist, file.Title, file.FileName,
                    _player.TotalDuration, _player.CurrentPosition, false);
                _lastScrobbleError = null; // fresh track — drop any stale failure from the last one
                _scrobbler.OnTrackStarted(file, _player.TotalDuration.TotalSeconds);
                UpdateScrobbleWidgetVisual();
                _openQueueWindow?.RefreshUpNext();

                ObserveUiTask(UpdateAlbumCoverAsync(file.FilePath, _npColorGeneration), nameof(UpdateAlbumCoverAsync));
                ObserveUiTask(LoadMainCoverColors(file.FilePath), nameof(LoadMainCoverColors));
                Debug.WriteLine($"[SkipPerf] heavy UI block (UI thread) {heavyWatch.ElapsedMilliseconds}ms");
                PlaybackStartupTrace.Mark("visual-refresh-end");
            });

            // A newer skip is already queued, so this track is only a stepping stone in a burst —
            // rebuilding the waveform, visualizer, cover, palette and Now Playing assets for it
            // would compete for the same disk/CPU as the load the user is actually waiting on.
            // Latch the work instead; the burst's final track runs it once.
            if (_pendingPlayRequest != null)
            {
                _pendingPlaybackVisual = true; // still mid-burst — don't let the icon flip backward
                return;
            }

            _visualizerStartupMeasurement = PlaybackStartupTrace.Current.Value;
            ResetVisualizerForTrackChange();

            if (deferHeavyUi)
                Dispatcher.BeginInvoke(applyHeavyUi, DispatcherPriority.Background);
            else
                applyHeavyUi();

            if (_npVisible)
            {
                if (IsNowPlayingUiActive())
                {
                    NpSetTrack(file);
                    NpResumeVisibleWork(forceReloadLyrics: false, forceLyricResync: true);
                    // Brief, intentional settle-pause on the background effect across the transition
                    // (instead of the old rebuild/restart).
                    NpPulseAmbientMotionForTransition();
                    if (updateQueuePopup)
                        Dispatcher.BeginInvoke(new Action(() => NpUpdateQueuePopup()), DispatcherPriority.Background);
                }
                else
                {
                    _npPendingVisibleRefresh = true;
                    _npLyricsNeedCatchUp = true;
                    NpSuspendVisibleWork(markPendingRefresh: false);
                }
            }
        }

        private void ResetVisualizerForTrackChange()
        {
            if (_visualizerResetGeneration == _npColorGeneration) return;
            _visualizerResetGeneration = _npColorGeneration;
            _lastVizRenderTime = TimeSpan.Zero;
            PlaybackStartupTrace.Mark("visualizer-reset");
            Array.Clear(_vizSmoothed, 0, _vizSmoothed.Length);
            Array.Clear(_vizBarValues, 0, _vizBarValues.Length);
            // Drop the previous song's trailing samples so the new track's visualizer starts clean
            // instead of lagging/garbling on the old data for the first second or two.
            _player.ResetVisualizerCapture();

            if (_npVisible)
            {
                if (_npVisualizerEnabled)
                    NpStartVisualizer();
                else
                    StopVisualizer();
                return;
            }

            if (_visualizerMode)
                StartVisualizer();
        }

        private void PlayFile_Click(object sender, RoutedEventArgs e)
        {
            if (FileGrid.SelectedItem is AudioFileInfo file)
                PlayFile(file, isManualSkip: true);
        }

        private void FileGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source) return;
            if (ItemsControl.ContainerFromElement(FileGrid, source) is not DataGridRow { Item: AudioFileInfo file }) return;
            e.Handled = true;
            PlayFile(file, isManualSkip: true);
        }

        /// <summary>
        /// Handles horizontal scrolling in the DataGrid via touchpad/Shift+scroll.
        /// WPF DataGrid doesn't natively handle horizontal scroll gestures from precision touchpads.
        /// </summary>
        private void FileGrid_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            // Find the ScrollViewer inside the DataGrid
            var scrollViewer = _fileGridScrollViewer ??= FindVisualChild<ScrollViewer>(FileGrid);
            if (scrollViewer == null) return;

            // Shift+scroll → horizontal scroll
            if (Keyboard.Modifiers == ModifierKeys.Shift)
            {
                ScrollFileGridHorizontally(scrollViewer, -e.Delta);
                e.Handled = true;
                return;
            }

            AcceptFileGridVerticalInput();
        }

        /// <summary>
        /// Finds a child of the specified type in the visual tree.
        /// </summary>
        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T typedChild) return typedChild;
                var found = FindVisualChild<T>(child);
                if (found != null) return found;
            }
            return null;
        }

        private void ApplySettingsNormalizationChange(bool previous)
        {
            bool enabled = ThemeManager.AudioNormalization;
            if (enabled != previous && (_player.IsPlaying || _player.IsPaused))
                _player.SetNormalization(enabled);
        }

        private void PlayerTimer_Tick(object? sender, EventArgs e)
        {
            if (_renderLoopsParked && _player.IsPlaying)
                WakeParkedRenderLoops();

            // Cache position for smooth waveform interpolation
            var position = _player.CurrentPosition;
            var duration = _player.TotalDuration;
            _cachedPositionSec = position.TotalSeconds;
            _cachedDurationSec = duration.TotalSeconds;
            _cachedPositionTime = DateTime.UtcNow;
            _isPlayingCached = _player.IsPlaying;

            // Add cooldown after seek to let NAudio catch up, prevents snap-back
            bool seekCooldown = (DateTime.UtcNow - _lastSeekTime).TotalMilliseconds < 500;
            if (_isSeeking && Mouse.LeftButton != MouseButtonState.Pressed && !seekCooldown)
                _isSeeking = false;
            if (!_isSeeking && !seekCooldown && _cachedDurationSec > 0)
            {
                SeekSlider.Value = _cachedPositionSec;
                UpdateWaveformProgress();
            }

            UpdatePlayerTimeText(position, duration);

            // NOTE: no PlaybackSettingsSnapshot here. This tick fires every 50ms and building one
            // allocates a ThemeManagerSettings, the record, and a copy of the EQ gains array — 60
            // objects/sec for values that are read straight off ThemeManager anyway. The gapless
            // branch below builds one only when it actually needs to hand it to the player.

            // Scrobble threshold check (Last.fm / Libre.fm / ListenBrainz)
            _scrobbler.OnPositionUpdate(_cachedPositionSec);

            // Push the live timeline to SMTC ~once a second. This is what makes Pano Scrobbler
            // (and the OS seek bar) see a moving position/duration — without it the session looks
            // frozen and Pano never scrobbles. Throttled because the tick fires every 50ms.
            if (_smtc != null && _cachedDurationSec > 0
                && (DateTime.UtcNow - _lastSmtcTimelinePush).TotalMilliseconds >= 1000)
            {
                _lastSmtcTimelinePush = DateTime.UtcNow;
                _smtc.UpdateTimeline(_cachedPositionSec, _cachedDurationSec);
            }

            // Discord Rich Presence — service handles its own throttling
            if (_discord.IsEnabled)
            {
                var discordFile = FindPlayingFileCached();
                _discord.UpdatePresence(discordFile?.Artist, discordFile?.Title, discordFile?.FileName,
                    duration, position, false);
            }

            // Gapless pre-buffer: prepare the next track when <5s remaining (earlier than the old
            // 3s) so the next decoder — incl. its background normalization scan — is ready in time
            // for a seamless switch even on slower files.
            if (_player.IsGaplessActive && !_player.IsGaplessPrepared && !_gaplessPrepInFlight
                && _cachedDurationSec > 0 && _cachedDurationSec - _cachedPositionSec < 5.0
                && _cachedDurationSec - _cachedPositionSec > 0.1
                && ThemeManager.AutoPlayNext)
            {
                var nextTrack = GetNextTrackForGapless();
                if (nextTrack != null && (nextTrack.FilePath != _gaplessPrepPath || Environment.TickCount64 >= _gaplessPrepRetryAt))
                {
                    _gaplessPrepPath = nextTrack.FilePath;
                    _gaplessPrepRetryAt = Environment.TickCount64 + 1000;
                    AudioQualityChecker.Services.GaplessTrace.Log(
                        $"Tick: gapless prep trigger (remaining={_cachedDurationSec - _cachedPositionSec:F1}s); nextTrack={AudioQualityChecker.Services.GaplessTrace.Name(nextTrack.FilePath)}");
                    // Latch BEFORE scheduling so the next ticks (every 50ms) don't pile on a second
                    // task while this one is still running its decode + normalization scan. Without
                    // this the swarm of overlapping prepares keeps _gaplessNext nulled and the track
                    // switch loses the bookkeeping that updates CurrentFile / the UI.
                    _gaplessPrepInFlight = true;
                    int queueIndex = FindPlayableQueueIndex(_queue);
                    string nextPath = nextTrack.FilePath;
                    Volatile.Write(ref _gaplessAdvance, new GaplessAdvance(Volatile.Read(ref _loadGeneration), nextPath,
                        queueIndex >= 0 && ReferenceEquals(_queue[queueIndex], nextTrack) ? nextTrack : null));
                    var gaplessSettings = CreatePlaybackSettingsSnapshot();
                    _ = System.Threading.Tasks.Task.Run(() =>
                    {
                        try { _player.PrepareGapless(nextPath, gaplessSettings.AudioNormalization, gaplessSettings); }
                        catch { /* gapless prep failed — normal TrackFinished will handle it */ }
                        finally { _gaplessPrepInFlight = false; }
                    });
                }
            }

            UpdateEarlyCrossfade();
        }

        /// <summary>Starts the next track before the current one ends, so there is real overlap.</summary>
        private void UpdateEarlyCrossfade()
        {
            // Add 100ms safety buffer to avoid cutting off the end if the timer fires late
            double remaining = _cachedDurationSec - _cachedPositionSec;
            double crossfadeDuration = ThemeManager.CrossfadeDuration;
            // Once the new track has outlasted the fade, it may start its own. Until then the flag keeps
            // the outgoing track's ending from advancing the queue a second time.
            if (_crossfadeEarlyTriggered && !_pendingPlaybackVisual && _pendingPlayRequest == null && _player.IsPlaying
                && string.Equals(_player.CurrentFile, _crossfadeTargetPath, StringComparison.OrdinalIgnoreCase)
                && _cachedPositionSec >= crossfadeDuration && remaining > crossfadeDuration + 0.1)
                ClearEarlyCrossfade();

            if (ThemeManager.Crossfade && ThemeManager.AutoPlayNext
                && _player.IsPlaying && !_player.IsGaplessActive
                && !_crossfadeEarlyTriggered
                && _cachedDurationSec >= crossfadeDuration * 2  // track must be longer than 2× fade
                && remaining > 0.5 && remaining <= crossfadeDuration + 0.1)
            {
                _crossfadeEarlyTriggered = true;
                // Until a replacement is requested, this track's own ending still decides what comes next.
                _crossfadeTargetPath = _player.CurrentFile;
                // Loop One repeats when the track ends, so there is nothing to fade into unless a track is queued.
                if (ThemeManager.LoopMode == LoopMode.One && FindPlayableQueueIndex(_queue) < 0) return;
                AdvanceToNextTrack(isManualSkip: false, preserveCrossfadeGuard: true);
            }
        }

        private DateTime _playbackStartTime;
        // Paused time is not listening time: Wrapped and the lifetime total used to count an
        // hour-long pause as an hour of listening.
        private TimeSpan _playbackPausedTotal;
        private DateTime? _playbackPausedSince;
        private AudioFileInfo? _playbackTrack;
        private DateTime _lastListeningTotalSaveUtc = DateTime.MinValue;
        private static readonly TimeSpan ListeningTotalSaveInterval = TimeSpan.FromMinutes(5);

        private void RecordPlaybackStats()
        {
            if (_playbackTrack == null) return;
            var now = DateTime.UtcNow;
            var paused = _playbackPausedTotal + (_playbackPausedSince is { } pausedAt ? now - pausedAt : TimeSpan.Zero);
            double elapsed = (now - _playbackStartTime - paused).TotalSeconds;
            if (elapsed > 0.5)
            {
                LocalStatsCollector.RecordTrackPlayed(_playbackTrack, elapsed);
                ThemeManager.TotalListeningSecondsLifetime += elapsed;
                // The lifetime total alone is not worth rewriting options.txt on every track or
                // skip. Save it at most every 5 minutes; the exit flush writes the remainder.
                if (DateTime.UtcNow - _lastListeningTotalSaveUtc >= ListeningTotalSaveInterval)
                {
                    _lastListeningTotalSaveUtc = DateTime.UtcNow;
                    ThemeManager.SavePlayOptionsDebounced();
                }
                else
                {
                    ThemeManager.MarkPlayOptionsDirty();
                }
            }
            _playbackTrack = null;
        }

        private void Player_PlaybackStopped(object? sender, EventArgs e)
        {
            int generation = Volatile.Read(ref _loadGeneration);
            Dispatcher.InvokeAsync(() =>
            {
                if (_mainWindowClosed || generation != Volatile.Read(ref _loadGeneration)) return;
                if (_pendingPlaybackVisual && (Volatile.Read(ref _playFileBusy) != 0 || _pendingPlayRequest != null)) return;
                // Guard against spurious stop events while audio is still playing
                if (_player.IsPlaying)
                {
                    if (!_playerTimer.IsEnabled)
                        _playerTimer.Start();
                    // Ensure playbar animation stays alive
                    StartWaveformAnimation();
                    RenderPlaybarAnim();
                    return;
                }
                // If paused, keep animation but stop timer
                if (_player.IsPaused)
                {
                    return;
                }
                _playerTimer.Stop();
                _smtc?.UpdatePlaybackState(false, false);
                UpdatePlayerUI();
                if (!ThemeManager.MainColorMatchEnabled)
                    RestoreMainColorMatch();
                RecordPlaybackStats();
            });
        }

        private void Player_TrackFinished(object? sender, EventArgs e)
        {
            int finishedGeneration = Volatile.Read(ref _loadGeneration);
            int sequence = Volatile.Read(ref _gaplessSequence);
            Dispatcher.InvokeAsync(() =>
            {
                if (_mainWindowClosed || finishedGeneration != Volatile.Read(ref _loadGeneration)
                    || sequence != Volatile.Read(ref _gaplessSequence) || _player.IsPlaying
                    || _pendingPlayRequest != null || _playFileBusy != 0
                    || _completedPlayback == (finishedGeneration, sequence)) return;

                // An early transition owns EOF while the outgoing track finishes and while its
                // replacement plays. Only the replacement's own EOF may advance the queue again.
                if (_crossfadeEarlyTriggered)
                {
                    if (_player.IsPlaying || !string.Equals(_player.CurrentFile, _crossfadeTargetPath,
                        StringComparison.OrdinalIgnoreCase)) return;
                    ClearEarlyCrossfade();
                }
                else ClearEarlyCrossfade();

                _completedPlayback = (finishedGeneration, sequence);
                RecordPlaybackStats();
                if (!ThemeManager.AutoPlayNext) return;

                // If queue has items, play from queue first. Skip past corrupt entries
                // instead of abandoning the queue when the head item is bad.
                if (ConsumePlayableQueueHead(_queue) is { } nextFile)
                {
                    FileGrid.SelectedItem = nextFile;
                    FileGrid.ScrollIntoView(nextFile);
                    PlayFile(nextFile);
                    _currentSpectrogramFile = nextFile;
                    SpectrogramTitle.Text = BuildSpectrogramTitle(nextFile);
                    return;
                }

                // Loop One: replay the current track
                if (ThemeManager.LoopMode == LoopMode.One)
                {
                    string? currentFile = _player.CurrentFile;
                    if (currentFile != null)
                    {
                        var currentTrack = _files.FirstOrDefault(f =>
                            string.Equals(f.FilePath, currentFile, StringComparison.OrdinalIgnoreCase));
                        if (currentTrack != null && currentTrack.Status != AudioStatus.Corrupt)
                        {
                            PlayFile(currentTrack);
                            return;
                        }
                    }
                }

                // Otherwise find current file in the filtered view and play next
                var items = _filteredView?.Cast<AudioFileInfo>().ToList();
                if (items == null || items.Count == 0) return;

                // Shuffle mode: pick a random track
                if (_shuffleMode)
                {
                    var randomTrack = PickRandomTrack(items);
                    if (randomTrack != null)
                    {
                        FileGrid.SelectedItem = randomTrack;
                        FileGrid.ScrollIntoView(randomTrack);
                        PlayFile(randomTrack);
                        _currentSpectrogramFile = randomTrack;
                        SpectrogramTitle.Text = BuildSpectrogramTitle(randomTrack);
                    }
                    return;
                }

                int currentIdx = -1;
                string? currentPath = _player.CurrentFile;
                if (currentPath != null)
                {
                    currentIdx = items.FindIndex(f => string.Equals(f.FilePath, currentPath, StringComparison.OrdinalIgnoreCase));
                }

                var nextInList = FindNextSequentialTrack(items, currentIdx, wrap: ThemeManager.LoopMode == LoopMode.All);
                if (nextInList == null) return;

                FileGrid.SelectedItem = nextInList;
                FileGrid.ScrollIntoView(nextInList);
                PlayFile(nextInList);
                // Update spectrogram/visualizer title for the new track
                _currentSpectrogramFile = nextInList;
                SpectrogramTitle.Text = BuildSpectrogramTitle(nextInList);
            });
        }

        private void UpdatePlayerUI()
        {
            // Treat an in-flight skip as "playing" so the icon doesn't flip backward mid-load.
            bool showingPause = _player.IsPlaying || _pendingPlaybackVisual;
            if (showingPause)
            {
                PlayIcon.Visibility = Visibility.Collapsed;
                PauseIcon.Visibility = Visibility.Visible;
            }
            else
            {
                PlayIcon.Visibility = Visibility.Visible;
                PauseIcon.Visibility = Visibility.Collapsed;
            }

            // The button's content is vector art, so the accessible name has to be maintained by
            // hand — otherwise a screen reader announces nothing at all here.
            if (BtnPlayPause != null)
            {
                string label = showingPause ? "Pause" : "Play";
                System.Windows.Automation.AutomationProperties.SetName(BtnPlayPause, label);
                BtnPlayPause.ToolTip = label;
            }

            PlayerFileText.Text = _player.CurrentFile == null ? ""
                : _playbackTrack is { IsCueVirtualTrack: true } cueTrack && string.Equals(cueTrack.FilePath, _player.CurrentFile, StringComparison.OrdinalIgnoreCase)
                    ? cueTrack.FileName
                    : IOPath.GetFileName(_player.CurrentFile);

            UpdatePlayerTimeText();
        }

        private void UpdatePlayerTimeText() => UpdatePlayerTimeText(_player.CurrentPosition, _player.TotalDuration);

        private void UpdatePlayerTimeText(TimeSpan position, TimeSpan duration)
            => PlayerTimeText.Text = $"{FormatTime(position)} / {FormatTime(duration)}";

        private static string FormatTime(TimeSpan ts)
        {
            if (ts.TotalHours >= 1)
                return $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}";
            return $"{ts.Minutes}:{ts.Seconds:D2}";
        }

        // ─── Gapless Playback ───

        private bool _npQueuePreviewRefreshPending;

        private void Queue_PreparationChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            try { _player.DisposePreparedDecoder(); } catch { }
            _player.CancelPreparedGapless();
            // Keep the handoff until its dispatcher callback consumes the adopted queue entry.
            if (!_npVisible || _npQueuePreviewRefreshPending) return;
            _npQueuePreviewRefreshPending = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _npQueuePreviewRefreshPending = false;
                if (!_mainWindowClosed && _npVisible) NpUpdateNextTrackPreview();
            }), DispatcherPriority.Background);
        }

        private sealed record GaplessAdvance(int Generation, string Path, AudioFileInfo? QueuedTrack);
        private GaplessAdvance? _gaplessAdvance;

        /// <summary>
        /// Determines the next track that gapless should pre-buffer, using the same
        /// logic as Player_TrackFinished (queue → shuffle → sequential).
        /// </summary>
        private AudioFileInfo? GetNextTrackForGapless()
        {
            var next = GetUpcomingTracks(1).FirstOrDefault();
            return next != null && (string.IsNullOrEmpty(next.ImportedReportPath)
                || ReportImportService.CanReadAudio(next, _reportAudioAccess)) ? next : null;
        }

        private void Player_GaplessTrackChanged(object? sender, EventArgs e)
        {
            int generation = Volatile.Read(ref _loadGeneration);
            // Gapless playback changes recordings without starting a new load request.
            Interlocked.Increment(ref _gaplessSequence);
            string? switchedPath = _player.CurrentFile;
            var prepared = Volatile.Read(ref _gaplessAdvance);
            AudioQualityChecker.Services.GaplessTrace.Log("Player_GaplessTrackChanged: handler entered, queuing UI update");
            Dispatcher.InvokeAsync(() =>
            {
                if (_mainWindowClosed || generation != Volatile.Read(ref _loadGeneration)
                    || !string.Equals(switchedPath, _player.CurrentFile, StringComparison.OrdinalIgnoreCase)) return;

                AudioFileInfo? queuedTrack = null;
                if (prepared is { QueuedTrack: { } expected } && prepared.Generation == generation
                    && string.Equals(prepared.Path, switchedPath, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(expected.FilePath, switchedPath, StringComparison.OrdinalIgnoreCase))
                {
                    queuedTrack = ConsumePreparedQueueTrack(_queue, expected);
                }

                // Find the new file in the grid and update UI
                var newFile = queuedTrack ?? _files.FirstOrDefault(f =>
                    string.Equals(f.FilePath, _player.CurrentFile, StringComparison.OrdinalIgnoreCase));
                AudioQualityChecker.Services.GaplessTrace.Log(
                    $"Player_GaplessTrackChanged: UI update running; CurrentFile={AudioQualityChecker.Services.GaplessTrace.Name(_player.CurrentFile)}; matchInFiles={(newFile != null)}; filesCount={_files.Count}");
                if (newFile != null)
                {
                    _npColorGeneration++;
                    BeginTrackArtworkWork();
                    NpAdvanceBackgroundAnimationOnSongChange();
                    FileGrid.SelectedItem = newFile;
                    FileGrid.ScrollIntoView(newFile);
                    // Gapless is an automatic transition (no rapid-skip burst to stay snappy for),
                    // so apply the full UI synchronously — the deferred/Background path can be
                    // starved by the render-priority lyric loop, which left the UI stuck.
                    ApplyPlaybackTrackUi(newFile, updateQueuePopup: true, deferHeavyUi: false);
                    AudioQualityChecker.Services.GaplessTrace.Log("Player_GaplessTrackChanged: ApplyPlaybackTrackUi COMPLETED");
                }
            });
        }

    }
}
