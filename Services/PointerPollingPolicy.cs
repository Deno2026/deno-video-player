namespace DenoVideoPlayer.Services;

public static class PointerPollingPolicy
{
    // Owned windows belong to the same foreground process. They retain the full
    // hover cadence; a minimized window has no pointer work to do at all.
    public static int IntervalMilliseconds(bool minimized, bool appForeground)
        => minimized ? 0 : appForeground ? 30 : 250;
}
