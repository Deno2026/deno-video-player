using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using DenoVideoPlayer.Models;
using DenoVideoPlayer.Services;
using DenoVideoPlayer.ViewModels;

namespace DenoVideoPlayer.Tests;

/// <summary>
/// 실제 창을 만드는 테스트 모음. Application은 프로세스에 하나뿐이고 살아 있는 동안 모든 뷰모델이 그 dispatcher를
/// 쓰므로, 다른 테스트와 동시에 돌리지 않고 끝나면 내린다.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WindowTestCollection : ICollectionFixture<WindowHost>
{
    public const string Name = "Windows";
}

public sealed class WindowHost : IAsyncLifetime
{
    private static readonly Size PlayerSize = new(1280, 760);
    private Thread _thread = null!;
    private Application _app = null!;

    public async ValueTask InitializeAsync()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _thread = new Thread(() =>
        {
            try
            {
                _app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                _app.Resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(
                    new Uri("/DenoVideoPlayer;component/Themes/DesignTokens.xaml", UriKind.Relative)));
                LocalizationService.Apply(LocalizationService.Korean);
                _app.Startup += (_, _) => started.TrySetResult();
            }
            catch (Exception error)
            {
                started.TrySetException(error);
                return;
            }
            _app.Run();
        }) { IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        await started.Task;
    }

    /// <summary>창 스레드에서 테스트를 돌린다. 앱에서 오류 창이 됐을 예외는 테스트 실패가 된다.</summary>
    public async Task Run(Func<Task> test)
    {
        Exception? unhandled = null;
        void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            unhandled ??= e.Exception;
            e.Handled = true;
        }

        _app.DispatcherUnhandledException += OnUnhandled;
        try
        {
            await _app.Dispatcher.InvokeAsync(test).Task.Unwrap()
                .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        }
        finally { _app.DispatcherUnhandledException -= OnUnhandled; }
        Assert.Null(unhandled);
    }

    /// <summary>
    /// 띄우지 않고 배치만 한 플레이어 창을 준다. 띄우면 mpv가 시작되고 닫으면 설정이 저장되므로, 저장 위치부터 테스트 폴더로 돌린다.
    /// </summary>
    public Task RunPlayer(AppSettings settings, Func<MainWindow, MainViewModel, SettingsService, Task> test) => Run(async () =>
    {
        var folder = Path.Combine(Path.GetTempPath(), "DenoWindowTests-" + Guid.NewGuid().ToString("N"));
        var saved = new SettingsService(folder);
        settings.WindowMaximized = false;
        var window = new MainWindow(settings);
        var vm = (MainViewModel)window.DataContext;
        typeof(MainViewModel).GetField("_settingsSvc", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, saved);
        try
        {
            window.Root.Measure(PlayerSize);
            window.Root.Arrange(new Rect(PlayerSize));
            await Settle();
            window.Root.UpdateLayout();
            await test(window, vm, saved);
        }
        finally
        {
            window.Close();
            try { Directory.Delete(folder, recursive: true); } catch { }
        }
    });

    /// <summary>바인딩, 배치, 렌더 직전 작업까지 예약된 일이 모두 끝날 때를 기다린다.</summary>
    public static async Task Settle() => await Dispatcher.Yield(DispatcherPriority.ContextIdle);

    public static IEnumerable<T> Descendants<T>(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    public async ValueTask DisposeAsync()
    {
        var shutDown = await _app.Dispatcher.InvokeAsync(() =>
        {
            // 저장 위치를 돌리지 못한 플레이어 창이 남았으면 닫지 않는다. 닫으면 실제 사용자 설정을 덮어쓴다.
            if (_app.Windows.OfType<MainWindow>().Any()) return false;
            _app.Shutdown();
            return true;
        });
        if (shutDown) Assert.True(_thread.Join(TimeSpan.FromSeconds(10)));
    }
}
