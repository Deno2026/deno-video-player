using System.IO;
using DenoVideoPlayer.Services;

namespace DenoVideoPlayer.Tests;

public sealed class RuntimeExecutableValidatorTimeoutTests
{
    // cmd.exe stands in for a runtime executable that is slow on its first start: it is a real PE file
    // and runs the single argument it is given as a command line. /d skips its AutoRun profile, so the
    // timing does not depend on the user's setup.
    private static readonly string SlowStarter = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    [Fact]
    public void TimedOutVersionCheckIsNotRememberedAsUnusable()
    {
        RuntimeExecutableValidator.Invalidate(SlowStarter);

        Assert.False(RuntimeExecutableValidator.IsUsable(SlowStarter, "/d /c ping -n 6 127.0.0.1", timeoutMs: 300));
        Assert.True(RuntimeExecutableValidator.IsUsable(SlowStarter, "/d /c exit 0", timeoutMs: 30000));
    }

    [Fact]
    public void ColdStartSlowerThanThreeSecondsStillCountsAsUsable()
    {
        RuntimeExecutableValidator.Invalidate(SlowStarter);

        Assert.True(RuntimeExecutableValidator.IsUsable(SlowStarter, "/d /c ping -n 5 127.0.0.1"));
    }
}