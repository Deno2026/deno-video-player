using System.Diagnostics;
using System.IO;
using System.Text;

namespace DenoVideoPlayer.Services;

/// <summary>
/// 로그 파일에 줄을 덧붙인다. 두 번째 실행(hand-off)이나 다른 프로세스가 같은 파일을 열고 있어도
/// 줄이 사라지지 않도록 공유 모드로 열고, 덧붙이기와 회전은 프로세스 간 mutex로 직렬화한다.
/// </summary>
internal sealed class LogFileSink
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly TimeSpan ProcessLockWait = TimeSpan.FromSeconds(2);

    private readonly string _path;
    private readonly string _mutexName;
    private readonly object _sync = new();
    private Mutex? _processMutex;

    public long MaxBytes { get; set; } = 1 * 1024 * 1024;
    public int RotateKeep { get; set; } = 1;

    public LogFileSink(string path, string mutexName)
    {
        _path = path;
        _mutexName = mutexName;
    }

    public void Append(string line)
    {
        try
        {
            lock (_sync)
            {
                var locked = AcquireProcessLock();
                try
                {
                    RotateIfNeeded();
                    using var stream = new FileStream(
                        _path, FileMode.Append, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete);
                    stream.Write(Utf8.GetBytes(line));
                }
                finally
                {
                    if (locked) _processMutex!.ReleaseMutex();
                }
            }
        }
        catch (Exception ex)
        {
            // 로깅 실패가 앱을 죽이면 안 됨
            Trace.TraceWarning($"Log append failed: {ex.Message}");
        }
    }

    private bool AcquireProcessLock()
    {
        try
        {
            _processMutex ??= new Mutex(initiallyOwned: false, _mutexName);
            return _processMutex.WaitOne(ProcessLockWait);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void RotateIfNeeded()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var fi = new FileInfo(_path);
            if (fi.Length < MaxBytes) return;

            // 가장 오래된 백업 정리 후 시프트
            for (var i = RotateKeep; i >= 1; i--)
            {
                var src = i == 1 ? _path : _path + "." + (i - 1);
                var dst = _path + "." + i;
                if (File.Exists(dst)) File.Delete(dst);
                if (File.Exists(src)) File.Move(src, dst);
            }
        }
        catch
        {
            // 회전 실패 시 그냥 진행
        }
    }
}
