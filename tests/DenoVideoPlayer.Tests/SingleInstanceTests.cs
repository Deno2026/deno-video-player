using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using DenoVideoPlayer.Services;

namespace DenoVideoPlayer.Tests;

public sealed class SingleInstanceTests : IDisposable
{
    private readonly string _mutexName = @"Local\DenoVideoPlayerTests.Mutex." + Guid.NewGuid().ToString("N");
    private readonly string _pipeName = "DenoVideoPlayerTests.Pipe." + Guid.NewGuid().ToString("N");
    private readonly List<IDisposable> _cleanup = new();

    public void Dispose()
    {
        for (var i = _cleanup.Count - 1; i >= 0; i--)
            try { _cleanup[i].Dispose(); } catch { }
    }

    // A mutex belongs to the thread that took it, as in the app where the UI thread claims and releases.
    private sealed class OwnerThread : IDisposable
    {
        private readonly BlockingCollection<Action> _work = new();
        private readonly Thread _thread;

        public OwnerThread()
        {
            _thread = new Thread(() =>
            {
                foreach (var action in _work.GetConsumingEnumerable()) action();
            }) { IsBackground = true };
            _thread.Start();
        }

        public T Run<T>(Func<T> function)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _work.Add(() =>
            {
                try { completion.SetResult(function()); }
                catch (Exception error) { completion.SetException(error); }
            });
            return completion.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            _work.CompleteAdding();
            _thread.Join(2000);
        }
    }

    private OwnerThread NewOwnerThread()
    {
        var thread = new OwnerThread();
        _cleanup.Add(thread);
        return thread;
    }

    private SingleInstance NewInstance(OwnerThread thread)
    {
        var instance = new SingleInstance(_mutexName, _pipeName);
        _cleanup.Add(new DisposeOn(thread, instance));
        return instance;
    }

    private sealed class DisposeOn(OwnerThread thread, SingleInstance instance) : IDisposable
    {
        public void Dispose() => thread.Run(() => { instance.Dispose(); return 0; });
    }

    [Fact]
    public async Task SecondLaunchHandsItsArgumentsToTheRunningInstance()
    {
        var first = NewOwnerThread();
        var second = NewOwnerThread();
        var owner = NewInstance(first);
        var received = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(first.Run(() => owner.TryClaim(Array.Empty<string>())));
        owner.ArgsReceived += args => received.TrySetResult(args);

        var launched = NewInstance(second);
        var claimed = second.Run(() => launched.TryClaim(new[] { @"C:\media\clip.mp4" }));

        Assert.False(claimed);
        Assert.False(launched.FileNotDelivered);
        Assert.Equal(new[] { @"C:\media\clip.mp4" }, await received.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SecondLaunchResolvesRelativePathsAgainstItsOwnFolderAndLeavesTheRestAlone()
    {
        var first = NewOwnerThread();
        var second = NewOwnerThread();
        var owner = NewInstance(first);
        var received = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(first.Run(() => owner.TryClaim(Array.Empty<string>())));
        owner.ArgsReceived += args => received.TrySetResult(args);

        var dashed = "-" + Guid.NewGuid().ToString("N") + ".mp4";
        var dashedPath = Path.Combine(Environment.CurrentDirectory, dashed);
        var launched = NewInstance(second);
        File.WriteAllBytes(dashedPath, []);
        try
        {
            Assert.False(second.Run(() => launched.TryClaim(
                [dashed, "--option", @"media\clip.mp4", "https://example.invalid/clip.mp4", @"C:\media\clip.mp4"])));
        }
        finally { File.Delete(dashedPath); }

        Assert.Equal(
            new[]
            {
                dashedPath,
                "--option",
                Path.Combine(Environment.CurrentDirectory, "media", "clip.mp4"),
                "https://example.invalid/clip.mp4",
                @"C:\media\clip.mp4",
            },
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    private static PipeSecurity PipeFor(SecurityIdentifier user)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    private NamedPipeServerStream NewPipe(PipeSecurity security) => NamedPipeServerStreamAcl.Create(
        _pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);

    private static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User!;
    }

    [Fact]
    public async Task TheRunningInstanceAdmitsItsOwnUserAndNobodyElse()
    {
        var first = NewOwnerThread();
        var owner = NewInstance(first);
        Assert.True(first.Run(() => owner.TryClaim(Array.Empty<string>())));

        using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out);
        await client.ConnectAsync(5000, TestContext.Current.CancellationToken);
        var access = client.GetAccessControl();
        var rules = access.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();

        // The user SID is what an elevated and a normal process share; the token owner is not.
        Assert.Equal(CurrentUser(), access.GetOwner(typeof(SecurityIdentifier)));
        Assert.NotEmpty(rules);
        Assert.All(rules, rule => Assert.Equal(CurrentUser(), rule.IdentityReference));
    }

    [Fact]
    public async Task SecondLaunchDeliversToAPipeLockedToTheUser()
    {
        var running = NewOwnerThread();
        var launching = NewOwnerThread();
        using var held = new Mutex(false, _mutexName);
        Assert.True(running.Run(() => held.WaitOne(0)));
        var security = PipeFor(CurrentUser());
        security.SetOwner(CurrentUser());
        using var server = NewPipe(security);
        var line = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
            using var reader = new StreamReader(server, new UTF8Encoding(false));
            return await reader.ReadLineAsync(TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        var launched = NewInstance(launching);
        var claimed = launching.Run(() => launched.TryClaim(new[] { @"C:\media\clip.mp4" }));

        Assert.False(claimed);
        Assert.False(launched.FileNotDelivered);
        Assert.Contains("clip.mp4", await line.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        running.Run(() => { held.ReleaseMutex(); return 0; });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LaunchRefusedByTheRunningInstanceReportsAFileItCouldNotDeliver(bool withFile)
    {
        var running = NewOwnerThread();
        var launching = NewOwnerThread();
        using var held = new Mutex(false, _mutexName);
        Assert.True(running.Run(() => held.WaitOne(0)));
        using var refusing = NewPipe(PipeFor(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)));
        var launched = new SingleInstance(_mutexName, _pipeName, handOffWindow: TimeSpan.Zero);
        _cleanup.Add(new DisposeOn(launching, launched));
        var file = Path.Combine(AppContext.BaseDirectory, "README.md");

        var claimed = launching.Run(() => launched.TryClaim(withFile ? [file] : []));

        Assert.False(claimed);
        Assert.Equal(withFile, launched.FileNotDelivered);
        running.Run(() => { held.ReleaseMutex(); return 0; });
    }

    [Fact]
    public void LaunchThatMayNotOpenTheRunningInstancesLockReportsItsFileInsteadOfCrashing()
    {
        var launching = NewOwnerThread();
        var security = new MutexSecurity();
        security.AddAccessRule(new MutexAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), MutexRights.FullControl, AccessControlType.Allow));
        using var foreign = MutexAcl.Create(false, _mutexName, out _, security);
        var launched = NewInstance(launching);
        var file = Path.Combine(AppContext.BaseDirectory, "README.md");

        var claimed = launching.Run(() => launched.TryClaim([file]));

        Assert.False(claimed);
        Assert.True(launched.FileNotDelivered);
    }

    [Fact]
    public void LaunchWhileTheOwnerIsClosingBecomesTheOwnerInsteadOfLosingItsFile()
    {
        var closing = NewOwnerThread();
        var launching = NewOwnerThread();
        var oldInstance = NewInstance(closing);
        Assert.True(closing.Run(() => oldInstance.TryClaim(Array.Empty<string>())));
        closing.Run(() => { oldInstance.BeginShutdown(); return 0; });

        var newInstance = NewInstance(launching);
        var claimed = launching.Run(() => newInstance.TryClaim(new[] { @"C:\media\clip.mp4" }));

        Assert.True(claimed);
    }

    [Fact]
    public async Task LaunchDuringTheClosingIntervalWaitsForTheOwnerInsteadOfHandingItsFileToTheClosingWindow()
    {
        var closing = NewOwnerThread();
        var launching = NewOwnerThread();
        var oldInstance = NewInstance(closing);
        var received = new ConcurrentQueue<string[]>();
        Assert.True(closing.Run(() => oldInstance.TryClaim(Array.Empty<string>())));
        oldInstance.ArgsReceived += received.Enqueue;
        closing.Run(() => { oldInstance.StopAccepting(); return 0; });

        var newInstance = NewInstance(launching);
        var launch = Task.Run(
            () => launching.Run(() => newInstance.TryClaim(new[] { @"C:\media\clip.mp4" })),
            TestContext.Current.CancellationToken);

        var finishedEarly = await Task.WhenAny(launch, Task.Delay(500, TestContext.Current.CancellationToken)) == launch;
        Assert.False(finishedEarly);
        Assert.Empty(received);

        closing.Run(() => { oldInstance.BeginShutdown(); return 0; });

        Assert.True(await launch.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Empty(received);
    }

    [Fact]
    public void OwnerLettingGoDuringTheLastHandOffAttemptStillLetsTheLaunchClaim()
    {
        var closing = NewOwnerThread();
        var launching = NewOwnerThread();
        var oldInstance = NewInstance(closing);
        Assert.True(closing.Run(() => oldInstance.TryClaim(Array.Empty<string>())));
        closing.Run(() => { oldInstance.StopAccepting(); return 0; });

        // With no hand-off window the first attempt is already the last one; the owner lets go while it runs.
        var newInstance = new SingleInstance(_mutexName, _pipeName, handOffWindow: TimeSpan.Zero,
            sendArgs: _ =>
            {
                closing.Run(() => { oldInstance.BeginShutdown(); return 0; });
                return false;
            });
        _cleanup.Add(new DisposeOn(launching, newInstance));

        Assert.True(launching.Run(() => newInstance.TryClaim(new[] { @"C:\media\clip.mp4" })));
    }

    [Fact]
    public void LaunchWaitsForAnUnresponsiveOwnerToLetGoInsteadOfLosingItsFile()
    {
        var unresponsive = NewOwnerThread();
        var launching = NewOwnerThread();
        using var heldMutex = new Mutex(false, _mutexName);
        Assert.True(unresponsive.Run(() => heldMutex.WaitOne(0)));
        _ = Task.Delay(300, TestContext.Current.CancellationToken).ContinueWith(_ => unresponsive.Run(() => { heldMutex.ReleaseMutex(); return 0; }));

        var launched = NewInstance(launching);
        var claimed = launching.Run(() => launched.TryClaim(new[] { @"C:\media\clip.mp4" }));

        Assert.True(claimed);
    }

    [Fact]
    public async Task FailedPipeCreationIsRetriedWithADelayAndRecoversWhenThePipeIsFree()
    {
        var first = NewOwnerThread();
        var second = NewOwnerThread();
        using var oldHolder = new NamedPipeServerStream(
            _pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var owner = NewInstance(first);
        var received = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.ArgsReceived += args => received.TrySetResult(args);

        Assert.True(first.Run(() => owner.TryClaim(Array.Empty<string>())));
        await Task.Delay(500, TestContext.Current.CancellationToken);
        var attemptsWhileBlocked = owner.PipeCreateAttempts;
        oldHolder.Dispose();

        var launched = NewInstance(second);
        Assert.False(second.Run(() => launched.TryClaim(new[] { @"C:\media\late.mp4" })));

        Assert.InRange(attemptsWhileBlocked, 1, 4);
        Assert.Equal(new[] { @"C:\media\late.mp4" }, await received.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }
}
