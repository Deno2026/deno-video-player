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

    // cmd.exe copies stand in for runtime executables; "/d /c exit 0" makes the version check succeed.
    private const string PassingVersionCheck = "/d /c exit 0";

    private (string Staging, string Runtime) StagedAndRuntimeDirs()
    {
        var staging = Path.Combine(_dir, "mpv-staged");
        var runtime = Path.Combine(_dir, "mpv");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(runtime);
        return (staging, runtime);
    }

    [Fact]
    public void StagedRuntimeReplacesTheInstalledOneAndIsRemoved()
    {
        var (staging, runtime) = StagedAndRuntimeDirs();
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(staging, "mpv.exe"));
        File.WriteAllText(Path.Combine(staging, "fonts.conf"), "new");
        File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), Path.Combine(runtime, "mpv.exe"));
        var stagedBytes = File.ReadAllBytes(Path.Combine(staging, "mpv.exe"));

        Assert.True(RuntimeDependencyService.ApplyStagedRuntime(staging, runtime, "mpv.exe", PassingVersionCheck));

        Assert.Equal(stagedBytes, File.ReadAllBytes(Path.Combine(runtime, "mpv.exe")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(runtime, "fonts.conf")));
        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public void BrokenStagedRuntimeIsDiscardedAndTheInstalledOneKept()
    {
        var (staging, runtime) = StagedAndRuntimeDirs();
        File.WriteAllText(Path.Combine(staging, "mpv.exe"), "not an executable");
        File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), Path.Combine(runtime, "mpv.exe"));
        var installedBytes = File.ReadAllBytes(Path.Combine(runtime, "mpv.exe"));

        Assert.False(RuntimeDependencyService.ApplyStagedRuntime(staging, runtime, "mpv.exe", PassingVersionCheck));

        Assert.Equal(installedBytes, File.ReadAllBytes(Path.Combine(runtime, "mpv.exe")));
        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public void StagedRuntimeIsKeptForTheNextStartWhileTheInstalledOneIsInUse()
    {
        var (staging, runtime) = StagedAndRuntimeDirs();
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(staging, "mpv.exe"));
        File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), Path.Combine(runtime, "mpv.exe"));

        using (new FileStream(Path.Combine(runtime, "mpv.exe"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(RuntimeDependencyService.ApplyStagedRuntime(staging, runtime, "mpv.exe", PassingVersionCheck));

        Assert.True(File.Exists(Path.Combine(staging, "mpv.exe")));
        Assert.True(RuntimeDependencyService.ApplyStagedRuntime(staging, runtime, "mpv.exe", PassingVersionCheck));
    }

    [Fact]
    public void StagedRuntimeWhoseVersionCheckTimesOutIsKeptForTheNextStart()
    {
        var (staging, runtime) = StagedAndRuntimeDirs();
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(staging, "mpv.exe"));
        File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), Path.Combine(runtime, "mpv.exe"));
        var installedBytes = File.ReadAllBytes(Path.Combine(runtime, "mpv.exe"));

        Assert.False(RuntimeDependencyService.ApplyStagedRuntime(
            staging, runtime, "mpv.exe", "/d /c ping -n 5 127.0.0.1", versionTimeoutMs: 300));

        Assert.True(File.Exists(Path.Combine(staging, "mpv.exe")));
        Assert.Equal(installedBytes, File.ReadAllBytes(Path.Combine(runtime, "mpv.exe")));
    }

    [Fact]
    public void LeftoversOfAnInterruptedCopyAreNotMovedIntoTheRuntime()
    {
        var (staging, runtime) = StagedAndRuntimeDirs();
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(staging, "mpv.exe"));
        File.WriteAllText(Path.Combine(staging, ".mpv.exe.0123.tmp"), "partial");

        Assert.True(RuntimeDependencyService.ApplyStagedRuntime(staging, runtime, "mpv.exe", PassingVersionCheck));

        Assert.False(File.Exists(Path.Combine(runtime, ".mpv.exe.0123.tmp")));
    }

    [Fact]
    public void StartupRemovesWhatAnInterruptedDownloadLeftBehind()
    {
        var (staging, runtime) = StagedAndRuntimeDirs();
        Directory.CreateDirectory(Path.Combine(staging, ".fetch-work"));
        File.WriteAllText(Path.Combine(staging, ".fetch-work", "partial.7z"), "partial");
        Directory.CreateDirectory(Path.Combine(runtime, ".fetch-work", "extract-1"));
        File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), Path.Combine(runtime, "mpv.exe"));

        Assert.False(RuntimeDependencyService.ApplyStagedMpv(staging, runtime));

        Assert.False(Directory.Exists(staging));
        Assert.False(Directory.Exists(Path.Combine(runtime, ".fetch-work")));
        Assert.True(File.Exists(Path.Combine(runtime, "mpv.exe")));
    }

    [Fact]
    public async Task AnAlreadyDownloadedStagedMpvIsNotDownloadedAgain()
    {
        var staging = Path.Combine(_dir, "mpv-staged");
        Directory.CreateDirectory(staging);
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(staging, "mpv.exe"));
        var script = Path.Combine(_dir, "fetch.ps1");
        var ran = Path.Combine(_dir, "ran.txt");
        File.WriteAllText(script, $"Set-Content -LiteralPath '{ran}' -Value ran\nexit 0");

        var result = await RuntimeDependencyService.StageMpvUpgradeAsync(script, staging, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.False(File.Exists(ran));
    }

    [Fact]
    public void NothingStagedLeavesTheRuntimeAlone()
    {
        var (staging, runtime) = StagedAndRuntimeDirs();
        File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), Path.Combine(runtime, "mpv.exe"));

        Assert.False(RuntimeDependencyService.ApplyStagedRuntime(staging, runtime, "mpv.exe", PassingVersionCheck));
        Assert.True(File.Exists(Path.Combine(runtime, "mpv.exe")));
    }

    [Fact]
    public async Task ExtraFetcherArgumentsReachTheScript()
    {
        var script = Path.Combine(_dir, "fetch.ps1");
        var seen = Path.Combine(_dir, "seen.txt");
        File.WriteAllText(script,
            $"param([string]$Dest, [switch]$DenoBuildOnly)\nSet-Content -LiteralPath '{seen}' -Value $DenoBuildOnly.IsPresent\nexit 0");

        await RuntimeDependencyService.RunFetcherAsync(
            "test", script, Path.Combine(_dir, "dest"), Path.Combine(_dir, "dest", "mpv.exe"), "--version",
            TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken, extraArguments: ["-DenoBuildOnly"]);

        Assert.Equal("True", File.ReadAllText(seen).Trim());
    }

    [Fact]
    public async Task CancellingADownloadRemovesWhatItHadFetched()
    {
        var script = Path.Combine(_dir, "fetch.ps1");
        var dest = Path.Combine(_dir, "dest");
        File.WriteAllText(script, """
            param([string]$Dest)
            New-Item -ItemType Directory -Path "$Dest\.fetch-work" -Force | Out-Null
            Set-Content -LiteralPath "$Dest\.fetch-work\partial.zip" -Value partial
            [Console]::Out.WriteLine('downloading')
            [Threading.Thread]::Sleep([Threading.Timeout]::Infinite)
            """);
        using var cancel = new CancellationTokenSource();

        var result = await RuntimeDependencyService.RunFetcherAsync(
            "test", script, dest, Path.Combine(dest, "ffmpeg.exe"), "-version", TimeSpan.FromMinutes(1),
            cancel.Token, outputLine: line => { if (line == "downloading") cancel.Cancel(); });

        Assert.False(result.Success);
        Assert.True(Directory.Exists(dest));
        Assert.False(Directory.Exists(Path.Combine(dest, ".fetch-work")));
    }

    [Fact]
    public async Task FetcherErrorsKeepNonAsciiText()
    {
        var script = Path.Combine(AppContext.BaseDirectory, "tools", "fetch-mpv.ps1");
        var missing = new Uri(Path.Combine(_dir, "없는파일-é-日本.7z")).AbsoluteUri;

        var result = await RuntimeDependencyService.RunFetcherAsync(
            "test", script, Path.Combine(_dir, "dest"), Path.Combine(_dir, "dest", "mpv.exe"), "--version",
            TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken,
            extraArguments: ["-DenoBuildOnly", "-DenoBuildUrl", missing]);

        Assert.False(result.Success);
        // Windows PowerShell wraps error text at the console width, which can fall inside the file name.
        Assert.Contains("없는파일-é-日本.7z", string.Concat(result.Error!.Where(c => !char.IsWhiteSpace(c))));
    }

    [Fact]
    public async Task FetcherCanCheckDownloadsWhenTheAppWasStartedFromPowerShell7()
    {
        // Stands in for the PowerShell 7 copy of the module, which Windows PowerShell cannot load.
        var pwshModules = Path.Combine(_dir, "pwsh-modules");
        var utility = Path.Combine(pwshModules, "Microsoft.PowerShell.Utility");
        Directory.CreateDirectory(utility);
        File.WriteAllText(Path.Combine(utility, "Microsoft.PowerShell.Utility.psd1"),
            "@{ ModuleVersion = '7.0.0.0'; GUID = '1da87e53-152b-403e-98dc-74d7b4d63d59'; CompatiblePSEditions = @('Core'); " +
            "PowerShellVersion = '3.0'; NestedModules = 'Microsoft.PowerShell.Commands.Utility.dll'; CmdletsToExport = @('Get-FileHash') }");
        var script = Path.Combine(_dir, "fetch.ps1");
        var hashFile = Path.Combine(_dir, "hash.txt");
        File.WriteAllText(script,
            $"param([string]$Dest)\nSet-Content -LiteralPath '{hashFile}' -Value (Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash\nexit 0");
        var inherited = Environment.GetEnvironmentVariable("PSModulePath");
        Environment.SetEnvironmentVariable("PSModulePath", pwshModules + ";" + inherited);
        try
        {
            await RuntimeDependencyService.RunFetcherAsync(
                "test", script, Path.Combine(_dir, "dest"), Path.Combine(_dir, "dest", "mpv.exe"), "--version",
                TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSModulePath", inherited);
        }

        Assert.True(File.Exists(hashFile), "the fetcher could not run Get-FileHash");
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(script))),
            File.ReadAllText(hashFile).Trim());
    }
}
