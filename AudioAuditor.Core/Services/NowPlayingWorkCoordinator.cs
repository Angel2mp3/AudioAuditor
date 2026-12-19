namespace AudioQualityChecker.Services;

public enum VisualizerSurfaceOwner
{
    None,
    Main,
    NowPlaying,
    MiniPlayer
}

public readonly record struct NowPlayingWorkState(
    bool MainWindowVisible,
    bool MainWindowMinimized,
    bool NowPlayingVisible,
    bool NowPlayingVisualizerEnabled,
    bool MiniPlayerVisible,
    bool MiniPlayerMinimized,
    bool MiniPlayerVisualizerEnabled,
    bool MiniPlayerExternallySuspended,
    bool MainVisualizerEnabled,
    bool PlaybackActive)
{
    public bool IsMainWindowActive => MainWindowVisible && !MainWindowMinimized;

    public bool IsNowPlayingUiActive => IsMainWindowActive && NowPlayingVisible;

    public bool IsMiniPlayerUiActive => MiniPlayerVisible && !MiniPlayerMinimized;
}

public static class NowPlayingWorkCoordinator
{
    public static bool CanRunNowPlayingWork(NowPlayingWorkState state) =>
        state.IsNowPlayingUiActive;

    public static bool CanRunMiniPlayerWork(NowPlayingWorkState state) =>
        state.IsMiniPlayerUiActive;

    /// <summary>
    /// Whether the library's spectrogram strip can be seen. Now Playing covers the library, and a
    /// minimized or tray-hidden window shows nothing, so generating the strip then is wasted work.
    /// </summary>
    public static bool CanRenderLibrarySpectrogram(NowPlayingWorkState state) =>
        state.IsMainWindowActive && !state.NowPlayingVisible;

    public static VisualizerSurfaceOwner ResolveVisualizerOwner(NowPlayingWorkState state)
    {
        if (!state.PlaybackActive || !state.IsMainWindowActive)
            return VisualizerSurfaceOwner.None;

        if (state.IsNowPlayingUiActive)
            return state.NowPlayingVisualizerEnabled
                ? VisualizerSurfaceOwner.NowPlaying
                : VisualizerSurfaceOwner.None;

        if (state.IsMiniPlayerUiActive &&
            state.MiniPlayerVisualizerEnabled &&
            !state.MiniPlayerExternallySuspended)
        {
            return VisualizerSurfaceOwner.MiniPlayer;
        }

        return state.MainVisualizerEnabled
            ? VisualizerSurfaceOwner.Main
            : VisualizerSurfaceOwner.None;
    }
}
