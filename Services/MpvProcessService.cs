using System.Diagnostics;
using System.IO;

namespace DenoVideoPlayer.Services;

/// <summary>
/// runtime/mpv/mpv.exe를 호스트 윈도우 영역에 embed.
/// 별도 프로세스 + named pipe IPC. 앱 종료 시 확실히 kill.
/// </summary>
public sealed class MpvProcessService : IDisposable
{
    private long _processGeneration;
    private readonly object _lifecycleSync = new();

    public string PipeName { get; }
    public Process? Process { get; private set; }
    public string MpvPath => ResolveMpvPath();
    public event Action? Crashed;

    public MpvProcessService()
    {
        PipeName = $"deno-video-player-{Environment.ProcessId}-{Guid.NewGuid():N}".Substring(0, 40);
    }

    /// <summary>mpv.exe 위치: 1) 사용자 고정 cache → 2) 현재 앱 폴더의 legacy runtime.</summary>
    private static string ResolveMpvPath()
    {
        if (File.Exists(RuntimePaths.MpvExe)) return RuntimePaths.MpvExe;

        var bundled = RuntimePaths.LegacyBundledMpvExe;
        return File.Exists(bundled) ? bundled : RuntimePaths.MpvExe;
    }

    // RuntimeExecutableValidator는 file metadata가 바뀌지 않은 동안 결과를 cache하므로
    // 매 접근마다 process를 띄우지 않으면서 실행 직전 신뢰 검증을 유지한다.
    public bool MpvAvailable => RuntimeExecutableValidator.IsUsable(MpvPath, "--version");

    public void Start(IntPtr videoHostHwnd)
        => StartCore(videoHostHwnd, CancellationToken.None, Volatile.Read(ref _processGeneration));

    public Task StartAsync(IntPtr videoHostHwnd, CancellationToken cancellationToken = default)
    {
        var generation = Volatile.Read(ref _processGeneration);
        return Task.Run(() => StartCore(videoHostHwnd, cancellationToken, generation), cancellationToken);
    }

    private void StartCore(IntPtr videoHostHwnd, CancellationToken cancellationToken, long expectedGeneration)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!MpvAvailable)
            throw new LocalizedDetailException(
                new LocalizedText("MpvExecutableMissing", MpvPath));

        lock (_lifecycleSync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Dispose/recovery may run while the version probe is in flight.
            // Never publish a late child after that owner has already shut down.
            if (expectedGeneration != _processGeneration)
                throw new OperationCanceledException("Playback startup was superseded.");
            if (Process is { HasExited: false }) return;
            StartValidated(videoHostHwnd);
        }
    }

    private void StartValidated(IntPtr videoHostHwnd)
    {

        var pipePath = $@"\\.\pipe\{PipeName}";
        var psi = new ProcessStartInfo
        {
            FileName = MpvPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            // mpv가 죽으면 stderr에 사유 찍힘 — 우리 log로 흡수해 진단
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(MpvPath) ?? AppContext.BaseDirectory,
        };

        foreach (var arg in BuildArguments(pipePath, videoHostHwnd))
            psi.ArgumentList.Add(arg);

        var generation = Interlocked.Increment(ref _processGeneration);
        var proc = Process.Start(psi)
            ?? throw new LocalizedDetailException(
                new LocalizedText("MpvProcessStartFailed"));
        var pid = proc.Id;

        // mpv가 stderr/stdout으로 토해내는 마지막 메시지는 crash 진단에 결정적
        proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) AppLog.Info("mpv> " + e.Data); };
        proc.ErrorDataReceived  += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) AppLog.Warn("mpv! " + e.Data); };
        try { proc.BeginOutputReadLine(); } catch { }
        try { proc.BeginErrorReadLine(); }  catch { }

        proc.Exited += (_, _) =>
        {
            int? exitCode = null;
            try { exitCode = proc.ExitCode; } catch { }
            if (generation != Volatile.Read(ref _processGeneration))
            {
                AppLog.Debug($"mpv stopped intentionally/stale (pid={pid}, exit={exitCode?.ToString() ?? "unknown"})");
                return;
            }

            AppLog.Warn($"mpv exited (pid={pid}, exit={exitCode?.ToString() ?? "unknown"})");
            Crashed?.Invoke();
        };
        Process = proc;
        proc.EnableRaisingEvents = true;
        AppLog.Info($"mpv started pid={pid} pipe={pipePath}");
    }

    public static IReadOnlyList<string> BuildArguments(string pipePath, IntPtr videoHostHwnd)
    {
        var args = new List<string>();
        void Arg(string s) => args.Add(s);
        Arg("--no-config");
        Arg("--idle=yes");
        Arg("--force-window=yes");
        Arg("--terminal=no");
        Arg("--osc=no");
        Arg("--no-osd-bar");
        Arg("--input-default-bindings=no");
        Arg("--input-builtin-bindings=no");
        Arg("--input-vo-keyboard=no");
        Arg("--input-cursor=yes");          // mouse-pos observe용 (자체 매핑은 no)
        Arg("--cursor-autohide=no");        // 커서 숨김은 우리 OSD 타이머가 관리
        Arg("--audio-display=no");          // 오디오 재생 시 cover art 안 띄움
        // ⚠ --keep-open=yes 는 우리 child Win32 window(--wid) 환경에서 EOF 시 mpv가
        //   silent crash (exit -1)함. idle=yes로 mpv는 파일 끝나도 살아 있고,
        //   end-file(reason=eof) 이벤트는 정상 emit되어 OnEndFile이 next 트리거.
        //   keep-open=no라 EOF 뒤 mpv는 파일을 내리고 idle로 돈다 — 다시 재생/seek하려면 파일을 다시 loadfile해야 한다.
        Arg("--keep-open=no");
        // 우리 child hwnd 위에 다른 owned window(재생목록/최근)가 슬라이드 인할 때
        // mpv가 visible region 변경을 surface 재생성으로 응답하면서 영상이 잠깐 흔들림.
        // d3d11 백엔드를 명시하고 video sync를 audio에 묶어두면 surface 재생성 빈도가
        // 줄어 GPU compositor에 의한 partial-occlusion redraw에 안정적으로 반응한다.
        Arg("--vo=gpu");
        Arg("--gpu-api=d3d11");
        Arg("--video-sync=audio");
        Arg("--hwdec=auto-safe");
        // mpv 내부 OSD/창 드래그 핸들러 무력화 (우리 WPF가 chrome 관리)
        Arg("--no-window-dragging");
        Arg("--image-display-duration=inf");
        Arg("--hr-seek=yes");
        // MP3 exact seek이 13~38ms의 엉뚱한 오디오로 시작하는 것을 막는다 (ao=pcm 캡처로 실측).
        Arg("--hr-seek-demuxer-offset=0.25");
        Arg("--cache=yes");
        Arg("--background=color");
        Arg("--background-color=#0B0E0C");
        Arg("--osd-font=Segoe UI");
        Arg($"--input-ipc-server={pipePath}");
        Arg($"--wid={videoHostHwnd.ToInt64()}");
        return args;
    }

    public void Dispose()
    {
        // Invalidate the captured generation before stopping the process so a
        // delayed Exited callback cannot be mistaken for an unexpected crash.
        Process? process;
        lock (_lifecycleSync)
        {
            Interlocked.Increment(ref _processGeneration);
            process = Process;
            Process = null;
        }
        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(1500);
            }
        }
        catch { /* 종료 단계의 예외는 무시 */ }
        process?.Dispose();
    }
}
