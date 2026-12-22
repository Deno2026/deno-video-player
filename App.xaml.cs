using System.Windows;
using System.Windows.Threading;
using DenoVideoPlayer.Services;

namespace DenoVideoPlayer;

public partial class App : Application
{
    public static string[] StartupArgs { get; private set; } = Array.Empty<string>();
    private SingleInstance? _single;
    private MainWindow? _win;     // cross-thread 안전한 직접 캐시 — Application.MainWindow는 UI affinity 가질 수 있음
    private CancellationTokenSource? _updateCts;

    private void OnAppStartup(object sender, StartupEventArgs e)
    {
        StartupArgs = e.Args ?? Array.Empty<string>();
        AppLog.Start("startup");
        if (StartupArgs.Length > 0) AppLog.Info($"args: {string.Join(" | ", StartupArgs)}");

        // ─ Single instance ─ 이미 떠 있으면 첫 인스턴스에 인자 보내고 종료
        _single = new SingleInstance();
        if (!_single.TryClaim(StartupArgs))
        {
            if (_single.FileNotDelivered)
            {
                AppLog.Warn("another instance owns the mutex but the file could not be handed off");
                LocalizationService.Apply(new SettingsService().Load().Language);
                MessageBox.Show(LocalizationService.T("SecondLaunchNotDelivered"), "Deno Video Player",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                AppLog.Info("another instance owns the mutex — exiting");
            }
            Shutdown(0);
            return;
        }
        AppLog.Info("single-instance owner");

        // 소유권을 얻은 뒤에 읽어야 닫히는 이전 인스턴스가 저장한 설정을 받는다.
        var startupSettings = new SettingsService().Load();
        LocalizationService.Apply(startupSettings.Language);

        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
        {
            var msg = ex.ExceptionObject?.ToString() ?? "unknown";
            AppLog.Error("UnhandledException", ex.ExceptionObject as Exception);
            AppLog.Flush();
            MessageBox.Show(LocalizationService.F("UnexpectedError", msg), "Deno Video Player",
                MessageBoxButton.OK, MessageBoxImage.Error);
        };
        DispatcherUnhandledException += (_, args) =>
        {
            AppLog.Error("DispatcherUnhandledException", args.Exception);
            AppLog.Flush();
            MessageBox.Show(LocalizationService.F("UiError", args.Exception.Message), "Deno Video Player",
                MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        // 시작 설정은 언어 적용과 MainViewModel이 함께 사용한다. 같은 JSON을 첫 화면 전에
        // 두 번 동기 읽지 않도록 한 번 읽은 인스턴스를 그대로 넘긴다.
        try
        {
            _win = new MainWindow(startupSettings);
            MainWindow = _win;
            _win.Show();
        }
        catch (Exception ex)
        {
            // 창 없이 살아남은 프로세스는 single-instance 소유권을 쥔 채 이후 모든 실행을 삼킨다.
            AppLog.Error("MainWindow startup failed", ex);
            AppLog.Flush();
            _win = null;
            MessageBox.Show(LocalizationService.F("UiError", ex.Message), "Deno Video Player",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        // 닫기가 시작되면 새 인자를 받지 않고, 소유권은 설정 저장 직후 mpv 정리(최대 1.5초) 전에 놓는다.
        // 그 사이 들어온 실행은 소유권을 기다렸다가 저장된 설정을 읽고, 죽어가는 창에 인자를 맡겨 잃어버리지 않는다.
        _win.CloseStarted += () => _single?.StopAccepting();
        _win.CloseStatePersisted += () => _single?.BeginShutdown();

        var viewModel = _win.DataContext as ViewModels.MainViewModel;
        if (viewModel is not null)
        {
            // 업데이트 적용은 창을 정상적으로 닫는 경로(설정 저장, mpv 정리)를 거쳐 끝낸다.
            viewModel.CloseForUpdateRequested += () =>
            {
                AppLog.Info("update scheduled: closing window normally");
                _win?.Close();
            };
        }

        _updateCts = new CancellationTokenSource();
        StartUpdateLoop(viewModel, _updateCts.Token);

        _single.ArgsReceived += args =>
        {
            try
            {
                AppLog.Info($"second-instance args received: {string.Join(" | ", args)}");
                AppLog.Info($"  route: _win is {(_win is null ? "NULL" : "ok")}");
                _win?.ReceiveExternalArgs(args);
            }
            catch (Exception ex)
            {
                AppLog.Error("ArgsReceived handler crashed", ex);
            }
        };
    }

    private void OnAppExit(object sender, ExitEventArgs e)
    {
        AppLog.Info("--- session end");
        try { _updateCts?.Cancel(); } catch { }
        _updateCts?.Dispose();
        _updateCts = null;
        _single?.Dispose();
        _single = null;
        AppLog.Shutdown();
    }

    private static void StartUpdateLoop(ViewModels.MainViewModel? vm, CancellationToken ct)
    {
        if (vm is null) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await UpdateCheckLoop.RunAsync(
                    UpdateCheckState.Default,
                    // 확인 전에는 update package를 내려받지 않는다. 사용자가 prompt에서
                    // 동의한 뒤 ApplyAsync가 다운로드와 적용을 진행한다.
                    token => UpdaterService.CheckAndPrepareAsync(token, autoDownload: false),
                    result => vm.SetPendingUpdate(
                        result.NewVersion!,
                        result.Info,
                        result.ReadyToApply,
                        result.Portable),
                    TimeSpan.FromSeconds(3),
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // normal shutdown
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Updater loop stopped: {ex.Message}");
            }
        }, ct);
    }
}
