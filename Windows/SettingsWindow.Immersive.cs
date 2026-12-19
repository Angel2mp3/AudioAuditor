using AudioQualityChecker.Services;

namespace AudioQualityChecker;

public partial class SettingsWindow
{
    private void ConfigureImmersiveSettings()
    {
        Col8DCb.IsChecked = ThemeManager.EightDDetectionEnabled;
        Col8DCb.Content = "8D detection";
        Col8DCb.ToolTip = "Detects stereo mixes whose sound circles around the listener. Reads each stereo file in full. Results appear in Surround / Immersive.";
        ColTrueHdCb.ToolTip = "Show surround and immersive formats, channel layouts, and detected or possible 8D stereo motion. Hiding this column keeps decoding and analysis checks enabled.";
        QualityChecksDescription.Text = "Turning a check off stops it from running. 8D results share Surround / Immersive; other checks hide their own columns.";
    }

    private void RevealSurroundForEightD()
    {
        _initializing = true;
        try { ColTrueHdCb.IsChecked = true; }
        finally { _initializing = false; }
    }
}
