using System;
using System.IO;
using System.Windows;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private PlaylistAudioAccess? _playlistAudioAccess;
    internal Func<string, string, bool>? PlaylistNetworkAudioApproval { get; set; }

    private PlaylistAudioAccess PlaylistAccess => _playlistAudioAccess ??= new(ApprovePlaylistNetworkAudio);

    private bool ApprovePlaylistNetworkAudio(string playlist, string share)
    {
        bool Prompt()
        {
            if (_mainWindowClosed || AudioAuditorSettings.OfflineMode) return false;
            bool restoring = string.Equals(playlist, SessionRestoreService.SessionFilePath, StringComparison.OrdinalIgnoreCase);
            return PlaylistNetworkAudioApproval?.Invoke(playlist, share)
                ?? MessageBox.Show(this,
                    restoring
                        ? $"Allow session restore to reopen audio on {share}?\n\nWindows may authenticate to this server. Permission lasts for this session restore only."
                        : $"Allow {Path.GetFileName(playlist)} to access audio on {share}?\n\nWindows may authenticate to this server. Permission lasts for this session and this playlist only.",
                    restoring ? "Restore Network Audio" : "Network Audio in Playlist",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        }
        if (Dispatcher.HasShutdownStarted || _mainWindowClosed || AudioAuditorSettings.OfflineMode) return false;
        return Dispatcher.CheckAccess() ? Prompt() : Dispatcher.Invoke(Prompt);
    }
}
