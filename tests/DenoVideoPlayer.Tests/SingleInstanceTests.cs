using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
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
        Assert.Equal(new[] { @"C:\media\clip.mp4" }, await received.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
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
    public async Task OwnerLettingGoDuringTheLastHandOffAttemptStillLetsTheLaunchClaim()
    {
        var closing = NewOwnerThread();
        var launching = NewOwnerThread();
        var oldInstance = NewInstance(closing);
        var received = new ConcurrentQueue<string[]>();
        Assert.True(closing.Run(() => oldInstance.TryClaim(Array.Empty<string>())));
        oldInstance.ArgsReceived += received.Enqueue;
        closing.Run(() => { oldInstance.StopAccepting(); return 0; });

        var newInstance = new SingleInstance(_mutexName, _pipeName,
            handOffWindow: TimeSpan.FromMilliseconds(1000), connectTimeoutMs: 800);
        _cleanup.Add(new DisposeOn(launching, newInstance));
        var launch = Task.Run(
            () => launching.Run(() => newInstance.TryClaim(new[] { @"C:\media\clip.mp4" })),
            TestContext.Current.CancellationToken);

        // The second connect attempt spans roughly 0.9-1.7 s, so this release lands after the deadline.
        await Task.Delay(1300, TestContext.Current.CancellationToken);
        closing.Run(() => { oldInstance.BeginShutdown(); return 0; });

        Assert.True(await launch.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Empty(received);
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
        Assert.False(second.Run(() => launched.TryClaim(new[] { "late.mp4" })));

        Assert.InRange(attemptsWhileBlocked, 1, 4);
        Assert.Equal(new[] { "late.mp4" }, await received.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }
}
