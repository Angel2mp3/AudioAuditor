using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using AudioQualityChecker.Services;

namespace AudioQualityChecker;

/// <summary>Colors a window's system caption to match the active theme.</summary>
internal static class ThemedTitleBar
{
    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_CAPTION_COLOR = 35;

    /// <summary>Applies the theme caption once the window handle exists.</summary>
    internal static void Attach(Window window) => window.SourceInitialized += (_, _) => Apply(window);

    internal static void Apply(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int darkMode = ThemeManager.CurrentTheme == "Light" ? 0 : 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
            int colorRef = ThemeManager.GetTitleBarColorRef();
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref colorRef, sizeof(int));
        }
        catch { }
    }
}
