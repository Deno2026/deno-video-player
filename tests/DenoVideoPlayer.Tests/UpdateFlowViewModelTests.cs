using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using DenoVideoPlayer.Models;
using DenoVideoPlayer.Services;
using DenoVideoPlayer.ViewModels;
using Velopack;

namespace DenoVideoPlayer.Tests;

public sealed class UpdateFlowViewModelTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public Task DismissedVersionIsNotPromptedAgainAfterRelaunchUntilTwentyFourHoursPass() => OnDispatcher(folder =>
    {
        var now = Start;
        var statePath = Path.Combine(folder, "update-state.json");
        var prompts = new List<string>();

        MainViewModel Launch()
        {
            var vm = new MainViewModel(new MpvProcessService(), new AppSettings { RecentFiles = [], WindowMaximized = false })
            {
                UpdateState = new UpdateCheckState(statePath, () => now)
            };
            vm.UpdatePromptRequested += request => prompts.Add(request.NewVersion);
            return vm;
        }

        using var first = Launch();
        first.SetPendingUpdate("0.9.0", null);
        Assert.Equal(new[] { "0.9.0" }, prompts);
        Assert.True(first.IsUpdateAvailable);
        first.DismissPendingUpdate();
        Assert.False(first.IsUpdateAvailable);

        now = Start.AddHours(3);
        using var relaunched = Launch();
        relaunched.SetPendingUpdate("0.9.0", null);
        Assert.Equal(new[] { "0.9.0" }, prompts);
        Assert.False(relaunched.IsUpdateAvailable);

        relaunched.SetPendingUpdate("0.9.1", null);
        Assert.Equal(new[] { "0.9.0", "0.9.1" }, prompts);

        now = Start.AddHours(25);
        using var nextDay = Launch();
        nextDay.SetPendingUpdate("0.9.0", null);
        Assert.Equal(new[] { "0.9.0", "0.9.1", "0.9.0" }, prompts);
        Assert.True(nextDay.IsUpdateAvailable);

        first.SetPendingUpdate("0.9.0", null);
        Assert.Equal(4, prompts.Count);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TheAnswerAppliesToTheVersionShownAndTheNewerOneIsStillOffered(bool accept) => OnDispatcher(async folder =>
    {
        var statePath = Path.Combine(folder, "update-state.json");
        using var vm = new MainViewModel(new MpvProcessService(), new AppSettings { RecentFiles = [], WindowMaximized = false })
        {
            UpdateState = new UpdateCheckState(statePath, () => Start)
        };
        var prompts = new List<UpdatePromptRequest>();
        vm.UpdatePromptRequested += prompts.Add;
        var shownInfo = new UpdateInfo(new VelopackAsset(), false, default!, []);
        var newerInfo = new UpdateInfo(new VelopackAsset(), false, default!, []);
        UpdateInfo? applied = null;
        vm.UpdateApplier = (info, _) =>
        {
            applied = info;
            return Task.FromResult(UpdateApplyResult.Failed);
        };

        vm.SetPendingUpdate("0.9.0", shownInfo);
        var shown = Assert.Single(prompts);
        vm.SetPendingUpdate("0.9.1", newerInfo); // 안내창이 떠 있는 동안이라 창은 이 안내를 띄우지 못한다.
        prompts.Clear();

        if (accept)
        {
            await vm.ApplyPendingUpdateAsync(shown);
            Assert.Same(shownInfo, applied);
        }
        else
        {
            vm.DismissPendingUpdate(shown);
        }

        await Until(() => prompts.Count == 1);
        Assert.Equal("0.9.1", prompts[0].NewVersion);
        Assert.True(vm.IsUpdateAvailable);
        var state = new UpdateCheckState(statePath, () => Start);
        Assert.False(state.IsDismissed("0.9.1"));
        Assert.Equal(!accept, state.IsDismissed("0.9.0"));

        await vm.ApplyPendingUpdateAsync(prompts[0]);
        Assert.Same(newerInfo, applied);
    });

    [Fact]
    public Task ScheduledUpdateRestartReopensTheCurrentFileAndClosesTheWindowNormally() => OnDispatcher(async folder =>
    {
        var file = Path.Combine(folder, "clip.mp4");
        File.WriteAllBytes(file, []);
        using var engine = new MpvProcessService();
        using var backend = new StubBackend(engine.PipeName);
        using var vm = new MainViewModel(engine, new AppSettings { RecentFiles = [], WindowMaximized = false })
        {
            UpdateState = new UpdateCheckState(Path.Combine(folder, "update-state.json"), () => Start)
        };
        Assert.True(await vm.ConnectIpcAsync());
        vm.OpenPath(file);
        Assert.NotNull(vm.CurrentMedia);

        string[]? restartArgs = null;
        var closeRequests = 0;
        vm.UpdateApplier = (_, restartArguments) =>
        {
            restartArgs = restartArguments();
            return Task.FromResult(UpdateApplyResult.RestartScheduled);
        };
        vm.CloseForUpdateRequested += () => closeRequests++;

        await vm.ApplyPendingUpdateAsync();
        await Until(() => closeRequests == 1);

        Assert.Equal(new[] { vm.CurrentMedia!.FullPath }, restartArgs);
    });

    [Fact]
    public Task RestartReopensTheFileOpenWhenTheUpdateIsReadyNotWhenItWasAccepted() => OnDispatcher(async folder =>
    {
        var accepted = Path.Combine(folder, "accepted.mp4");
        var openedDuringDownload = Path.Combine(folder, "during-download.mp4");
        File.WriteAllBytes(accepted, []);
        File.WriteAllBytes(openedDuringDownload, []);
        using var engine = new MpvProcessService();
        using var backend = new StubBackend(engine.PipeName);
        using var vm = new MainViewModel(engine, new AppSettings { RecentFiles = [], WindowMaximized = false })
        {
            UpdateState = new UpdateCheckState(Path.Combine(folder, "update-state.json"), () => Start)
        };
        Assert.True(await vm.ConnectIpcAsync());
        vm.OpenPath(accepted);

        string[]? restartArgs = null;
        var closeRequests = 0;
        vm.UpdateApplier = (_, restartArguments) =>
        {
            vm.OpenPath(openedDuringDownload);
            restartArgs = restartArguments();
            return Task.FromResult(UpdateApplyResult.RestartScheduled);
        };
        vm.CloseForUpdateRequested += () => closeRequests++;

        await vm.ApplyPendingUpdateAsync();
        await Until(() => closeRequests == 1);

        Assert.Equal(new[] { openedDuringDownload }, restartArgs);
    });

    [Fact]
    public Task UpdateWithoutAnOpenFileRestartsWithoutArguments() => OnDispatcher(async folder =>
    {
        using var vm = new MainViewModel(new MpvProcessService(), new AppSettings { RecentFiles = [], WindowMaximized = false })
        {
            UpdateState = new UpdateCheckState(Path.Combine(folder, "update-state.json"), () => Start)
        };
        var closeRequests = 0;
        string[]? restartArgs = [];
        vm.UpdateApplier = (_, restartArguments) =>
        {
            restartArgs = restartArguments();
            return Task.FromResult(UpdateApplyResult.RestartScheduled);
        };
        vm.CloseForUpdateRequested += () => closeRequests++;

        await vm.ApplyPendingUpdateAsync();
        await Until(() => closeRequests == 1);

        Assert.Null(restartArgs);
    });

    [Theory]
    [InlineData(UpdateApplyResult.Failed)]
    [InlineData(UpdateApplyResult.ReleasePageOpened)]
    public Task OnlyAScheduledRestartClosesTheWindow(UpdateApplyResult outcome) => OnDispatcher(async folder =>
    {
        using var vm = new MainViewModel(new MpvProcessService(), new AppSettings { RecentFiles = [], WindowMaximized = false })
        {
            UpdateState = new UpdateCheckState(Path.Combine(folder, "update-state.json"), () => Start)
        };
        var closeRequests = 0;
        var applyCalls = 0;
        var toasts = 0;
        vm.UpdateApplier = (_, _) =>
        {
            applyCalls++;
            return Task.FromResult(outcome);
        };
        vm.CloseForUpdateRequested += () => closeRequests++;
        vm.Toast += _ => toasts++;

        await vm.ApplyPendingUpdateAsync();
        await Until(() => outcome == UpdateApplyResult.Failed ? toasts == 1 : applyCalls == 1);
        await vm.ApplyPendingUpdateAsync();

        Assert.Equal(2, applyCalls);
        Assert.Equal(0, closeRequests);
        Assert.Equal(outcome == UpdateApplyResult.Failed ? 2 : 0, toasts);
    });

    private static Task OnDispatcher(Func<string, Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            _ = dispatcher.BeginInvoke(new Action(async () =>
            {
                var folder = Path.Combine(Path.GetTempPath(), "DenoUpdateFlow-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                try
                {
                    await action(folder);
                    completion.TrySetResult();
                }
                catch (Exception error) { completion.TrySetException(error); }
                finally
                {
                    try { Directory.Delete(folder, recursive: true); } catch { }
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
                }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private static async Task Until(Func<bool> condition)
    {
        var started = DateTime.UtcNow;
        while (!condition())
        {
            if (DateTime.UtcNow - started > TimeSpan.FromSeconds(3))
                throw new TimeoutException("Condition was not reached.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    private sealed class StubBackend : IDisposable
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly CancellationTokenSource _stop = new();

        public StubBackend(string name)
        {
            _pipe = new NamedPipeServerStream(
                name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            _ = Task.Run(async () =>
            {
                try
                {
                    await _pipe.WaitForConnectionAsync(_stop.Token);
                    using var reader = new StreamReader(_pipe, new UTF8Encoding(false), leaveOpen: true);
                    using var writer = new StreamWriter(_pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                    while (await reader.ReadLineAsync(_stop.Token) is { } line)
                    {
                        using var json = JsonDocument.Parse(line);
                        if (json.RootElement.TryGetProperty("request_id", out var id))
                            await writer.WriteLineAsync($"{{\"request_id\":{id.GetInt64()},\"error\":\"success\",\"data\":0}}");
                    }
                }
                catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
            });
        }

        public void Dispose()
        {
            _stop.Cancel();
            _pipe.Dispose();
        }
    }
}
