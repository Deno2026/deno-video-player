using System.Diagnostics;
using System.IO;
using DenoVideoPlayer.Services;

namespace DenoVideoPlayer.Tests;

public sealed class RuntimeDependencyServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "DenoRuntimeFetcher_" + Guid.NewGuid().ToString("N"));
    private readonly string _slowStarter;

    // A private copy of cmd.exe stands in for a runtime executable whose first version check is slow;
    // its own path keeps the validator cache of other tests out of the way, and /d skips the AutoRun profile.
    public RuntimeDependencyServiceTests()
    {
        Directory.CreateDirectory(_dir);
        _slowStarter = Path.Combine(_dir, "slow-runtime.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), _slowStarter);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public async Task SlowVersionCheckBeforeTheFetcherDoesNotHoldTheCaller()
    {
        var script = Path.Combine(_dir, "fetch.ps1");
        File.WriteAllText(script, "exit 0");
        using var cancel = new CancellationTokenSource();

        var timer = Stopwatch.StartNew();
        var fetch = RuntimeDependencyService.RunFetcherAsync(
            "test", script, _dir, _slowStarter, "/d /c ping -n 5 127.0.0.1", TimeSpan.FromMinutes(1), cancel.Token);
        var callerWasHeldFor = timer.Elapsed;
        cancel.Cancel();
        var result = await fetch.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.True(callerWasHeldFor < TimeSpan.FromSeconds(2), $"the caller was held for {callerWasHeldFor}");
        Assert.False(result.Success);
    }
}
