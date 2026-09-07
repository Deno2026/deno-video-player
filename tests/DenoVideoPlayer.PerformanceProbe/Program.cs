using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DenoVideoPlayer;
using DenoVideoPlayer.Models;
using DenoVideoPlayer.Services;
using DenoVideoPlayer.ViewModels;

internal static class Program
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static IntPtr desktop;
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length is not (3 or 4)) throw new ArgumentException("player-directory fixture-file result-json");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            File.WriteAllText(Path.GetFullPath(args[2]) + ".bootstrap-error.txt", e.ExceptionObject.ToString());
        var directory = Path.GetFullPath(args[0]);
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            var path = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
        };
        // This desktop is never switched to. No SendInput, cursor movement, user
        // window activation, profile loading, updater or product App is used.
        if (args.Length == 3) return LaunchIsolated(args);
        desktop = GetThreadDesktop(GetCurrentThreadId());
        if (DesktopName(desktop) == DesktopName(OpenInputDesktop(0, false, 1)))
            throw new InvalidOperationException("Refusing to benchmark on the user's input desktop.");
        return Run(directory, Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string directory, string fixture, string resultPath)
    {
        var result = new Dictionary<string, object?>
        {
            ["playerDirectory"] = directory,
            ["dllSha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(directory, "DenoVideoPlayer.dll")))),
            ["fixture"] = fixture,
            ["desktop"] = DesktopName(desktop),
            ["userInputDesktopUntouched"] = true,
            ["runtimeVersion"] = Environment.Version.ToString(),
            ["logicalProcessors"] = Environment.ProcessorCount,
            ["wpfRenderingTier"] = RenderCapability.Tier >> 16,
            ["limitations"] = "Isolated non-input desktop; actual WPF HWND + mpv, synthetic in-app actions. Excludes Velopack launcher, user settings, logs, updater, first-run download and physical input/display latency. File caches are not forcibly cleared."
        };
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            result["unhandledError"] = e.Exception.ToString();
            e.Handled = true;
            app.Shutdown(1);
        };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary {
            Source = new Uri("pack://application:,,,/DenoVideoPlayer;component/Themes/DesignTokens.xaml") });
        LocalizationService.Apply("ko");
        MainWindow? window = null;
        MainViewModel? vm = null;
        MpvProcessService? engine = null;
        var exitCode = 0;
        var lag = new List<double>();
        var lastTick = Clock.Elapsed.TotalMilliseconds;
        var uiTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(10) };
        uiTimer.Tick += (_, _) => { var now = Clock.Elapsed.TotalMilliseconds; lag.Add(Math.Max(0, now - lastTick - 10)); lastTick = now; };
        uiTimer.Start();
        try
        {
            var constructAt = Clock.Elapsed.TotalMilliseconds;
            window = (MainWindow)Activator.CreateInstance(typeof(MainWindow), Members, null,
                new object[] { new AppSettings { WindowMaximized = false, WindowLeft = 100, WindowTop = 60,
                    WindowWidth = 1280, WindowHeight = 760, Volume = 0, Muted = true, AutoPlayNext = false } }, null)!;
            result["windowConstructionMs"] = Clock.Elapsed.TotalMilliseconds - constructAt;
            window.Closing -= (CancelEventHandler)Delegate.CreateDelegate(typeof(CancelEventHandler), window,
                typeof(MainWindow).GetMethod("OnWindowClosing", Members)!);
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            vm = (MainViewModel)Field(window, "_vm")!;
            engine = (MpvProcessService)Field(window, "_mpvProc")!;
            var ipc = (MpvIpcClient)Field(vm, "_ipc")!;
            var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.ContentRendered += (_, _) => rendered.TrySetResult();
            var capturedWindow = window;
            var capturedVm = vm;
            var capturedEngine = engine;
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    await rendered.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    result["firstWpfRenderMs"] = Clock.Elapsed.TotalMilliseconds;
                    await Until(() => ipc.IsConnected && (int)Field(capturedWindow, "_backendOperationInFlight")! == 0, 20000);
                    result["backendReadyMs"] = Clock.Elapsed.TotalMilliseconds;
                    result["startupUiLagMaxMs"] = lag.Count == 0 ? 0 : lag.Max();
                    result["mpvPid"] = capturedEngine.Process?.Id;

                    await Task.Delay(400);
                    var ticks = 0;
                    var pointer = (DispatcherTimer)Field(capturedWindow, "_pointerPoll")!;
                    pointer.Tick += (_, _) => ticks++;
                    var idleStart = Snapshot(capturedEngine);
                    await Task.Delay(2000);
                    result["backgroundIdle"] = Delta(idleStart, Snapshot(capturedEngine), 2);
                    result["backgroundPointerTicks2s"] = ticks;

                    var playback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnRestart() => playback.TrySetResult();
                    ipc.PlaybackRestart += OnRestart;
                    lag.Clear();
                    lastTick = Clock.Elapsed.TotalMilliseconds;
                    var openAt = Stopwatch.StartNew();
                    capturedVm.OpenPath(fixture);
                    result["openCallMs"] = openAt.Elapsed.TotalMilliseconds;
                    await playback.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    result["openToPlaybackRestartMs"] = openAt.Elapsed.TotalMilliseconds;
                    ipc.PlaybackRestart -= OnRestart;
                    var seed = capturedVm.CurrentMedia;
                    var expectedCount = Directory.EnumerateFiles(Path.GetDirectoryName(fixture)!, "*.mp4").Count();
                    await Until(() => capturedVm.Playlist.Count == expectedCount, 20000);
                    result["playlistCompleteMs"] = openAt.Elapsed.TotalMilliseconds;
                    result["playlistCount"] = capturedVm.Playlist.Count;
                    result["seedIdentityPreserved"] = ReferenceEquals(seed, capturedVm.CurrentMedia);
                    result["openUiLagMaxMs"] = lag.Count == 0 ? 0 : lag.Max();
                    result["hwdecCurrent"] = (await ipc.CommandAsync("get_property", "hwdec-current")).ToString();
                    var playStart = Snapshot(capturedEngine);
                    await Task.Delay(3000);
                    result["playing"] = Delta(playStart, Snapshot(capturedEngine), 3);
                    await ipc.SetPause(true);
                    var paused = await ipc.CommandAsync("get_property", "pause");
                    if (paused.ValueKind != JsonValueKind.True) throw new InvalidOperationException("Engine did not pause.");
                    result["enginePausedForInteractionTests"] = true;

                    var panel = new List<double>();
                    var full = new List<double>();
                    for (var i = 0; i < 8; i++)
                    {
                        var action = Stopwatch.StartNew();
                        Invoke(capturedWindow, "ShowPlaylistPanel", false);
                        await Dispatcher.Yield(DispatcherPriority.Render);
                        panel.Add(action.Elapsed.TotalMilliseconds);
                        await Task.Delay(160);
                        Invoke(capturedWindow, "DismissPlaylistPanel");
                        await Task.Delay(130);
                        action.Restart();
                        capturedVm.FullscreenCommand.Execute(null);
                        await Dispatcher.Yield(DispatcherPriority.Render);
                        full.Add(action.Elapsed.TotalMilliseconds);
                        capturedVm.FullscreenCommand.Execute(null);
                        await Task.Delay(40);
                    }
                    result["panelDispatchToRenderMs"] = panel;
                    result["fullscreenDispatchToRenderMs"] = full;
                    result["fullscreenRestored"] = !capturedVm.IsFullscreen && capturedWindow.WindowState == WindowState.Normal;
                    var root = (FrameworkElement)capturedWindow.FindName("Root");
                    var bitmap = new RenderTargetBitmap(1280, 760, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(root);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using (var output = File.Create(Path.ChangeExtension(resultPath, ".png"))) encoder.Save(output);

                    capturedWindow.WindowState = WindowState.Minimized;
                    await Task.Delay(200);
                    ticks = 0;
                    var minimizedStart = Snapshot(capturedEngine);
                    await Task.Delay(2000);
                    result["minimized"] = Delta(minimizedStart, Snapshot(capturedEngine), 2);
                    result["minimizedPointerTicks2s"] = ticks;
                    result["success"] = true;
                }
                catch (Exception error) { result["error"] = error.ToString(); exitCode = 1; }
                finally { _ = app.Dispatcher.BeginInvoke(new Action(() => app.Shutdown())); }
            }));
            window.Show();
            app.Run();
        }
        catch (Exception error) { result["error"] = error.ToString(); exitCode = 1; }
        finally
        {
            uiTimer.Stop();
            if (window is not null)
            {
                typeof(MainWindow).GetField("_closing", Members)!.SetValue(window, true);
                ((CancellationTokenSource)Field(window, "_runtimePrepareCts")!).Cancel();
                (Field(window, "_pointerPoll") as DispatcherTimer)?.Stop();
                Invoke(window, "UninstallMouseWheelHook");
            }
            vm?.Dispose();
            engine?.Dispose();
            result["productLoggerNotStarted"] = !(bool)typeof(AppLog).GetField("_started", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            File.WriteAllText(resultPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine(JsonSerializer.Serialize(result));
        }
        return exitCode;
    }

    private static async Task Until(Func<bool> condition, int timeoutMs)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Probe condition timed out.");
            await Task.Delay(10);
        }
    }

    private sealed record Usage(double AtMs, double AppCpuMs, double EngineCpuMs, long AppPrivate, long EnginePrivate, long AppWorkingSet, long EngineWorkingSet);
    private static Usage Snapshot(MpvProcessService engine)
    {
        using var app = Process.GetCurrentProcess();
        app.Refresh();
        var child = engine.Process!;
        child.Refresh();
        return new(Clock.Elapsed.TotalMilliseconds, app.TotalProcessorTime.TotalMilliseconds, child.TotalProcessorTime.TotalMilliseconds,
            app.PrivateMemorySize64, child.PrivateMemorySize64, app.WorkingSet64, child.WorkingSet64);
    }
    private static object Delta(Usage before, Usage after, double requestedSeconds)
    {
        var seconds = (after.AtMs - before.AtMs) / 1000;
        return new
        {
            measuredSeconds = seconds,
            requestedSeconds,
            appCpuMsPerSecond = (after.AppCpuMs - before.AppCpuMs) / seconds,
            engineCpuMsPerSecond = (after.EngineCpuMs - before.EngineCpuMs) / seconds,
            appPrivateMiB = after.AppPrivate / 1048576.0,
            enginePrivateMiB = after.EnginePrivate / 1048576.0,
            totalPrivateMiB = (after.AppPrivate + after.EnginePrivate) / 1048576.0,
            totalWorkingSetMiB = (after.AppWorkingSet + after.EngineWorkingSet) / 1048576.0
        };
    }
    private static object? Field(object target, string name) => target.GetType().GetField(name, Members)!.GetValue(target);
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, Members)!.Invoke(target, args);
    private static string DesktopName(IntPtr handle)
    {
        if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        var name = new StringBuilder(256);
        if (!GetUserObjectInformation(handle, 2, name, name.Capacity * 2, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return name.ToString();
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr security);
    private static int LaunchIsolated(string[] args)
    {
        var name = "DenoPerf-" + Environment.ProcessId;
        var isolated = CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, 0x01ff, IntPtr.Zero);
        if (isolated == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var host = Environment.ProcessPath!;
            var entry = Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? " \"" + Assembly.GetExecutingAssembly().Location + "\"" : "";
            var command = new StringBuilder('"' + host + '"' + entry + " " +
                string.Join(" ", args.Select(arg => '"' + Path.GetFullPath(arg) + '"')) + " --isolated");
            var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>(), desktop = "winsta0\\" + name };
            if (!CreateProcess(host, command, IntPtr.Zero, IntPtr.Zero, false, 0x08000000, IntPtr.Zero, Environment.CurrentDirectory, ref startup, out var process))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if (WaitForSingleObject(process.process, 60000) != 0)
                {
                    using var timedOut = Process.GetProcessById((int)process.processId);
                    timedOut.Kill(entireProcessTree: true);
                    throw new TimeoutException("Isolated probe exceeded 60 seconds.");
                }
                GetExitCodeProcess(process.process, out var exitCode);
                Console.WriteLine($"Isolated probe process {process.processId} exit {(int)exitCode}; result {Path.GetFullPath(args[2])}");
                return (int)exitCode;
            }
            finally { CloseHandle(process.thread); CloseHandle(process.process); }
        }
        finally { CloseDesktop(isolated); }
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct StartupInfo
    {
        public int cb; public string? reserved; public string? desktop; public string? title;
        public int x, y, xSize, ySize, xChars, yChars, fill, flags; public short show, reservedCount;
        public IntPtr reservedPointer, stdin, stdout, stderr;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInformation { public IntPtr process, thread; public uint processId, threadId; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processSecurity, IntPtr threadSecurity, bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInformation process);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint timeout);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(IntPtr handle, out uint code);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr handle);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int length, out int needed);
}
