using System.IO;
using DenoVideoPlayer.Services;

namespace DenoVideoPlayer.Tests;

public sealed class RuntimeExecutableValidatorTimeoutTests
{
    // Windows PowerShell stands in for a runtime executable that is slow on its first start:
    // it is a real PE file and runs the single argument it is given as a command.
    private static readonly string SlowStarter = Path.Combine(
        Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    [Fact]
    public void TimedOutVersionCheckIsNotRememberedAsUnusable()
    {
        RuntimeExecutableValidator.Invalidate(SlowStarter);

        Assert.False(RuntimeExecutableValidator.IsUsable(SlowStarter, "Start-Sleep -Seconds 5", timeoutMs: 300));
        Assert.True(RuntimeExecutableValidator.IsUsable(SlowStarter, "exit 0", timeoutMs: 30000));
    }

    [Fact]
    public void ColdStartSlowerThanThreeSecondsStillCountsAsUsable()
    {
        RuntimeExecutableValidator.Invalidate(SlowStarter);

        Assert.True(RuntimeExecutableValidator.IsUsable(SlowStarter, "Start-Sleep -Seconds 4"));
    }
}