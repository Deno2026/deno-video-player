using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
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

public sealed class PlaybackSeekTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void MpvLaunchArgumentsKeepExactSeeksAndKeepOpenNo()
    {
        var args = MpvProcessService.BuildArguments(@"\\.\pipe\unused", IntPtr.Zero);

        Assert.Contains("--hr-seek=yes", args);
        Assert.Contains("--keep-open=no", args);
    }

    [Fact]
    public Task AudioLoadsPrimeMp3SeeksWhileVideoLoadsDoNot() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);
        await OpenAndLoad(vm, mpv, files[2]);
        await OpenAndLoad(vm, mpv, files[1]);

        Assert.Equal(new double?[] { 0.0, 0.25, 0.0 }, mpv.DemuxerOffsetAtLoads);
    });

    [Fact]
    public Task AudioSeekFadesTheOldSoundOutBeforeSeekingAndFadesInAtTheTarget() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        await mpv.TimePosAsync(10);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        var before = mpv.Calls.Count;
        var drag = new SeekDragController(vm);

        drag.Press(30);
        drag.End(30);
        await Until(() => mpv.SeekCount >= 1);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        var calls = mpv.Calls.Skip(before).ToArray();
        Assert.Equal(new[] { "af-command", "af", "seek" }, calls.Select(call => call.Kind));
        Assert.Equal("30", calls[2].Detail);
        Assert.True(Stopwatch.GetElapsedTime(calls[0].At, calls[2].At) >= TimeSpan.FromMilliseconds(250));
        Assert.Equal(new[] { new SeekCall(30, "absolute") }, mpv.Seeks);
    });

    [Fact]
    public Task RapidAudioArrowSeeksBecomeOneFadedSeekToTheSummedTarget() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        await mpv.PropertyAsync("duration", 100);
        await mpv.TimePosAsync(10);
        await Until(() => vm.Duration == 100 && vm.TimePos == 10);
        var before = mpv.Calls.Count;

        vm.Seek5ForwardCommand.Execute(null);
        vm.Seek5ForwardCommand.Execute(null);
        vm.Seek5ForwardCommand.Execute(null);
        await Until(() => mpv.SeekCount >= 1);
        await Task.Delay(150, TestContext.Current.CancellationToken);

        Assert.Single(mpv.Seeks);
        Assert.InRange(mpv.Seeks[0].Value, 25, 25.5);
        Assert.Single(mpv.Calls.Skip(before), call => call.Kind == "af-command");
    });

    [Fact]
    public Task OldPositionUpdatesDoNotPullTheAudioTimeLabelBackWhileTheSeekIsDeferred() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        await mpv.PropertyAsync("duration", 100);
        await mpv.TimePosAsync(10);
        await Until(() => vm.Duration == 100 && vm.TimePos == 10);

        vm.Seek5ForwardCommand.Execute(null);
        Assert.InRange(vm.TimePos, 15, 15.5);
        await mpv.TimePosAsync(10.1);
        await Task.Delay(150, TestContext.Current.CancellationToken);

        Assert.InRange(vm.TimePos, 15, 15.5);
    });

    [Fact]
    public Task AudioSeekRequestedJustBeforeTheEndReopensTheFileThereInsteadOfStopping() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        await mpv.PropertyAsync("duration", 100);
        await mpv.TimePosAsync(99.9);
        await Until(() => vm.Duration == 100 && vm.TimePos == 99.9);

        vm.Seek5BackwardCommand.Execute(null);
        await mpv.EndOfFileAsync();
        await Until(() => mpv.Loads.Count == 2);
        await mpv.LoadedAsync(files[2]);
        await Until(() => mpv.SeekCount >= 1);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Single(mpv.Seeks);
        Assert.InRange(mpv.Seeks[0].Value, 94.9, 95.2);
        Assert.Equal(0, mpv.SeeksWhileIdle);
        Assert.False(vm.IsAtEnd);
    });

    [Fact]
    public Task BackwardKeyAfterAForwardJumpPastTheEndLandsBeforeTheEnd() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        await mpv.PropertyAsync("duration", 100);
        await mpv.TimePosAsync(98);
        await Until(() => vm.Duration == 100 && vm.TimePos == 98);

        vm.Seek30ForwardCommand.Execute(null);
        vm.Seek5BackwardCommand.Execute(null);
        await Until(() => mpv.SeekCount >= 1);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Single(mpv.Seeks);
        Assert.Equal(95, mpv.Seeks[0].Value);
    });

    [Fact]
    public Task RelativeAudioSeekRightAfterSwitchingFilesStartsFromTheNewFile() => WithPlayer(async (vm, mpv, files) =>
    {
        var second = Path.Combine(Path.GetDirectoryName(files[2])!, "d.mp3");
        File.WriteAllBytes(second, []);
        await OpenAndLoad(vm, mpv, files[2]);
        await mpv.TimePosAsync(60);
        await Until(() => vm.TimePos == 60);

        vm.OpenPath(second);
        await mpv.LoadedAsync(second);
        await Until(() => vm.State == PlayerState.Playing && vm.CurrentMedia!.FullPath == second);
        var before = mpv.Calls.Count;
        vm.Seek5ForwardCommand.Execute(null);
        await Until(() => mpv.SeekCount >= 1);

        Assert.InRange(mpv.Seeks[0].Value, 5, 5.2);
        var fadeOut = mpv.Calls.Skip(before).First(call => call.Kind == "af-command").Detail;
        var fadeAt = double.Parse(
            System.Text.RegularExpressions.Regex.Match(fadeOut, @"lt\(t,([0-9.]+)\)").Groups[1].Value,
            CultureInfo.InvariantCulture);
        Assert.InRange(fadeAt, 0, 1);
    });

    [Fact]
    public Task KeysDuringAnEndReloadStayInsideTheFile() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        await mpv.PropertyAsync("duration", 100);
        await Until(() => vm.Duration == 100);
        await mpv.EndOfFileAsync();
        await Until(() => vm.IsAtEnd);

        vm.Seek5BackwardCommand.Execute(null);
        vm.Seek30ForwardCommand.Execute(null);
        vm.Seek5BackwardCommand.Execute(null);
        await Until(() => mpv.Loads.Count == 2);
        await mpv.LoadedAsync(files[2]);
        await Until(() => mpv.SeekCount >= 1);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { new SeekCall(95, "absolute") }, mpv.Seeks);
    });

    [Fact]
    public Task EndReloadRetargetedToTheStartReplacesTheEarlierFade() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        await mpv.PropertyAsync("duration", 100);
        await Until(() => vm.Duration == 100);
        await mpv.EndOfFileAsync();
        await Until(() => vm.IsAtEnd);
        var before = mpv.Calls.Count;
        var drag = new SeekDragController(vm);

        drag.Press(0.3);
        drag.End(0.3);
        vm.Seek5BackwardCommand.Execute(null);
        await Until(() => mpv.Loads.Count == 2);
        await mpv.LoadedAsync(files[2]);
        await Until(() => mpv.SeekCount >= 1);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        var filters = mpv.Calls.Skip(before).Where(call => call.Kind == "af").Select(call => call.Detail).ToArray();
        Assert.Equal(2, filters.Length);
        Assert.NotEqual(filters[0], filters[1]);
        Assert.Equal(new[] { new SeekCall(0, "absolute") }, mpv.Seeks);
    });

    [Fact]
    public Task TurningOnOneTrackRepeatWhilePlayingSwapsTheFilterThroughAFadedSeek() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        await mpv.TimePosAsync(10);
        await Until(() => vm.TimePos == 10);
        var drag = new SeekDragController(vm);
        drag.Press(0.3);
        drag.End(0.3);
        await Until(() => mpv.SeekCount >= 1);
        await mpv.TimePosAsync(0.35);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        var before = mpv.Calls.Count;

        vm.Repeat = RepeatMode.RepeatOne;
        await Until(() => mpv.SeekCount >= 2);
        await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "af-command", "af", "seek" }, mpv.Calls.Skip(before).Select(call => call.Kind));
    });

    [Fact]
    public Task FilterSwapRightBeforeTheLoopEndGoesToTheLoopStartInsteadOfPastTheEnd() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        await mpv.TimePosAsync(5);
        await Until(() => vm.TimePos == 5);
        var drag = new SeekDragController(vm);
        drag.Press(0.3);
        drag.End(0.3);
        await Until(() => mpv.SeekCount >= 1);
        await mpv.PropertyAsync("duration", 10);
        await mpv.TimePosAsync(9.9);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        vm.ToggleTrimModeCommand.Execute(null);
        await Until(() => mpv.SeekCount >= 2);
        await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.Equal(0, mpv.Seeks[1].Value);
    });

    [Fact]
    public Task FileEndAfterCancellingTrimDuringAFilterSwapEndsNormallyInsteadOfReplaying() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        await mpv.TimePosAsync(5);
        await Until(() => vm.TimePos == 5);
        var drag = new SeekDragController(vm);
        drag.Press(0.3);
        drag.End(0.3);
        await Until(() => mpv.SeekCount >= 1);
        await mpv.PropertyAsync("duration", 10);
        await mpv.TimePosAsync(9.8);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        vm.ToggleTrimModeCommand.Execute(null);
        vm.CancelTrimModeCommand.Execute(null);
        await mpv.EndOfFileAsync();
        await Until(() => vm.IsAtEnd);
        await Task.Delay(400, TestContext.Current.CancellationToken);

        Assert.Single(mpv.Loads);
        Assert.Single(mpv.Seeks);
        Assert.True(vm.IsAtEnd);
    });

    [Fact]
    public Task EnteringTrimModeAtTheStartDropsAFadeInThatEveryLoopWouldMute() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        var neutral = mpv.Calls.Last(call => call.Kind == "af").Detail;
        await mpv.EmitAsync("""{"event":"property-change","id":1,"name":"pause","data":true}""");
        await Until(() => vm.IsPaused);
        var drag = new SeekDragController(vm);
        drag.Press(0.3);
        drag.End(0.3);
        await Until(() => mpv.SeekCount >= 1);
        Assert.NotEqual(neutral, mpv.Calls.Last(call => call.Kind == "af").Detail);

        vm.Duration = 10;
        vm.ToggleTrimModeCommand.Execute(null);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Equal(neutral, mpv.Calls.Last(call => call.Kind == "af").Detail);
    });

    [Fact]
    public Task AudioReopenedAtTheEndFadesInAtTheLatestTargetEvenIfItChangedWhileLoading() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        await mpv.PropertyAsync("duration", 100);
        await Until(() => vm.Duration == 100);
        await mpv.EndOfFileAsync();
        await Until(() => vm.IsAtEnd);
        var before = mpv.Calls.Count;

        vm.Seek5BackwardCommand.Execute(null);
        vm.Seek5BackwardCommand.Execute(null);
        await Until(() => mpv.Loads.Count == 2);
        await mpv.LoadedAsync(files[2]);
        await Until(() => mpv.SeekCount >= 1);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        var calls = mpv.Calls.Skip(before).ToArray();
        var filters = calls.Where(call => call.Kind == "af").Select(call => call.Detail).ToArray();
        Assert.Equal(2, filters.Length);
        Assert.NotEqual(filters[0], filters[1]);
        Assert.Equal(new[] { "af", "seek" }, calls[^2..].Select(call => call.Kind));
        Assert.Equal(new[] { new SeekCall(90, "absolute") }, mpv.Seeks);
    });

    [Fact]
    public Task SeekNearTheStartFadesInUnlessOneTrackRepeatWouldReplayItsStart() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        var neutral = mpv.Calls.Last(call => call.Kind == "af").Detail;
        await mpv.EmitAsync("""{"event":"property-change","id":1,"name":"pause","data":true}""");
        await Until(() => vm.IsPaused);
        var drag = new SeekDragController(vm);

        drag.Press(0.3);
        drag.End(0.3);
        await Until(() => mpv.SeekCount >= 1);
        var nearStart = mpv.Calls.Last(call => call.Kind == "af").Detail;
        vm.Repeat = RepeatMode.RepeatOne;
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.NotEqual(neutral, nearStart);
        Assert.Equal(neutral, mpv.Calls.Last(call => call.Kind == "af").Detail);
    });

    [Fact]
    public Task PausedAudioSeekGoesStraightToTheTarget() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        await mpv.EmitAsync("""{"event":"property-change","id":1,"name":"pause","data":true}""");
        await Until(() => vm.IsPaused);
        var before = mpv.Calls.Count;
        var requested = Stopwatch.GetTimestamp();
        var drag = new SeekDragController(vm);

        drag.Press(40);
        drag.End(40);
        await Until(() => mpv.SeekCount >= 1);

        Assert.True(Stopwatch.GetElapsedTime(requested) < TimeSpan.FromMilliseconds(150));
        Assert.Equal(new[] { "af", "seek" }, mpv.Calls.Skip(before).Select(call => call.Kind));
    });

    [Fact]
    public Task VideoSeeksStayImmediateWithoutAnAudioFilter() => WithPlayer(async (vm, mpv, files) =>
    {
        var before = mpv.Calls.Count;
        await OpenAndLoad(vm, mpv, files[0]);
        Assert.Contains(mpv.Calls.Skip(before), call => call.Kind == "af" && call.Detail == "");
        var requested = Stopwatch.GetTimestamp();
        var drag = new SeekDragController(vm);

        drag.Press(30);
        drag.End(30);
        await Until(() => mpv.SeekCount >= 1);

        Assert.True(Stopwatch.GetElapsedTime(requested) < TimeSpan.FromMilliseconds(150));
        Assert.DoesNotContain(mpv.Calls.Skip(before), call => call.Kind == "af-command");
    });

    [Fact]
    public Task ForwardSeekDuringDeferredEofKeepsTheAutoAdvance() => WithPlayer(async (vm, mpv, files) =>
    {
        vm.OpenPath(files[0]);
        Set(vm, "_activeMpvPath", files[0]);
        vm.Duration = 100;
        mpv.MarkIdle();
        Invoke(vm, "OnEndFile", "eof");
        Assert.True(vm.IsAtEnd);

        vm.Seek5ForwardCommand.Execute(null);

        await Until(() => Get(vm, "_pendingPlaylistMedia") is null && mpv.Loads.Count == 2);
        Assert.Equal(files[1], mpv.Loads.Last());
        Assert.Equal(0, mpv.SeeksWhileIdle);
    });

    [Fact]
    public Task TrimInHandleScrubOnAudioStillPreviewsTheSound() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        vm.Duration = 10;
        vm.ToggleTrimModeCommand.Execute(null);

        vm.BeginSeek();
        vm.TrimInSec = 2;
        vm.LiveSeek(2, previewAudio: true);

        await Until(() => mpv.SeekCount >= 1);
        Assert.Equal(new[] { new SeekCall(2, "absolute") }, mpv.Seeks);
    });

    [Fact]
    public Task ClickOnVideoSeekBarSendsExactlyOneSeek() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);
        var drag = new SeekDragController(vm);

        drag.Press(30);
        drag.End(30);
        drag.End(30); // ReleaseMouseCapture re-enters through LostMouseCapture

        await Until(() => mpv.SeekCount >= 1);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { new SeekCall(30, "absolute") }, mpv.Seeks);
    });

    [Fact]
    public Task RepeatedEndSeekAtTheSamePositionSendsNoSecondSeek() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);

        vm.BeginSeek();
        vm.LiveSeek(30);
        vm.EndSeek(30);
        vm.EndSeek(30);

        await Until(() => mpv.SeekCount >= 1);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { new SeekCall(30, "absolute") }, mpv.Seeks);
    });

    [Fact]
    public Task AudioSeekBarDragSeeksOnlyOnRelease() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        var now = DateTime.UtcNow;
        var drag = new SeekDragController(vm, () => now);

        drag.Press(10);
        now = now.AddMilliseconds(100);
        drag.Move(20, leftButtonDown: true);
        now = now.AddMilliseconds(100);
        drag.Move(30, leftButtonDown: true);

        Assert.Equal(30.0, vm.TimePos);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Empty(mpv.Seeks);

        drag.End(30);
        await Until(() => mpv.SeekCount >= 1);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { new SeekCall(30, "absolute") }, mpv.Seeks);
    });

    [Fact]
    public Task VideoDragKeepsThrottledPreviewAndDoesNotRepeatTheFinalSeek() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);
        var now = DateTime.UtcNow;
        var drag = new SeekDragController(vm, () => now);

        drag.Press(10);
        now = now.AddMilliseconds(10);
        drag.Move(11, leftButtonDown: true);
        now = now.AddMilliseconds(90);
        drag.Move(20, leftButtonDown: true);
        drag.End(20);

        drag.Press(40);
        now = now.AddMilliseconds(10);
        drag.Move(41, leftButtonDown: true);
        drag.End(41);

        await Until(() => mpv.SeekCount >= 4);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { 10.0, 20.0, 40.0, 41.0 }, mpv.Seeks.Select(seek => seek.Value));
    });

    [Fact]
    public Task MoveAfterTheButtonWasReleasedEndsTheDragAndTimeUpdatesResume() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);
        var now = DateTime.UtcNow;
        var drag = new SeekDragController(vm, () => now);
        drag.Press(10);
        now = now.AddMilliseconds(200);

        Assert.False(drag.Move(40, leftButtonDown: false));
        Assert.False(drag.IsDragging);
        now = now.AddMilliseconds(200);
        Assert.False(drag.Move(50, leftButtonDown: true));

        await Until(() => !vm.Seeking);
        await mpv.TimePosAsync(77);
        await Until(() => vm.TimePos == 77);
        Assert.Equal(new[] { 10.0, 40.0 }, mpv.Seeks.Select(seek => seek.Value));
    });

    [Fact]
    public void WheelDeltasBelowOneNotchAccumulateBeforeActing()
    {
        var wheel = new WheelNotchAccumulator();
        var notches = 0;
        for (var i = 0; i < 7; i++) notches += wheel.Add(15);

        Assert.Equal(0, notches);
        Assert.Equal(1, wheel.Add(15));
        Assert.Equal(0, wheel.Add(0));
    }

    [Fact]
    public void WheelDeltasMapToWholeSignedNotches()
    {
        var wheel = new WheelNotchAccumulator();

        Assert.Equal(2, wheel.Add(240));
        Assert.Equal(-1, wheel.Add(-120));
        Assert.Equal(0, wheel.Add(-60));
        Assert.Equal(-1, wheel.Add(-60));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public Task EndOfMediaWithNothingNextShowsEndedStateAndSpaceReplays(int fileIndex, bool autoPlayNext)
        => WithPlayer(async (vm, mpv, files) =>
        {
            vm.Settings.AutoPlayNext = autoPlayNext;
            await OpenAndLoad(vm, mpv, files[fileIndex]);

            await mpv.EndOfFileAsync();
            await Until(() => vm.IsAtEnd);
            Assert.True(vm.IsPaused);
            Assert.Equal(PlayerState.Paused, vm.State);

            vm.PlayPauseCommand.Execute(null);
            await Until(() => mpv.Loads.Count == 2);
            Assert.Equal(files[fileIndex], mpv.Loads.Last());
            await mpv.LoadedAsync(files[fileIndex]);
            await Until(() => vm.State == PlayerState.Playing);
            Assert.False(vm.IsAtEnd);
            Assert.False(vm.IsPaused);
            Assert.Empty(mpv.Seeks);
            Assert.Equal(0, mpv.SeeksWhileIdle);
        });

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public Task SeekBarClickAfterEndReloadsTheFileAndSeeksOnce(int fileIndex) => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[fileIndex]);
        await mpv.EndOfFileAsync();
        await Until(() => vm.IsAtEnd);
        var drag = new SeekDragController(vm);

        drag.Press(30);
        drag.End(30);
        await Until(() => mpv.Loads.Count == 2);
        await mpv.LoadedAsync(files[fileIndex]);

        await Until(() => mpv.SeekCount >= 1);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { new SeekCall(30, "absolute") }, mpv.Seeks);
        Assert.Equal(0, mpv.SeeksWhileIdle);
        Assert.Equal(files[fileIndex], mpv.Loads.Last());
    });

    [Fact]
    public Task ArrowKeysAfterEndSeekBackFromTheEndOnlyAndNeverOnAnEmptyPlayer() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[1]);
        await mpv.PropertyAsync("duration", 100);
        await Until(() => vm.Duration == 100);
        await mpv.EndOfFileAsync();
        await Until(() => vm.IsAtEnd);

        vm.Seek5ForwardCommand.Execute(null);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Single(mpv.Loads);

        vm.Seek5BackwardCommand.Execute(null);
        await Until(() => mpv.Loads.Count == 2);
        await mpv.LoadedAsync(files[1]);
        await Until(() => mpv.SeekCount >= 1);
        Assert.Equal(new[] { new SeekCall(95, "absolute") }, mpv.Seeks);
        Assert.Equal(0, mpv.SeeksWhileIdle);
    });

    [Theory]
    [InlineData("Space")]
    [InlineData("ArrowLeft")]
    [InlineData("SeekBarClick")]
    public Task UserIntentDuringDeferredEofReplaysTheCurrentFileInsteadOfAdvancing(string action)
        => WithPlayer(async (vm, mpv, files) =>
        {
            vm.OpenPath(files[0]);
            Set(vm, "_activeMpvPath", files[0]);
            vm.Duration = 100;
            mpv.MarkIdle();
            Invoke(vm, "OnEndFile", "eof");
            Assert.True(vm.IsAtEnd);

            if (action == "Space") vm.PlayPauseCommand.Execute(null);
            else if (action == "ArrowLeft") vm.Seek5BackwardCommand.Execute(null);
            else
            {
                var drag = new SeekDragController(vm);
                drag.Press(30);
                drag.End(30);
            }

            await Until(() => Get(vm, "_pendingPlaylistMedia") is null && mpv.Loads.Count == 2);
            await mpv.LoadedAsync(files[0]);
            await Until(() => vm.State == PlayerState.Playing);
            Assert.Equal(files[0], vm.CurrentMedia!.FullPath);
            Assert.All(mpv.Loads, load => Assert.Equal(files[0], load));
            Assert.Equal(0, mpv.SeeksWhileIdle);
            if (action != "Space")
            {
                await Until(() => mpv.SeekCount >= 1);
                Assert.Equal(action == "ArrowLeft" ? 95.0 : 30.0, mpv.Seeks[0].Value);
            }
        });

    [Fact]
    public Task TrimPreviewReplayAtEndReloadsFromInPoint() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);
        vm.Duration = 10;
        vm.ToggleTrimModeCommand.Execute(null);
        vm.TrimInSec = 2;
        await Until(() => mpv.SeekCount == 1);

        await mpv.EndOfFileAsync();
        await Until(() => mpv.Loads.Count == 2);
        await mpv.LoadedAsync(files[0]);

        await Until(() => mpv.SeekCount == 2);
        Assert.Equal(new SeekCall(2, "absolute"), mpv.Seeks[1]);
        Assert.Equal(0, mpv.SeeksWhileIdle);
    });

    [Fact]
    public Task TrimLoopWrapDipBelowInDoesNotSendAnExtraSeek() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);
        vm.Duration = 10;
        vm.ToggleTrimModeCommand.Execute(null);
        vm.TrimInSec = 1.0;
        await Until(() => mpv.SeekCount == 1);

        foreach (var position in new[] { 0.64, 0.72, 0.80, 0.88, 0.94, 1.02 })
        {
            await mpv.TimePosAsync(position);
            await Task.Delay(40, TestContext.Current.CancellationToken);
        }
        await Until(() => vm.TimePos == 1.02);

        Assert.Single(mpv.Seeks);
    });

    [Fact]
    public Task TrimInHandleDragLeavesSeekingToTheDragThrottleAndFinalSeek() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);
        vm.Duration = 10;
        vm.ToggleTrimModeCommand.Execute(null);

        vm.BeginSeek();
        for (var step = 1; step <= 6; step++)
            vm.TrimInSec = step * 0.5;
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Empty(mpv.Seeks);

        vm.EndSeek(3.0);
        await Until(() => mpv.SeekCount >= 1);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { new SeekCall(3, "absolute") }, mpv.Seeks);
    });

    [Fact]
    public Task RelativeSeekOutOfTheTrimLoopReturnsToIn() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);
        vm.Duration = 10;
        vm.ToggleTrimModeCommand.Execute(null);
        vm.TrimInSec = 2;
        vm.TrimOutSec = 6;
        await Until(() => mpv.SeekCount == 1);
        vm.TimePos = 3;

        vm.SeekBy(-5);
        vm.SeekBy(1);

        await Until(() => mpv.SeekCount == 3);
        Assert.Equal(
            new[] { new SeekCall(2, "absolute"), new SeekCall(2, "absolute"), new SeekCall(1, "relative") },
            mpv.Seeks);
    });

    [Fact]
    public Task LastTimePosInAThrottleWindowIsStillShown() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);

        await mpv.TimePosAsync(10);
        await mpv.TimePosAsync(20);
        await mpv.TimePosAsync(30);

        await Until(() => vm.TimePos == 30);
    });

    [Fact]
    public Task EndSeekShowsTheCommittedPositionInsideTheSeekingWindow() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);

        vm.BeginSeek();
        vm.LiveSeek(5);
        vm.EndSeek(7.5);
        Assert.Equal(7.5, vm.TimePos);

        await mpv.TimePosAsync(5.2);
        await Until(() => !vm.Seeking);
        Assert.Equal(7.5, vm.TimePos);
    });

    [Fact]
    public Task LateFileLoadedOfThePreviousFileDoesNotMarkTheNewFilePlaying() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);

        vm.NextCommand.Execute(null);
        Assert.Equal(files[1], vm.CurrentMedia!.FullPath);
        Assert.Equal(PlayerState.Loading, vm.State);

        await mpv.EmitAsync("""{"event":"file-loaded"}""");
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(PlayerState.Loading, vm.State);

        await mpv.LoadedAsync(files[1]);
        await Until(() => vm.State == PlayerState.Playing);
    });

    private static async Task OpenAndLoad(MainViewModel vm, FakeMpv mpv, string path)
    {
        vm.OpenPath(path);
        await mpv.LoadedAsync(path);
        await Until(() => vm.State == PlayerState.Playing);
        await Until(() => Get(vm, "_pendingPlaylistMedia") is null);
    }

    private static Task WithPlayer(Func<MainViewModel, FakeMpv, string[], Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            _ = dispatcher.BeginInvoke(new Action(async () =>
            {
                var folder = Path.Combine(Path.GetTempPath(), "DenoPlaybackSeekTests-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                try
                {
                    var files = new[]
                    {
                        Path.Combine(folder, "a.mp4"),
                        Path.Combine(folder, "b.mp4"),
                        Path.Combine(folder, "c.mp3"),
                    };
                    foreach (var file in files) File.WriteAllBytes(file, []);
                    using var engine = new MpvProcessService();
                    using var mpv = new FakeMpv(engine.PipeName);
                    using var vm = new MainViewModel(engine, new AppSettings { RecentFiles = [], WindowMaximized = false });
                    Assert.True(await vm.ConnectIpcAsync());
                    await action(vm, mpv, files);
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
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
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

    private sealed record SeekCall(double Value, string Mode);
    private sealed record MpvCall(long At, string Kind, string Detail);

    private sealed class FakeMpv : IDisposable
    {
        private readonly NamedPipeServerStream pipe;
        private readonly CancellationTokenSource stop = new();
        private readonly SemaphoreSlim writeLock = new(1, 1);
        private readonly TaskCompletionSource<StreamWriter> writer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<SeekCall> seeks = new();
        private int seeksWhileIdle;
        private volatile bool idle;
        private double? demuxerOffset;

        public ConcurrentQueue<string> Loads { get; } = new();
        public ConcurrentQueue<MpvCall> Calls { get; } = new();
        public ConcurrentQueue<double?> DemuxerOffsets { get; } = new();
        public double?[] DemuxerOffsetAtLoads => DemuxerOffsets.ToArray();
        public SeekCall[] Seeks => seeks.ToArray();
        public int SeekCount => seeks.Count;
        public int SeeksWhileIdle => Volatile.Read(ref seeksWhileIdle);

        public FakeMpv(string name)
        {
            pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            _ = Task.Run(async () =>
            {
                try
                {
                    await pipe.WaitForConnectionAsync(stop.Token);
                    using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
                    using var output = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                    writer.TrySetResult(output);
                    while (await reader.ReadLineAsync(stop.Token) is { } line)
                    {
                        using var json = JsonDocument.Parse(line);
                        var command = json.RootElement.GetProperty("command");
                        switch (command[0].GetString())
                        {
                            case "loadfile":
                                idle = false;
                                Loads.Enqueue(command[1].GetString()!);
                                DemuxerOffsets.Enqueue(demuxerOffset);
                                break;
                            case "set_property" when command[1].GetString() == "hr-seek-demuxer-offset":
                                demuxerOffset = command[2].GetDouble();
                                break;
                            case "set_property" when command[1].GetString() == "af":
                                Calls.Enqueue(new MpvCall(Stopwatch.GetTimestamp(), "af", command[2].GetString()!));
                                break;
                            case "af-command":
                                Calls.Enqueue(new MpvCall(Stopwatch.GetTimestamp(), "af-command", command[3].GetString()!));
                                break;
                            case "seek":
                                if (idle) Interlocked.Increment(ref seeksWhileIdle);
                                Calls.Enqueue(new MpvCall(Stopwatch.GetTimestamp(), "seek",
                                    command[1].GetDouble().ToString(CultureInfo.InvariantCulture)));
                                seeks.Enqueue(new SeekCall(command[1].GetDouble(), command[2].GetString()!));
                                break;
                        }
                        if (json.RootElement.TryGetProperty("request_id", out var id))
                            await EmitAsync($"{{\"request_id\":{id.GetInt64()},\"error\":\"success\",\"data\":0}}");
                    }
                }
                catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
            });
        }

        public void MarkIdle() => idle = true;

        public async Task EmitAsync(string line)
        {
            var output = await writer.Task.WaitAsync(stop.Token);
            await writeLock.WaitAsync(stop.Token);
            try { await output.WriteLineAsync(line); }
            finally { writeLock.Release(); }
        }

        public Task PropertyAsync(string name, double value) => EmitAsync(
            $"{{\"event\":\"property-change\",\"id\":1,\"name\":\"{name}\",\"data\":{value.ToString(CultureInfo.InvariantCulture)}}}");

        public Task TimePosAsync(double seconds) => PropertyAsync("time-pos", seconds);

        public async Task LoadedAsync(string path)
        {
            idle = false;
            await EmitAsync(
                $"{{\"event\":\"property-change\",\"id\":1,\"name\":\"path\",\"data\":{JsonSerializer.Serialize(path)}}}");
            await EmitAsync("""{"event":"file-loaded"}""");
        }

        public Task EndOfFileAsync()
        {
            idle = true;
            return EmitAsync("""{"event":"end-file","reason":"eof"}""");
        }

        public void Dispose() { stop.Cancel(); pipe.Dispose(); }
    }
}
