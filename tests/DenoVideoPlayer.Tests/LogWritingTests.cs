using System.Collections.Concurrent;
using System.IO;
using System.Text;
using DenoVideoPlayer.Services;

namespace DenoVideoPlayer.Tests;

public sealed class LogWritingTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "DenoLogWriting_" + Guid.NewGuid().ToString("N"));
    private readonly string _mutexName = @"Local\DenoVideoPlayerTests.Log." + Guid.NewGuid().ToString("N");

    public LogWritingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void FlushIsNotHeldBackByRoutineLinesDroppedWhileItWaits()
    {
        var failedFlushes = 0;
        for (var round = 0; round < 20; round++)
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var writer = new BufferedLogWriter(_ => { entered.Set(); release.Wait(10000); }, capacity: 1);
            writer.Write("first");
            Assert.True(entered.Wait(2000, TestContext.Current.CancellationToken));
            writer.Write("queued");

            using var spamming = new CancellationTokenSource();
            var spam = Task.Run(() => { while (!spamming.IsCancellationRequested) writer.Write("dropped"); },
                TestContext.Current.CancellationToken);
            var flush = Task.Run(() => writer.Flush(1500), TestContext.Current.CancellationToken);
            Thread.Sleep(50);
            spamming.Cancel();
            spam.Wait(TestContext.Current.CancellationToken);
            release.Set();

            if (!flush.Result) failedFlushes++;
            Assert.True(writer.CompleteAndWait(2000));
        }

        Assert.Equal(0, failedFlushes);
    }

    [Fact]
    public void TimedOutFlushLeavesNothingBehindThatCrowdsOutLaterLines()
    {
        using var firstEntered = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        using var queuedEntered = new ManualResetEventSlim();
        using var releaseQueued = new ManualResetEventSlim();
        var lines = new ConcurrentQueue<string>();
        var writer = new BufferedLogWriter(line =>
        {
            if (line == "first") { firstEntered.Set(); releaseFirst.Wait(10000); }
            if (line == "queued") { queuedEntered.Set(); releaseQueued.Wait(10000); }
            lines.Enqueue(line);
        }, capacity: 1);
        writer.Write("first");
        Assert.True(firstEntered.Wait(2000, TestContext.Current.CancellationToken));
        writer.Write("queued");

        Assert.False(writer.Flush(100));
        releaseFirst.Set();
        Assert.True(queuedEntered.Wait(2000, TestContext.Current.CancellationToken));
        writer.Write("later");
        releaseQueued.Set();

        Assert.True(writer.Flush(2000));
        Assert.True(writer.CompleteAndWait(2000));
        Assert.Equal(0, writer.DroppedCount);
        Assert.Equal(new[] { "first", "queued", "later" }, lines);
    }

    [Fact]
    public async Task RoutineLinesNeverTakeTheSlotAWaitingCriticalLineIsWaitingFor()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var lines = new ConcurrentQueue<string>();
        var writer = new BufferedLogWriter(line =>
        {
            if (line == "first") { entered.Set(); release.Wait(10000); }
            lines.Enqueue(line);
        }, capacity: 1);
        writer.Write("first");
        Assert.True(entered.Wait(2000, TestContext.Current.CancellationToken));
        writer.Write("queued");
        var critical = Task.Run(() => writer.Write("error", critical: true), TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        using var spamming = new CancellationTokenSource();
        var spam = Task.Run(() =>
        {
            var i = 0;
            while (!spamming.IsCancellationRequested) writer.Write("routine" + i++);
        }, TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        release.Set();
        await critical.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        spamming.Cancel();
        await spam;

        Assert.True(writer.Flush(5000));
        Assert.True(writer.CompleteAndWait(2000));
        var logged = lines.Where(line => !line.Contains("Routine log queue full"));
        Assert.Equal(new[] { "first", "queued", "error" }, logged.Take(3));
    }

    [Fact]
    public void CriticalLineKeepsEventOrderWithEarlierRoutineLines()
    {
        var lines = new List<string>();
        var writer = new BufferedLogWriter(line =>
        {
            Thread.Sleep(2);
            lock (lines) lines.Add(line);
        });

        for (var i = 0; i < 40; i++) writer.Write("info" + i);
        writer.Write("warn", critical: true);
        writer.Write("after");
        Assert.True(writer.Flush(5000));
        Assert.True(writer.CompleteAndWait());

        var expected = Enumerable.Range(0, 40).Select(i => "info" + i).Append("warn").Append("after");
        Assert.Equal(expected, lines);
    }

    [Fact]
    public async Task WarningBehindAQueuedBacklogReturnsWithoutWritingTheBacklog()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var lines = new ConcurrentQueue<string>();
        var writer = new BufferedLogWriter(line =>
        {
            entered.Set();
            release.Wait(10000);
            lines.Enqueue(line);
        });
        try
        {
            writer.Write("info0");
            Assert.True(entered.Wait(2000, TestContext.Current.CancellationToken));
            for (var i = 1; i <= 20; i++) writer.Write("info" + i);

            var warn = Task.Run(() => writer.Write("warn", critical: true), TestContext.Current.CancellationToken);

            Assert.Same(warn, await Task.WhenAny(warn, Task.Delay(3000, TestContext.Current.CancellationToken)));
        }
        finally
        {
            release.Set();
        }

        Assert.True(writer.Flush(5000));
        Assert.True(writer.CompleteAndWait());
        Assert.Equal(Enumerable.Range(0, 21).Select(i => "info" + i).Append("warn"), lines);
    }

    [Fact]
    public async Task CriticalLineIsKeptWhenTheQueueIsFull()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var lines = new ConcurrentQueue<string>();
        var writer = new BufferedLogWriter(line =>
        {
            entered.Set();
            release.Wait(10000);
            lines.Enqueue(line);
        }, capacity: 2);
        Task critical;
        try
        {
            writer.Write("first");
            Assert.True(entered.Wait(2000, TestContext.Current.CancellationToken));
            writer.Write("routine1");
            writer.Write("routine2");
            critical = Task.Run(() => writer.Write("error", critical: true), TestContext.Current.CancellationToken);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.False(critical.IsCompleted);
        }
        finally
        {
            release.Set();
        }

        await critical.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(writer.Flush(5000));
        Assert.True(writer.CompleteAndWait());
        Assert.Equal(new[] { "first", "routine1", "routine2", "error" }, lines);
        Assert.Equal(0, writer.DroppedCount);
    }

    [Fact]
    public void LinesWrittenAfterShutdownAreStillLogged()
    {
        var lines = new List<string>();
        var writer = new BufferedLogWriter(line => { lock (lines) lines.Add(line); });
        writer.Write("before");
        Assert.True(writer.CompleteAndWait());

        writer.Write("late");

        Assert.Equal(new[] { "before", "late" }, lines);
        Assert.Equal(0, writer.DroppedCount);
    }

    [Fact]
    public void AppendSucceedsWhileAnotherProcessHoldsTheFileOpen()
    {
        var path = Path.Combine(_dir, "log.txt");
        var sink = new LogFileSink(path, _mutexName);
        using var otherWriter = new FileStream(
            path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        otherWriter.Write(Encoding.UTF8.GetBytes("first-process\n"));
        otherWriter.Flush();

        sink.Append("second-process\n");

        Assert.Equal("first-process\nsecond-process\n", ReadShared(path));
    }

    [Fact]
    public async Task ConcurrentWritersLoseNoLines()
    {
        var path = Path.Combine(_dir, "log.txt");
        const int writers = 4;
        const int perWriter = 150;

        await Task.WhenAll(Enumerable.Range(0, writers).Select(writer => Task.Factory.StartNew(() =>
        {
            var sink = new LogFileSink(path, _mutexName);
            for (var i = 0; i < perWriter; i++) sink.Append($"w{writer}:{i}\n");
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)));

        var lines = ReadShared(path).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(writers * perWriter, lines.Length);
        for (var writer = 0; writer < writers; writer++)
            Assert.Equal(
                Enumerable.Range(0, perWriter).Select(i => $"w{writer}:{i}"),
                lines.Where(line => line.StartsWith($"w{writer}:", StringComparison.Ordinal)));
    }

    [Fact]
    public void FullLogIsRotatedAndKeepsWriting()
    {
        var path = Path.Combine(_dir, "log.txt");
        var sink = new LogFileSink(path, _mutexName) { MaxBytes = 64 };

        sink.Append(new string('a', 80) + "\n");
        sink.Append("fresh\n");

        Assert.Equal("fresh\n", ReadShared(path));
        Assert.Equal(new string('a', 80) + "\n", ReadShared(path + ".1"));
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
