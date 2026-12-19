using System.Windows;

namespace DenoVideoPlayer.ViewModels;

public enum WindowSizeTransition
{
    EnterFullscreen,
    ExitFullscreen,
    RestoreWindow
}

public static class FullscreenWindowPolicy
{
    public static WindowSizeTransition Toggle(bool isFullscreen, bool isMaximized) =>
        isFullscreen
            ? WindowSizeTransition.ExitFullscreen
            : isMaximized
                ? WindowSizeTransition.RestoreWindow
                : WindowSizeTransition.EnterFullscreen;

    public static bool ShouldBeTopmost(
        bool isFullscreen,
        bool isApplicationForeground,
        bool isAlwaysOnTop) =>
        isAlwaysOnTop || (isFullscreen && isApplicationForeground);

    /// <summary>
    /// Windows places a maximized resizable window past its monitor's work area by the
    /// resize frame, and the custom chrome draws content into that hidden overhang.
    /// Rectangles are device pixels; the inset is in DIPs.
    /// </summary>
    public static Thickness MaximizedContentInset(
        Rect windowPixels,
        Rect workAreaPixels,
        double dpiScaleX,
        double dpiScaleY) =>
        new(
            Math.Max(0, workAreaPixels.Left - windowPixels.Left) / dpiScaleX,
            Math.Max(0, workAreaPixels.Top - windowPixels.Top) / dpiScaleY,
            Math.Max(0, windowPixels.Right - workAreaPixels.Right) / dpiScaleX,
            Math.Max(0, windowPixels.Bottom - workAreaPixels.Bottom) / dpiScaleY);
}
