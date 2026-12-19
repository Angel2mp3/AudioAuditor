using System.Windows;
using System.Windows.Controls.Primitives;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class MainWindow
{
    private VisualPreviewScheduler? _npVisualPreviews;
    private VisualPreviewScheduler NpVisualPreviews
    {
        get
        {
            if (_npVisualPreviews != null) return _npVisualPreviews;
            _npVisualPreviews = new VisualPreviewScheduler(Dispatcher);
            AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => FlushNpVisualPreviews()), true);
            foreach (var child in new[] { NpBgFxPopup.Child, NpControlsPanel })
                if (child is UIElement element)
                {
                    element.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => FlushNpVisualPreviews()), true);
                    element.PreviewMouseLeftButtonUp += (_, _) => FlushNpVisualPreviews();
                }
            NpBgFxPopup.Closed += (_, _) => FlushNpVisualPreviews();
            return _npVisualPreviews;
        }
    }

    public void RequestNpBackgroundPreview()
    {
        if (IsInitialized) NpVisualPreviews.Request("background", ApplyNpBackgroundEffects);
    }
    public void FlushNpVisualPreviews()
    {
        _npVisualPreviews?.Flush();
        ThemeManager.FlushPendingPlayOptions();
    }
    public void ApplyNpBackgroundEffects()
    {
        if (!IsNowPlayingUiActive()) return;
        if (AnimationPolicy.IsMotionAllowed(AnimationArea.NpBackground)) NpStartBgAnimation();
        else NpStopBgAnimation();
    }
}
