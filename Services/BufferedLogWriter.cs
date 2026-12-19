using System.Diagnostics;
using System.Threading.Channels;

namespace DenoVideoPlayer.Services;

/// <summary>
/// Bounded best-effort routine logging. Critical lines share the queue, so the log keeps event order
/// and the caller never writes the backlog; they wait for room instead of being dropped. Lines written
/// after completion go straight to the sink, after every earlier queued line.
/// </summary>
public sealed class BufferedLogWriter
{
    // A Reached marker carries no line; the worker signals it once every entry queued ahead of it is written.
    private readonly record struct Entry(string? Line, ManualResetEventSlim? Reached);

    private readonly Channel<Entry> _queue;
    private readonly Action<string> _sink;
    private readonly object _sinkSync = new();
    private readonly Task _worker;
    private long _dropped;
    private long _reportedDrops;
    private volatile bool _closed;

    public long DroppedCount => Interlocked.Read(ref _dropped);

    public BufferedLogWriter(Action<string> sink, int capacity = 1024)
    {
        _sink = sink;
        _queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(capacity)
        {
            SingleReader = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });
        _worker = Task.Run(DrainAsync);
    }

    public void Write(string line, bool critical = false)
    {
        if (_closed)
        {
            WriteInOrder(line);
            return;
        }
        var entry = new Entry(line, null);
        if (_queue.Writer.TryWrite(entry)) return;
        if (critical && !_closed && WaitForRoom(entry, Timeout.Infinite)) return;
        if (_closed || critical) WriteInOrder(line);
        else Interlocked.Increment(ref _dropped);
    }

    // Error storms must not be discarded; a full queue holds the caller only until the worker frees a slot.
    private bool WaitForRoom(Entry entry, int timeoutMs)
    {
        try
        {
            return _queue.Writer.WriteAsync(entry).AsTask().Wait(timeoutMs);
        }
        catch (AggregateException error) when (error.InnerException is ChannelClosedException)
        {
            return false;
        }
    }

    private async Task DrainAsync()
    {
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            lock (_sinkSync) DrainQueuedLocked();
        }
    }

    private void WriteInOrder(string line)
    {
        lock (_sinkSync)
        {
            DrainQueuedLocked();
            WriteToSinkLocked(line);
        }
    }

    // Lines leave the queue only under _sinkSync and reach the sink before it is released.
    private void DrainQueuedLocked()
    {
        while (_queue.Reader.TryRead(out var entry))
        {
            if (entry.Reached is { } reached) reached.Set();
            else WriteToSinkLocked(entry.Line!);
        }

        var dropped = DroppedCount;
        if (dropped != _reportedDrops)
        {
            WriteToSinkLocked($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] Warn  Routine log queue full; skipped {dropped - _reportedDrops} lines.\n");
            _reportedDrops = dropped;
        }
    }

    private void WriteToSinkLocked(string line)
    {
        try { _sink(line); }
        catch { /* Logging must never fail playback or shutdown. */ }
    }

    public bool Flush(int timeoutMs = 500)
    {
        if (_closed) return WaitForWorker(timeoutMs);
        var timer = Stopwatch.StartNew();
        // Not disposed: a marker that outlives the timeout is still signalled later by the worker.
        var reached = new ManualResetEventSlim();
        int Remaining() => Math.Max(0, timeoutMs - (int)timer.ElapsedMilliseconds);
        if (!WaitForRoom(new Entry(null, reached), timeoutMs))
            return _closed && WaitForWorker(Remaining());
        return reached.Wait(Remaining());
    }

    private bool WaitForWorker(int timeoutMs)
    {
        try { return _worker.Wait(timeoutMs); }
        catch { return false; }
    }

    public bool CompleteAndWait(int timeoutMs = 750)
    {
        _closed = true;
        _queue.Writer.TryComplete();
        return WaitForWorker(timeoutMs);
    }
}
