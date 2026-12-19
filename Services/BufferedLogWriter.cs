using System.Diagnostics;

namespace DenoVideoPlayer.Services;

/// <summary>
/// Bounded best-effort routine logging. Critical lines share the queue, so the log keeps event order
/// and the caller never writes the backlog; they wait for room instead of being dropped. Lines written
/// after completion go straight to the sink, after every earlier queued line.
/// </summary>
public sealed class BufferedLogWriter
{
    private readonly Queue<string> _queue = new();
    private readonly int _capacity;
    private readonly Action<string> _sink;
    // _sync guards the queue and counters. _sinkSync makes dequeue-then-write one step, so lines
    // reach the sink in queue order and a line counted as written has really been written.
    private readonly object _sync = new();
    private readonly object _sinkSync = new();
    private readonly Thread _worker;
    private long _enqueued;
    private long _written;
    private long _nextCriticalTicket;
    private long _servingCriticalTicket;
    private long _dropped;
    private long _reportedDrops;
    private bool _closed;

    public long DroppedCount { get { lock (_sync) return _dropped; } }

    public BufferedLogWriter(Action<string> sink, int capacity = 1024)
    {
        _sink = sink;
        _capacity = Math.Max(1, capacity);
        // A dedicated thread keeps logging and Flush independent of thread-pool starvation.
        _worker = new Thread(Run) { IsBackground = true, Name = "Deno log writer" };
        _worker.Start();
    }

    public void Write(string line, bool critical = false)
    {
        lock (_sync)
        {
            // Error storms must not be discarded; a full queue holds the caller only until the worker frees a slot.
            // Waiting critical lines take freed slots in arrival order, and routine lines never take one first.
            if (critical)
            {
                var ticket = _nextCriticalTicket++;
                while (!_closed && (_queue.Count >= _capacity || ticket != _servingCriticalTicket))
                    Monitor.Wait(_sync);
                _servingCriticalTicket++;
                Monitor.PulseAll(_sync);
            }
            if (!_closed)
            {
                if (_queue.Count < _capacity && (critical || _servingCriticalTicket == _nextCriticalTicket))
                {
                    _queue.Enqueue(line);
                    _enqueued++;
                    Monitor.PulseAll(_sync);
                }
                else _dropped++;
                return;
            }
        }
        WriteInOrder(line);
    }

    private void Run()
    {
        while (true)
        {
            lock (_sync)
            {
                while (_queue.Count == 0 && !_closed) Monitor.Wait(_sync);
                if (_queue.Count == 0) return;
            }
            lock (_sinkSync) DrainQueuedLocked();
        }
    }

    private void WriteInOrder(string line)
    {
        lock (_sinkSync)
        {
            DrainQueuedLocked();
            WriteToSink(line);
        }
    }

    // Caller holds _sinkSync.
    private void DrainQueuedLocked()
    {
        while (true)
        {
            string line;
            lock (_sync)
            {
                if (_queue.Count == 0) break;
                line = _queue.Dequeue();
                Monitor.PulseAll(_sync);
            }
            WriteToSink(line);
            lock (_sync)
            {
                _written++;
                Monitor.PulseAll(_sync);
            }
        }

        long dropped;
        lock (_sync) dropped = _dropped;
        if (dropped != _reportedDrops)
        {
            WriteToSink($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] Warn  Routine log queue full; skipped {dropped - _reportedDrops} lines.\n");
            _reportedDrops = dropped;
        }
    }

    private void WriteToSink(string line)
    {
        try { _sink(line); }
        catch { /* Logging must never fail playback or shutdown. */ }
    }

    // Lines leave the queue in order, so once as many lines are written as were queued before this call,
    // every one of the caller's earlier lines is on the sink.
    public bool Flush(int timeoutMs = 500)
    {
        var timer = Stopwatch.StartNew();
        lock (_sync)
        {
            var target = _enqueued;
            while (_written < target)
            {
                var remaining = timeoutMs - (int)timer.ElapsedMilliseconds;
                if (remaining <= 0) return false;
                Monitor.Wait(_sync, remaining);
            }
            return true;
        }
    }

    public bool CompleteAndWait(int timeoutMs = 750)
    {
        var timer = Stopwatch.StartNew();
        lock (_sync)
        {
            _closed = true;
            Monitor.PulseAll(_sync);
        }
        if (!_worker.Join(timeoutMs)) return false;
        // A late writer may still be writing lines it took off the queue; those leave only under _sinkSync.
        if (!Monitor.TryEnter(_sinkSync, Math.Max(0, timeoutMs - (int)timer.ElapsedMilliseconds))) return false;
        Monitor.Exit(_sinkSync);
        return true;
    }
}
