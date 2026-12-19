using System.IO;

namespace DenoVideoPlayer.Services;

/// <summary>
/// 가벼운 파일 로거. %APPDATA%\DenoVideoPlayer\log.txt 한 파일.
/// 사용자 문제 보고 시 실제로 무엇이 일어났는지 추적용.
/// 노이즈 줄이려고 Debug 레벨은 기본 비활성.
/// </summary>
public static class AppLog
{
    public enum Level { Debug, Info, Warn, Error }

    public static bool DebugEnabled { get; set; } = false;
    public static long MaxBytes { get => Sink.MaxBytes; set => Sink.MaxBytes = value; }   // 기본 1 MB
    public static int RotateKeep { get => Sink.RotateKeep; set => Sink.RotateKeep = value; } // log.txt, log.txt.1

    private static readonly object Sync = new();
    private static readonly string Dir =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DenoVideoPlayer");
    private static readonly string FilePath = System.IO.Path.Combine(Dir, "log.txt");
    private static readonly LogFileSink Sink = new(FilePath, @"Local\DenoVideoPlayer.Log.Mutex");
    private static bool _started;
    private static BufferedLogWriter? _writer;

    public static string Path => FilePath;

    public static void Start(string sessionTag)
    {
        try { Directory.CreateDirectory(Dir); } catch { }
        lock (Sync)
        {
            if (_writer is null)
            {
                _writer = new BufferedLogWriter(Sink.Append);
                AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
            }
        }
        _started = true;
        Info($"--- session start [{sessionTag}] pid={Environment.ProcessId} cwd={Environment.CurrentDirectory}");
    }

    public static void Debug(string msg) { if (DebugEnabled) Write(Level.Debug, msg); }
    public static void Info(string msg)  => Write(Level.Info, msg);
    public static void Warn(string msg)  => Write(Level.Warn, msg);
    public static void Error(string msg, Exception? ex = null)
    {
        Write(Level.Error, ex is null ? msg : $"{msg} :: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace ?? "(no stack)"}");
    }

    public static bool Flush(int timeoutMs = 500) => _writer?.Flush(timeoutMs) ?? true;
    public static bool Shutdown(int timeoutMs = 750) => _writer?.CompleteAndWait(timeoutMs) ?? true;

    private static void Write(Level lv, string msg)
    {
        if (!_started) return;
        // Timestamp belongs to the originating event, not the delayed disk write.
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {lv,-5} {msg}\n";
        _writer?.Write(line, critical: lv is Level.Warn or Level.Error);
    }

}
