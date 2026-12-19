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
