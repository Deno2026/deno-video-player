using System.Windows;
using DenoVideoPlayer.ViewModels;

namespace DenoVideoPlayer.Tests;

public sealed class FullscreenWindowPolicyTests
{
    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, true, true)]
    public void TopmostFollowsFullscreenFocusOrUserPreference(
        bool isFullscreen,
        bool isApplicationForeground,
        bool isAlwaysOnTop,
        bool expected)
    {
        Assert.Equal(expected, FullscreenWindowPolicy.ShouldBeTopmost(
            isFullscreen,
            isApplicationForeground,
            isAlwaysOnTop));
    }

    [Theory]
    // 100% scale, taskbar at the bottom: the frame hangs 8 px past every work-area edge.
    [InlineData(-8, -8, 1936, 1056, 0, 0, 1920, 1040, 1.0, 8)]
    // 150% scale monitor left of the primary without a taskbar: 12 px is 8 DIPs.
    [InlineData(-2572, -12, 2584, 1464, -2560, 0, 2560, 1440, 1.5, 8)]
    // Taskbar on the left: the hidden strip is measured from the work area, not the monitor.
    [InlineData(54, -8, 1874, 1096, 62, 0, 1858, 1080, 1.0, 8)]
    // A window inside the work area loses nothing and keeps its content flush.
    [InlineData(100, 100, 800, 600, 0, 0, 1920, 1040, 1.0, 0)]
    public void MaximizedContentInsetEqualsTheStripHiddenPastEachWorkAreaEdge(
        double windowX, double windowY, double windowWidth, double windowHeight,
        double workX, double workY, double workWidth, double workHeight,
        double dpiScale,
        double expectedDip)
    {
        var inset = FullscreenWindowPolicy.MaximizedContentInset(
            new Rect(windowX, windowY, windowWidth, windowHeight),
            new Rect(workX, workY, workWidth, workHeight),
            dpiScale,
            dpiScale);

        Assert.Equal(expectedDip, inset.Left, 6);
        Assert.Equal(expectedDip, inset.Top, 6);
        Assert.Equal(expectedDip, inset.Right, 6);
        Assert.Equal(expectedDip, inset.Bottom, 6);
    }
}
