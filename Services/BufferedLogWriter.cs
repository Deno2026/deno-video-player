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
    private readonly Channel<string> _queue;
    private readonly Action<string> _sink;
    private readonly object _sinkSync = new();
    private readonly AutoResetEvent _progress = new(false);
    private readonly Task _worker;
    private long _accepted;
    private long _completed;
    private long _dropped;
    private long _reportedDrops;
    private volatile bool _closed;

    public long DroppedCount => Interlocked.Read(ref _dropped);

    public BufferedLogWriter(Action<string> sink, int capacity = 1024)
    {
        _sink = sink;
        _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(capacity)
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
        // Counted before it can be dequeued, so Flush's target always covers every line the worker has written.
        Interlocked.Increment(ref _accepted);
        if (_queue.Writer.TryWrite(line)) return;
        if (critical && !_closed && WriteWhenRoomFrees(line)) return;
        Interlocked.Decrement(ref _accepted);
        if (_closed || critical) WriteInOrder(line);
        else Interlocked.Increment(ref _dropped);
    }

    // Error storms must not be discarded; a full queue holds the caller only until the worker frees a slot.
    private bool WriteWhenRoomFrees(string line)
    {
        try
        {
            _queue.Writer.WriteAsync(line).AsTask().GetAwaiter().GetResult();
            return true;
        }
        catch (ChannelClosedException)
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
        var wrote = false;
        while (_queue.Reader.TryRead(out var queued))
        {
            WriteToSinkLocked(queued);
            Interlocked.Increment(ref _completed);
            wrote = true;
        }

        var dropped = DroppedCount;
        if (dropped != _reportedDrops)
        {
            WriteToSinkLocked($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] Warn  Routine log queue full; skipped {dropped - _reportedDrops} lines.\n");
            _reportedDrops = dropped;
        }
        if (wrote) _progress.Set();
    }

    private void WriteToSinkLocked(string line)
    {
        try { _sink(line); }
        catch { /* Logging must never fail playback or shutdown. */ }
    }

    public bool Flush(int timeoutMs = 500)
    {
        var target = Interlocked.Read(ref _accepted);
        var timer = Stopwatch.StartNew();
        while (Interlocked.Read(ref _completed) < target)
        {
            var remaining = timeoutMs - (int)timer.ElapsedMilliseconds;
            if (remaining <= 0) return false;
            _progress.WaitOne(remaining);
        }
        return true;
    }

    public bool CompleteAndWait(int timeoutMs = 750)
    {
        _closed = true;
        _queue.Writer.TryComplete();
        try { return _worker.Wait(timeoutMs); }
        catch { return false; }
    }
}
