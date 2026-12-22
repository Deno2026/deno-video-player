using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace DenoVideoPlayer.Services;

/// <summary>
/// 한 사용자 세션에 Deno Video Player 인스턴스를 하나만 유지. 두 번째 실행은
/// 첫 인스턴스에 명령줄 인자를 named pipe로 전달하고 자기 자신은 종료한다.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private const string DefaultMutexName = @"Local\DenoVideoPlayer.SingleInstance.Mutex";
    private static readonly string DefaultPipeName =
        $"DenoVideoPlayer.SingleInstance.Pipe.Session{GetCurrentSessionId()}";

    private const int DefaultConnectTimeoutMs = 1000;
    private static readonly TimeSpan DefaultHandOffWindow = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ClaimRetryDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan PipeCreateRetryDelay = TimeSpan.FromMilliseconds(250);

    private readonly string _mutexName;
    private readonly string _pipeName;
    private readonly TimeSpan _handOffWindow;
    private readonly Func<string[], bool> _sendArgs;
    private Mutex? _mutex;
    private bool _ownsMutex;
    private CancellationTokenSource? _cts;
    private Task? _serverLoop;
    private int _pipeCreateAttempts;

    public SingleInstance() : this(DefaultMutexName, DefaultPipeName) { }

    internal SingleInstance(string mutexName, string pipeName,
        TimeSpan? handOffWindow = null, Func<string[], bool>? sendArgs = null)
    {
        _mutexName = mutexName;
        _pipeName = pipeName;
        _handOffWindow = handOffWindow ?? DefaultHandOffWindow;
        _sendArgs = sendArgs ?? TrySendArgs;
    }

    internal int PipeCreateAttempts => Volatile.Read(ref _pipeCreateAttempts);

    /// <summary>
    /// 다른 인스턴스가 보낸 인자를 받는다. UI 스레드 마샬링은 호출자 책임.
    /// 구독자가 아직 없을 때 들어온 인자는 _pending에 보관 → 구독 시점에 drain.
    /// </summary>
    public event Action<string[]>? ArgsReceived
    {
        add
        {
            string[][] backlog;
            lock (_sync)
            {
                _argsReceived += value;
                backlog = value is not null && _pending.Count > 0
                    ? _pending.ToArray()
                    : Array.Empty<string[]>();
                if (backlog.Length > 0) _pending.Clear();
            }
            if (value is not null)
                foreach (var args in backlog) { try { value(args); } catch { } }
        }
        remove { lock (_sync) { _argsReceived -= value; } }
    }
    private Action<string[]>? _argsReceived;
    private readonly object _sync = new();
    private readonly List<string[]> _pending = new();

    private static int GetCurrentSessionId()
    {
        try { return System.Diagnostics.Process.GetCurrentProcess().SessionId; }
        catch { return 0; }
    }

    /// <returns>
    /// true면 우리가 첫 인스턴스(서버 시작 OK). false면 인자를 전달했으므로 종료해야 함.
    /// 기존 인스턴스가 종료 중이거나 응답하지 않으면 그 인스턴스가 소유권을 놓을 때까지 기다렸다가
    /// 직접 소유한다. 그래야 이번 실행의 파일을 잃지 않는다.
    /// </returns>
    public bool TryClaim(string[] args)
    {
        _mutex = new Mutex(initiallyOwned: false, _mutexName);
        var elapsed = Stopwatch.StartNew();
        while (!TryAcquire(TimeSpan.Zero))
        {
            if (_sendArgs(args)) return false;
            // 연결 시도(최대 1초) 중에 소유자가 놓았을 수 있으니 마감 확인 전에 한 번 더 잡아 본다.
            if (TryAcquire(ClaimRetryDelay)) break;
            if (elapsed.Elapsed >= _handOffWindow) return false;
        }

        _ownsMutex = true;
        StartServer();
        return true;
    }

    private bool TryAcquire(TimeSpan timeout)
    {
        try
        {
            return _mutex!.WaitOne(timeout, false);
        }
        catch (AbandonedMutexException)
        {
            return true; // 이전 인스턴스가 비정상 종료했음
        }
    }

    /// <summary>
    /// 창을 닫기 시작하는 시점에 호출한다. 이후 들어오는 실행은 죽어가는 창에 인자를 맡기지 않고
    /// 소유권이 풀릴 때까지 기다렸다가 직접 첫 인스턴스가 된다.
    /// </summary>
    public void StopAccepting()
    {
        try { _cts?.Cancel(); } catch { }
        try { _serverLoop?.Wait(500); } catch { }
    }

    /// <summary>
    /// 설정 저장 직후 호출한다. 기다리던 실행이 저장된 설정을 읽고 첫 인스턴스가 되도록 소유권을 놓는다.
    /// 소유권을 얻은 스레드에서 호출해야 한다.
    /// </summary>
    public void BeginShutdown()
    {
        StopAccepting();
        ReleaseOwnership();
    }

    private void StartServer()
    {
        _cts = new CancellationTokenSource();
        _serverLoop = Task.Run(() => ServerLoopAsync(_cts.Token));
    }

    private async Task ServerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                Interlocked.Increment(ref _pipeCreateAttempts);
                server = new NamedPipeServerStream(
                    _pipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                using var reader = new StreamReader(server, new UTF8Encoding(false));
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(line))
                {
                    string[]? args = null;
                    try { args = JsonSerializer.Deserialize<string[]>(line); } catch { }
                    if (args is not null)
                    {
                        Action<string[]>? handler;
                        lock (_sync)
                        {
                            handler = _argsReceived;
                            if (handler is null) _pending.Add(args);
                        }
                        if (handler is not null) handler(args);
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                // 이전 인스턴스가 아직 pipe를 쥐고 있으면 생성이 계속 실패한다.
                try { await Task.Delay(PipeCreateRetryDelay, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
            finally
            {
                try { server?.Dispose(); } catch { }
            }
        }
    }

    private bool TrySendArgs(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".", _pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(DefaultConnectTimeoutMs);
            using var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            writer.WriteLine(JsonSerializer.Serialize(args));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ReleaseOwnership()
    {
        if (!_ownsMutex) return;
        _ownsMutex = false;
        try { _mutex?.ReleaseMutex(); } catch { }
    }

    public void Dispose()
    {
        StopAccepting();
        ReleaseOwnership();
        _mutex?.Dispose();
        _mutex = null;
    }
}
