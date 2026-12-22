using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace DenoVideoPlayer.Tests;

// The download scripts run offline here: their archives are local files.
public sealed class FetchScriptTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "DenoFetch_" + Guid.NewGuid().ToString("N"));
    private readonly string _portable;

    public FetchScriptTests()
    {
        _portable = Path.Combine(_dir, "Player [1]");
        Directory.CreateDirectory(_portable);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // Stands in for mpv.exe and ffmpeg.exe: passes the version check, or, when asked to, reports
    // that the check is running and stays there.
    private async Task<string> BuildFakeRuntimeAsync()
    {
        var executable = Path.Combine(_dir, "fake-runtime.exe");
        var script = Path.Combine(_dir, "build-fake.ps1");
        File.WriteAllText(script, """
            param([string]$Output)
            $ErrorActionPreference = 'Stop'
            Add-Type -OutputType ConsoleApplication -OutputAssembly $Output -TypeDefinition @'
            public static class FakeRuntime
            {
                public static int Main()
                {
                    var stall = System.Environment.GetEnvironmentVariable("DVP_STALL_EVENT");
                    if (!string.IsNullOrEmpty(stall))
                    {
                        System.IO.File.WriteAllText(System.Environment.GetEnvironmentVariable("DVP_STALL_PID"),
                            System.Diagnostics.Process.GetCurrentProcess().Id.ToString());
                        System.Threading.EventWaitHandle.OpenExisting(stall).Set();
                        System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite);
                    }
                    System.Console.WriteLine("fake runtime");
                    return 0;
                }
            }
            '@
            """);
        var result = await WindowsPowerShell.RunAsync(script, ["-Output", executable]);
        Assert.True(result.ExitCode == 0 && File.Exists(executable), result.Output);
        return executable;
    }

    private static string Sha256(string path)
        => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public async Task PortableCopyInAFolderWithBracketsInstallsMpvWithItsBundledExtractor()
    {
        var fetch = WindowsPowerShell.CopyShippedTool(_portable, "fetch-mpv.ps1");
        var extractor = WindowsPowerShell.CopyShippedTool(_portable, "7zr.exe");
        var payload = Path.Combine(_dir, "payload");
        Directory.CreateDirectory(payload);
        File.Copy(await BuildFakeRuntimeAsync(), Path.Combine(payload, "mpv.exe"));
        File.WriteAllText(Path.Combine(payload, "sibling.dll"), "library");
        var archive = Path.Combine(_dir, "mpv.7z");
        var pack = new ProcessStartInfo(extractor) { CreateNoWindow = true, UseShellExecute = false };
        foreach (var argument in new[] { "a", "-y", archive, Path.Combine(payload, "*") })
            pack.ArgumentList.Add(argument);
        using (var packer = Process.Start(pack)!)
        {
            await packer.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, packer.ExitCode);
        }
        string[] arguments =
        [
            "-DenoBuildOnly", "-DenoBuildUrl", new Uri(archive).AbsoluteUri, "-DenoBuildSha256", Sha256(archive)
        ];

        var installed = await WindowsPowerShell.RunAsync(fetch, arguments);

        var runtime = Path.Combine(_portable, "runtime", "mpv");
        Assert.True(installed.ExitCode == 0, installed.Output);
        Assert.Equal(
            new[] { "mpv.exe", "sibling.dll" },
            Directory.EnumerateFileSystemEntries(runtime).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        File.Delete(archive);
        var again = await WindowsPowerShell.RunAsync(fetch, arguments.Append("-SkipIfExists"));
        Assert.True(again.ExitCode == 0, again.Output);
    }

    [Fact]
    public async Task InterruptedFfmpegDownloadLeavesNothingInTempAndTheNextRunCleansUp()
    {
        var fetch = WindowsPowerShell.CopyShippedTool(_portable, "fetch-ffmpeg.ps1");
        var fake = await BuildFakeRuntimeAsync();
        var payload = Path.Combine(_dir, "payload", "ffmpeg-build", "bin");
        Directory.CreateDirectory(payload);
        File.Copy(fake, Path.Combine(payload, "ffmpeg.exe"));
        File.Copy(fake, Path.Combine(payload, "ffprobe.exe"));
        var archive = Path.Combine(_dir, "ffmpeg.zip");
        ZipFile.CreateFromDirectory(Path.Combine(_dir, "payload"), archive);

        // The release lookup is answered here, so the script never reaches GitHub.
        var wrapper = Path.Combine(_dir, "offline.ps1");
        File.WriteAllText(wrapper, """
            function Invoke-WebRequest {
                param([switch]$UseBasicParsing, $Method, $Headers, $Uri, $OutFile)
                if (-not $OutFile) { throw 'offline test' }
                Microsoft.PowerShell.Utility\Invoke-WebRequest -UseBasicParsing -Uri $Uri -OutFile $OutFile
            }
            function Invoke-RestMethod {
                param($Headers, $Uri)
                [pscustomobject]@{ assets = @([pscustomobject]@{
                    name = 'ffmpeg-master-latest-win64-lgpl.zip'
                    browser_download_url = $env:DVP_ARCHIVE_URL
                    digest = "sha256:$env:DVP_ARCHIVE_SHA256"
                }) }
            }
            & $env:DVP_SCRIPT
            exit $LASTEXITCODE
            """);
        var temp = Path.Combine(_dir, "temp");
        Directory.CreateDirectory(temp);
        var environment = new Dictionary<string, string>
        {
            ["TEMP"] = temp,
            ["TMP"] = temp,
            ["DVP_SCRIPT"] = fetch,
            ["DVP_ARCHIVE_URL"] = new Uri(archive).AbsoluteUri,
            ["DVP_ARCHIVE_SHA256"] = Sha256(archive),
        };
        var stallName = @"Local\DenoVideoPlayerTests.Stall." + Guid.NewGuid().ToString("N");
        var stallPid = Path.Combine(_dir, "stall.pid");
        using var stalled = new EventWaitHandle(false, EventResetMode.ManualReset, stallName);
        var stallingEnvironment = new Dictionary<string, string>(environment)
        {
            ["DVP_STALL_EVENT"] = stallName,
            ["DVP_STALL_PID"] = stallPid,
        };

        using (var interrupted = WindowsPowerShell.Start(wrapper, [], stallingEnvironment))
        {
            var reached = Task.Run(() => stalled.WaitOne(TimeSpan.FromMinutes(1)), TestContext.Current.CancellationToken);
            var exited = interrupted.WaitForExitAsync(TestContext.Current.CancellationToken);
            if (await Task.WhenAny(reached, exited) == exited || !await reached)
            {
                var early = await WindowsPowerShell.FinishAsync(interrupted);
                Assert.Fail("The download never got as far as checking the extracted executable.\n" + early.Output);
            }
            using var child = Process.GetProcessById(int.Parse(File.ReadAllText(stallPid)));
            interrupted.Kill(entireProcessTree: true);
            await interrupted.WaitForExitAsync(TestContext.Current.CancellationToken);
            await child.WaitForExitAsync(TestContext.Current.CancellationToken);
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(temp, "*ffmpeg*"));

        var next = await WindowsPowerShell.RunAsync(wrapper, [], environment);

        Assert.True(next.ExitCode == 0, next.Output);
        Assert.Equal(
            new[] { "ffmpeg.exe", "ffprobe.exe" },
            Directory.EnumerateFileSystemEntries(Path.Combine(_portable, "runtime", "ffmpeg"))
                .Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }
}
