using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using DenoVideoPlayer.Models;
using DenoVideoPlayer.Services;
using DenoVideoPlayer.ViewModels;

namespace DenoVideoPlayer.Tests;

public sealed class PerformanceRegressionTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(false, true, 30)]
    [InlineData(false, false, 250)]
    [InlineData(true, true, 0)]
    [InlineData(true, false, 0)]
    public void PointerCadencePreservesForegroundAndStopsWhenMinimized(bool minimized, bool foreground, int expected)
        => Assert.Equal(expected, PointerPollingPolicy.IntervalMilliseconds(minimized, foreground));

    [Fact]
    public void CanceledFolderEnumerationNeverStarts()
    {
        var service = new PlaylistService();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => service.BuildFromFile("unused.mp4", PlaylistSortMode.NameAscending, canceled.Token));
    }

    [Fact]
    public async Task BufferedLoggingPreservesAllAcceptedLinesAcrossProducers()
    {
        var lines = new ConcurrentQueue<string>();
        var writer = new BufferedLogWriter(lines.Enqueue, 2048);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(producer => Task.Run(() =>
        {
            for (var i = 0; i < 100; i++) writer.Write($"{producer}:{i}");
        }, TestContext.Current.CancellationToken)));
        Assert.True(writer.Flush());
        Assert.True(writer.CompleteAndWait());
        Assert.Equal(0, writer.DroppedCount);
        Assert.Equal(400, lines.Distinct().Count());
        for (var producer = 0; producer < 4; producer++)
            Assert.Equal(Enumerable.Range(0, 100), lines.Where(line => line.StartsWith(producer + ":")).Select(line => int.Parse(line.Split(':')[1])));
    }

    [Fact]
    public async Task SaturatedRoutineQueueRemainsBoundedAndCriticalLogSurvives()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var lines = new ConcurrentQueue<string>();
        var writer = new BufferedLogWriter(line => { entered.Set(); release.Wait(3000); lines.Enqueue(line); }, 2);
        writer.Write("first");
        Assert.True(entered.Wait(2000, TestContext.Current.CancellationToken));
        for (var i = 0; i < 100; i++) writer.Write("routine:" + i);
        Assert.Equal(98, writer.DroppedCount);
        Assert.False(writer.CompleteAndWait(10));
        var critical = Task.Run(() => writer.Write("ERROR with stack", critical: true), TestContext.Current.CancellationToken);
        release.Set();
        await critical;
        Assert.True(writer.CompleteAndWait());
        Assert.Contains("ERROR with stack", lines);
        Assert.Contains(lines, line => line.Contains("skipped 98"));
    }

    [Fact]
    public void BrokenLogSinkDoesNotThrowOrPreventDrain()
    {
        var writer = new BufferedLogWriter(_ => throw new IOException("test sink unavailable"));
        writer.Write("info");
        writer.Write("error", critical: true);
        Assert.True(writer.CompleteAndWait());
    }

    [Fact]
    public async Task CanceledBackendStartDoesNotPublishAProcess()
    {
        using var engine = new MpvProcessService();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.StartAsync(IntPtr.Zero, canceled.Token));
        Assert.Null(engine.Process);
    }

    [Fact]
    public Task SelectedMediaStartsBeforeListAndKeepsIdentityAndPosition() => WithPlayer(async (vm, server, files) =>
    {
        vm.OpenPath(files[0]);
        var seed = vm.CurrentMedia;
        Assert.NotNull(seed);
        Assert.Single(vm.Playlist);
        vm.TimePos = 3.25;
        seed.HasError = true;
        await Until(() => vm.Playlist.Count == 2 && server.Loads.Count == 1);
        Assert.Same(seed, vm.CurrentMedia);
        Assert.Same(seed, vm.Playlist[0]);
        Assert.Equal(3.25, vm.TimePos);
        Assert.True(seed.HasError);
        Assert.Single(vm.Recents);
    });

    [Fact]
    public Task NewOpenCancelsOldListAndOnlyLatestListIsPublished() => WithPlayer(async (vm, server, files) =>
    {
        vm.OpenPath(files[0]);
        var previous = (CancellationTokenSource)Get(vm, "_playlistLoadCts")!;
        vm.OpenPath(files[1]);
        Assert.True(previous.IsCancellationRequested);
        var latest = vm.CurrentMedia;
        await Until(() => vm.Playlist.Count == 2 && server.Loads.Count == 2);
        Assert.Same(latest, vm.CurrentMedia);
        Assert.Equal(files[1], latest!.FullPath);
        Assert.Single(vm.Playlist, item => item.IsPlaying);
    });

    [Fact]
    public Task InvalidLatestOpenSupersedesPendingFolderOpen() => WithPlayer(async (vm, server, files) =>
    {
        Invoke(vm, "OpenFirstPlayableFolder", new[] { Path.GetDirectoryName(files[0])! }, null);
        var invalid = Path.ChangeExtension(files[0], ".txt");
        File.WriteAllText(invalid, "unsupported fixture");
        vm.OpenPath(invalid);
        await Task.Delay(120, TestContext.Current.CancellationToken);
        Assert.Equal(PlayerState.Failed, vm.State);
        Assert.Null(vm.CurrentMedia);
        Assert.Empty(server.Loads);
    });

    [Fact]
    public Task SortChangeDuringEnumerationDoesNotReloadSeed() => WithPlayer(async (vm, server, files) =>
    {
        File.SetCreationTimeUtc(files[0], DateTime.UtcNow.AddDays(-2));
        File.SetCreationTimeUtc(files[1], DateTime.UtcNow.AddDays(-1));
        vm.OpenPath(files[0]);
        var seed = vm.CurrentMedia;
        Set(vm, "_playlistSort", PlaylistSortMode.CreatedDescending);
        await Until(() => vm.Playlist.Count == 2 && server.Loads.Count == 1);
        Assert.Equal(files[1], vm.Playlist[0].FullPath);
        Assert.Same(seed, vm.CurrentMedia);
        Assert.True(vm.HasPrev);
    });

    [Theory]
    [InlineData(true, 0, false, true)]
    [InlineData(false, 0, false, false)]
    [InlineData(false, 1, false, true)]
    [InlineData(false, 0, true, true)]
    public Task DeferredEofUsesCompletedList(bool autoNext, int repeat, bool shuffle, bool advances)
        => WithPlayer(async (vm, server, files) =>
        {
            vm.Settings.AutoPlayNext = autoNext;
            vm.Repeat = (RepeatMode)repeat;
            vm.Shuffle = shuffle;
            vm.OpenPath(files[0]);
            Set(vm, "_activeMpvPath", files[0]);
            Invoke(vm, "OnEndFile", "eof");
            await Until(() => Get(vm, "_pendingPlaylistMedia") is null && server.Loads.Count >= (advances ? 2 : 1));
            Assert.Equal(advances ? files[1] : files[0], vm.CurrentMedia!.FullPath);
            Assert.Equal(advances ? 2 : 1, server.Loads.Count);
        });

    [Theory]
    [InlineData("BeginSeek")]
    [InlineData("LiveSeek")]
    [InlineData("EndSeek")]
    [InlineData("TogglePlayPause")]
    public Task UserPlaybackIntentCancelsDeferredEof(string action) => WithPlayer(async (vm, server, files) =>
    {
        vm.OpenPath(files[0]);
        Set(vm, "_activeMpvPath", files[0]);
        Invoke(vm, "OnEndFile", "eof");
        vm.IsAtEnd = true;
        if (action == "BeginSeek") vm.BeginSeek();
        else if (action == "LiveSeek") vm.LiveSeek(1);
        else if (action == "EndSeek") vm.EndSeek(1);
        else vm.PlayPauseCommand.Execute(null);
        await Until(() => Get(vm, "_pendingPlaylistMedia") is null && server.Loads.Count == 1);
        Assert.Equal(files[0], vm.CurrentMedia!.FullPath);
        Assert.Single(server.Loads);
    });

    [Fact]
    public Task RepeatOneReplaysImmediatelyWithoutAnotherLoadWhenListCompletes() => WithPlayer(async (vm, server, files) =>
    {
        vm.Repeat = RepeatMode.RepeatOne;
        vm.OpenPath(files[0]);
        var seed = vm.CurrentMedia;
        Set(vm, "_activeMpvPath", files[0]);
        Invoke(vm, "OnEndFile", "eof");
        await Until(() => Get(vm, "_pendingPlaylistMedia") is null && server.Loads.Count == 2);
        Assert.Same(seed, vm.CurrentMedia);
        Assert.Equal(2, server.Loads.Count);
    });

    private static Task WithPlayer(Func<MainViewModel, FakeBackend, string[], Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            _ = dispatcher.BeginInvoke(new Action(async () =>
            {
                var folder = Path.Combine(Path.GetTempPath(), "DenoPerformanceTests-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                try
                {
                    var files = new[] { Path.Combine(folder, "a.mp4"), Path.Combine(folder, "b.mp4") };
                    foreach (var file in files) File.WriteAllBytes(file, []);
                    using var engine = new MpvProcessService();
                    using var server = new FakeBackend(engine.PipeName);
                    using var vm = new MainViewModel(engine, new AppSettings { RecentFiles = [], WindowMaximized = false });
                    Assert.True(await vm.ConnectIpcAsync());
                    await action(vm, server, files);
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
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > 3000) throw new TimeoutException("Regression condition timed out.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }
    private static object? Get(object target, string name) => target.GetType().GetField(name, Private)!.GetValue(target);
    private static void Set(object target, string name, object value) => target.GetType().GetField(name, Private)!.SetValue(target, value);
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, Private)!.Invoke(target, args);

    private sealed class FakeBackend : IDisposable
    {
        private readonly NamedPipeServerStream pipe;
        private readonly CancellationTokenSource stop = new();
        public ConcurrentQueue<string> Loads { get; } = new();
        public FakeBackend(string name)
        {
            pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            _ = Task.Run(async () =>
            {
                try
                {
                    await pipe.WaitForConnectionAsync(stop.Token);
                    using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
                    using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                    while (await reader.ReadLineAsync(stop.Token) is { } line)
                    {
                        using var json = JsonDocument.Parse(line);
                        var command = json.RootElement.GetProperty("command");
                        if (command[0].GetString() == "loadfile") Loads.Enqueue(command[1].GetString()!);
                        if (json.RootElement.TryGetProperty("request_id", out var id))
                            await writer.WriteLineAsync($"{{\"request_id\":{id.GetInt64()},\"error\":\"success\",\"data\":0}}");
                    }
                }
                catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
            });
        }
        public void Dispose() { stop.Cancel(); pipe.Dispose(); }
    }
}
