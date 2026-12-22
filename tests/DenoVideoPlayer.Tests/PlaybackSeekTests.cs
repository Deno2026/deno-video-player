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

[Collection("App language")]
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
    public Task PlayerAsksMpvToFadeAudioAcrossSeeks() => WithPlayer((vm, mpv, files) =>
    {
        Assert.Contains(("audio-seek-fade", "0.015"), mpv.SetProperties);
        Assert.True(vm.MpvSeekFadeSupported);
        return Task.CompletedTask;
    });

    [Fact]
    public Task MpvWithoutSeekFadeStillConnectsAndSeeks() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        var drag = new SeekDragController(vm);

        drag.Press(30);
        drag.End(30);
        await Until(() => mpv.SeekCount >= 1);

        Assert.Equal(PlayerState.Playing, vm.State);
        Assert.Equal(new[] { new SeekCall(30, "absolute") }, mpv.Seeks);
        Assert.False(vm.MpvSeekFadeSupported);
    }, mpv => mpv.RejectedProperties.Add("audio-seek-fade"));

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

    [Fact]
    public Task AudioStatusFollowsPauseAndTheEndOfTheTrack() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[2]);
        Assert.Equal("오디오 재생 중", vm.AudioStatus);
        var shown = vm.AudioStatus;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.AudioStatus)) shown = vm.AudioStatus; };

        await mpv.EmitAsync("""{"event":"property-change","id":1,"name":"pause","data":true}""");
        await Until(() => vm.IsPaused);
        Assert.Equal("일시정지됨", shown);

        await mpv.EmitAsync("""{"event":"property-change","id":1,"name":"pause","data":false}""");
        await Until(() => !vm.IsPaused);
        Assert.Equal("오디오 재생 중", shown);

        await mpv.EndOfFileAsync();
        await Until(() => vm.IsPaused);
        Assert.Equal("재생이 끝났습니다", shown);

        vm.PlayPauseCommand.Execute(null);
        await Until(() => mpv.Loads.Count == 2);
        await mpv.LoadedAsync(files[2]);
        await Until(() => vm.State == PlayerState.Playing);
        Assert.Equal("오디오 재생 중", shown);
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

    [Fact]
    public Task CancellingTheEditorStopsTheExportAndKeepsTheExistingFile() => WithPlayer(async (vm, mpv, files) =>
    {
        var folder = Path.GetDirectoryName(files[0])!;
        await OpenAndLoad(vm, mpv, files[0]);
        var export = await StartHeldExport(vm, folder);

        vm.ExitFullscreenCommand.Execute(null); // Esc

        await Until(() => export.Toasts.Contains("작업이 취소되었습니다."));
        Assert.Equal("existing", File.ReadAllText(export.Destination));
        Assert.Empty(Directory.GetFiles(folder, "*.partial.mp4"));
        Assert.DoesNotContain(export.Toasts, toast => toast.StartsWith("자르기 실패"));
    });

    [Theory]
    [InlineData("unchanged", null, null)]
    [InlineData("adjusted", 0.0, 6.0)]
    [InlineData("anotherFile", 1.0, 4.0)]
    public Task ExportRunsToTheEndAndClearsOnlyTheSelectionItExported(string meanwhile, double? keptIn, double? keptOut)
        => WithPlayer(async (vm, mpv, files) =>
        {
            await OpenAndLoad(vm, mpv, files[0]);
            var export = await StartHeldExport(vm, Path.GetDirectoryName(files[0])!);

            if (meanwhile == "adjusted") vm.TrimOutSec = 6;
            if (meanwhile == "anotherFile")
            {
                vm.OpenPath(files[1]);
                vm.CancelTrimModeCommand.Execute(null); // 새 파일에서 누른 Esc
                vm.TimePos = 1;
                vm.SetTrimInCommand.Execute(null);
                vm.TimePos = 4;
                vm.SetTrimOutCommand.Execute(null);
            }
            File.WriteAllText(export.Finish, "");

            await Until(() => export.Toasts.Contains("저장됨: kept.mp4"));
            Assert.StartsWith("exported", File.ReadAllText(export.Destination));
            Assert.Equal(keptIn, vm.TrimInSec);
            Assert.Equal(keptOut, vm.TrimOutSec);
        });

    [Fact]
    public Task TrimPointToastsShowTheTimeThatWasSet() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);
        vm.Duration = 10;
        vm.ToggleTrimModeCommand.Execute(null);
        var toasts = new List<string>();
        vm.Toast += toasts.Add;

        vm.TimePos = 2;
        vm.SetTrimInCommand.Execute(null);
        vm.TimePos = 5;
        vm.SetTrimOutCommand.Execute(null);

        Assert.Equal(new[] { "IN  00:02", "OUT 00:05" }, toasts);
    });

    [Fact]
    public Task FileSwitchingIsOffWhileTrimmingAndBackAfterwards() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);

        vm.ToggleTrimModeCommand.Execute(null);
        Assert.False(vm.NextCommand.CanExecute(null));
        vm.CancelTrimModeCommand.Execute(null);
        Assert.True(vm.NextCommand.CanExecute(null));

        vm.NextCommand.Execute(null);
        vm.ToggleTrimModeCommand.Execute(null);
        Assert.False(vm.PrevCommand.CanExecute(null));
        vm.ToggleTrimModeCommand.Execute(null);
        Assert.True(vm.PrevCommand.CanExecute(null));
    });

    [Fact]
    public Task DragAcrossAnAutomaticTrackChangeDoesNotSeekTheNewTrack() => WithPlayer(async (vm, mpv, files) =>
    {
        var next = Path.Combine(Path.GetDirectoryName(files[2])!, "d.mp3");
        File.WriteAllBytes(next, []);
        await OpenAndLoad(vm, mpv, files[2]);
        var now = DateTime.UtcNow;
        var drag = new SeekDragController(vm, () => now);
        drag.Press(10);

        await mpv.EndOfFileAsync();
        await Until(() => mpv.Loads.Count == 2);
        await mpv.LoadedAsync(next);
        await Until(() => vm.State == PlayerState.Playing);
        now = now.AddMilliseconds(200);
        drag.Move(30, leftButtonDown: true);
        drag.End(30);
        await mpv.TimePosAsync(3);

        await Until(() => vm.TimePos == 3);
        Assert.Empty(mpv.Seeks);
    });

    [Fact]
    public Task PausePressedWhileLoadingSurvivesTheLoad() => WithPlayer(async (vm, mpv, files) =>
    {
        vm.OpenPath(files[0]);
        vm.PlayPauseCommand.Execute(null);
        await mpv.EmitAsync("""{"event":"property-change","id":1,"name":"pause","data":true}""");
        await Until(() => vm.IsPaused);
        await mpv.LoadedAsync(files[0]);
        await Until(() => vm.State == PlayerState.Paused);

        // 뒤이어 보낸 명령이 도착했으면 로드 처리에서 보낸 것도 모두 도착했다.
        vm.Volume = 33;
        await Until(() => mpv.SetProperties.Contains(("volume", "33")));
        Assert.Equal("true", mpv.SetProperties.Last(property => property.Name == "pause").Value);

        await Until(() => vm.Playlist.Count == 2);
        vm.NextCommand.Execute(null);
        await mpv.LoadedAsync(files[1]);
        await Until(() => vm.State == PlayerState.Playing);
        await Until(() => mpv.SetProperties.Last(property => property.Name == "pause").Value == "false");
    });

    [Fact]
    public Task ArrowKeyRightAfterASeekBarClickShowsWhereMpvReallyIs() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);
        await mpv.EmitAsync("""{"event":"property-change","id":1,"name":"pause","data":true}""");
        await Until(() => vm.IsPaused);
        var drag = new SeekDragController(vm);

        drag.Press(30);
        drag.End(30);
        vm.Seek5ForwardCommand.Execute(null);
        await mpv.TimePosAsync(35); // 일시정지 중에는 이 한 번뿐이다.

        await Until(() => vm.TimePos == 35 && !vm.Seeking);
    });

    [Fact]
    public Task TrimPreviewResumesInsideTheRangeAfterAnEngineRestart() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);
        vm.Duration = 10;
        vm.ToggleTrimModeCommand.Execute(null);
        vm.TrimInSec = 2;
        vm.TrimOutSec = 6;
        await Until(() => mpv.SeekCount == 1);
        mpv.SetProperties.Clear();

        vm.CompleteEngineStart(vm.CurrentMedia); // 엔진을 다시 연결한 뒤 창이 하는 일
        await mpv.LoadedAsync(files[0]);

        await Until(() => mpv.SeekCount == 2);
        Assert.Equal(new SeekCall(2, "absolute"), mpv.Seeks[1]);
        Assert.Contains(("ab-loop-a", "2"), mpv.SetProperties);
        Assert.Contains(("ab-loop-b", "6"), mpv.SetProperties);
    });

    [Theory]
    [InlineData("next", "b.mp4")]
    [InlineData("autoAdvance", "x.mp4")]
    public Task OnlyTheUsersNewerChoiceReplacesASlowFolder(string meanwhile, string expected)
        => WithPlayer(async (vm, mpv, files) =>
        {
            await OpenAndLoad(vm, mpv, files[0]);
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(files[0])!, "slow")).FullName;
            File.WriteAllBytes(Path.Combine(folder, "x.mp4"), []);

            vm.TryOpenDroppedFiles([folder]);
            if (meanwhile == "next") vm.NextCommand.Execute(null);
            else Invoke(vm, "OnEndFile", "eof");

            await vm.FolderOpen;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(expected, vm.CurrentMedia!.FileName);
        });

    [Fact]
    public Task FileDroppedWhileTheEngineStartsOpensWithItsSubtitleWhenReady() => WithPlayer(async (vm, mpv, files) =>
    {
        var subtitle = Path.ChangeExtension(files[0], ".srt");
        File.WriteAllText(subtitle, "");
        vm.IsEngineStarting = true;
        vm.State = PlayerState.Loading; // 준비 화면

        vm.TryOpenDroppedFiles([files[0], subtitle]);
        Assert.True(vm.IsFirstRunPreparing);

        Assert.True(await vm.ConnectIpcAsync());
        vm.CompleteEngineStart();
        await Until(() => mpv.Subtitles.Contains(subtitle));
        Assert.Equal(new[] { files[0] }, mpv.Loads);
        await mpv.LoadedAsync(files[0]);
        await Until(() => vm.State == PlayerState.Playing);
    }, connect: false);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task OnlyTheNewestRequestOpensWhenTheEngineIsReady(bool externalLast) => WithPlayer(async (vm, mpv, files) =>
    {
        vm.IsEngineStarting = true;
        if (externalLast)
        {
            vm.TryOpenDroppedFiles([files[0]]);
            vm.QueueOpen(files[1]);
        }
        else
        {
            vm.QueueOpen(files[1]);
            vm.TryOpenDroppedFiles([files[0]]);
        }

        Assert.True(await vm.ConnectIpcAsync());
        vm.CompleteEngineStart();

        await Until(() => mpv.Loads.Count == 1);
        Assert.Equal(externalLast ? files[1] : files[0], mpv.Loads.Single());
    }, connect: false);

    [Fact]
    public Task EngineFailureIsStillReportedAndARetryOpensTheWaitingFile() => WithPlayer(async (vm, mpv, files) =>
    {
        vm.IsEngineStarting = true;
        vm.TryOpenDroppedFiles([files[0]]);
        vm.SetLocalizedFailure(PlayerFailureKind.Backend, "MpvIpcFailed");
        vm.IsEngineStarting = false; // 시작 실패
        Assert.Equal(PlayerState.Failed, vm.State);
        Assert.True(vm.CanRetryBackend);

        vm.IsEngineStarting = true;
        Assert.True(await vm.ConnectIpcAsync());
        vm.CompleteEngineStart();

        await Until(() => mpv.Loads.Count == 1);
        await mpv.LoadedAsync(files[0]);
        await Until(() => vm.State == PlayerState.Playing);
    }, connect: false);

    [Fact]
    public Task AnUnplayableWaitingRequestStillResumesTheCurrentFile() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);
        var toasts = new List<string>();
        vm.Toast += toasts.Add;
        vm.IsEngineStarting = true; // 엔진 재시작
        vm.OpenPath(Path.Combine(Path.GetDirectoryName(files[0])!, "missing.mp4"));
        vm.State = PlayerState.Loading;

        vm.CompleteEngineStart(vm.CurrentMedia);
        await mpv.LoadedAsync(files[0]);

        await Until(() => vm.State == PlayerState.Playing);
        Assert.StartsWith("파일을 찾을 수 없습니다: ", Assert.Single(toasts));
        Assert.Equal(new[] { files[0], files[0] }, mpv.Loads);
    });

    [Theory]
    [InlineData("missing.mp4", false, "파일을 찾을 수 없습니다: ")]
    [InlineData("notes.txt", true, "지원하지 않는 형식: .txt")]
    public Task AnUnplayableChoiceKeepsTheCurrentVideoOnScreenAndSaysWhy(string name, bool exists, string reason)
        => WithPlayer(async (vm, mpv, files) =>
        {
            await OpenAndLoad(vm, mpv, files[0]);
            var other = Path.Combine(Path.GetDirectoryName(files[0])!, name);
            if (exists) File.WriteAllText(other, "");
            var toasts = new List<string>();
            vm.Toast += toasts.Add;

            vm.OpenPath(other);

            Assert.Equal(PlayerState.Playing, vm.State);
            Assert.True(vm.IsVideoSurfaceVisible);
            Assert.Equal(files[0], vm.CurrentMedia!.FullPath);
            Assert.StartsWith(reason, Assert.Single(toasts));
        });

    [Fact]
    public Task AnUnplayableChoiceAfterTheEndShowsTheErrorScreen() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[1]);
        await mpv.EndOfFileAsync();
        await Until(() => vm.IsAtEnd);

        vm.OpenPath(Path.Combine(Path.GetDirectoryName(files[1])!, "missing.mp4"));

        Assert.Equal(PlayerState.Failed, vm.State);
        Assert.StartsWith("파일을 찾을 수 없습니다: ", vm.StatusMessage);
    });

    [Fact]
    public Task AFolderThatDisappearsWhileTheEngineStartsLeavesThePreparingScreen() => WithPlayer(async (vm, mpv, files) =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(files[0])!, "unplugged")).FullName;
        vm.IsEngineStarting = true;
        vm.State = PlayerState.Loading; // 준비 화면
        vm.TryOpenDroppedFiles([folder]);
        Directory.Delete(folder);

        Assert.True(await vm.ConnectIpcAsync());
        vm.CompleteEngineStart();

        Assert.Equal(PlayerState.NoFile, vm.State);
    }, connect: false);

    [Fact]
    public Task ATrackThatEndedWhileItsFolderIsStillReadShowsThatItEnded() => WithPlayer(async (vm, mpv, files) =>
    {
        var empty = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(files[2])!, "empty")).FullName;
        vm.OpenPath(files[2]);
        await Until(() => mpv.Loads.Count == 1 && Get(vm, "_pendingPlaylistMedia") is null);
        Set(vm, "_activeMpvPath", files[2]);
        // 목록 읽기가 아직 끝나지 않은 상태. 실제 읽기는 언제 끝날지 정해져 있지 않다.
        Set(vm, "_pendingPlaylistMedia", vm.CurrentMedia!);
        Set(vm, "_pendingPlaylistRevision", Get(vm, "_openRequestRevision")!);
        mpv.MarkIdle();
        Invoke(vm, "OnEndFile", "eof");
        Assert.False(vm.IsPaused);
        Assert.Equal("재생이 끝났습니다", vm.AudioStatus);
        Assert.True(vm.ShowsPlayIcon);

        vm.TryOpenDroppedFiles([empty]); // 기다리던 목록을 버리지만 새로 열 것은 없다
        await vm.FolderOpen;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        Assert.Equal("재생이 끝났습니다", vm.AudioStatus);
        Assert.True(vm.IsPaused);
        vm.Volume = 33; // 뒤이어 보낸 명령이 도착했으면 그 전에 보낸 것도 모두 도착했다.
        await Until(() => mpv.SetProperties.Contains(("volume", "33")));
        Assert.Single(mpv.Loads);
    });

    [Fact]
    public Task OnlyASlowLoadUncoversTheLoadingCard() => WithPlayer(async (vm, mpv, files) =>
    {
        var delays = new List<TaskCompletionSource>();
        vm.SlowLoadWait = (_, _) =>
        {
            delays.Add(new TaskCompletionSource());
            return delays[^1].Task;
        };
        var surface = false;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsVideoSurfaceVisible)) surface = vm.IsVideoSurfaceVisible;
        };

        vm.OpenPath(files[0]);
        var quick = delays[^1];
        await mpv.LoadedAsync(files[0]);
        await Until(() => vm.State == PlayerState.Playing);
        await Elapse(quick);
        Assert.True(surface);

        await Until(() => vm.Playlist.Count == 2);
        vm.NextCommand.Execute(null);
        var switchedAway = delays[^1];
        vm.PrevCommand.Execute(null);
        var slow = delays[^1];
        await Elapse(switchedAway);
        Assert.True(surface);

        await Elapse(slow);
        Assert.False(surface);
        vm.NextCommand.Execute(null); // 카드가 떠 있을 때 넘겨도 검은 화면이 다시 덮지 않는다.
        Assert.False(surface);

        await mpv.LoadedAsync(files[1]);
        await Until(() => vm.State == PlayerState.Playing);
        Assert.True(surface);
    });

    [Fact]
    public Task ARejectedScreenshotReportsMpvsReason() => WithPlayer(async (vm, mpv, files) =>
    {
        await OpenAndLoad(vm, mpv, files[0]);
        vm.Settings.ScreenshotFolder = Path.GetDirectoryName(files[0]);
        var toasts = new List<string>();
        vm.Toast += toasts.Add;

        vm.ScreenshotCommand.Execute(null);

        await Until(() => toasts.Count == 1);
        Assert.StartsWith("스크린샷 실패: ", toasts[0]);
        Assert.Contains("error running command", toasts[0]);
    }, mpv => mpv.RejectedCommands.Add("screenshot-to-file"));

    private sealed record HeldExport(string Destination, string Finish, List<string> Toasts);

    // 진짜 TrimService가 도는 내보내기. ffmpeg 자리의 스크립트는 출력 파일을 쓴 뒤 finish 파일이 생겨야 끝난다.
    private static async Task<HeldExport> StartHeldExport(MainViewModel vm, string folder)
    {
        var ffmpeg = Path.Combine(folder, "ffmpeg.cmd");
        File.WriteAllText(ffmpeg, string.Join("\r\n",
            "@echo off",
            "set \"here=%~dp0\"",
            ":args",
            "set \"target=%~1\"",
            "shift",
            "if not \"%~1\"==\"\" goto args",
            ">\"%target%\" echo exported",
            ":hold",
            "if exist \"%here%finish\" exit /b 0",
            "ping -n 2 127.0.0.1 >nul",
            "goto hold",
            ""));
        var destination = Path.Combine(folder, "kept.mp4");
        File.WriteAllText(destination, "existing");
        vm.FfmpegLocator = () => ffmpeg;
        vm.PickTrimOutput = _ => destination;
        var toasts = new List<string>();
        vm.Toast += toasts.Add;

        vm.Duration = 10;
        vm.ToggleTrimModeCommand.Execute(null);
        vm.ExecuteTrimCommand.Execute(null);
        await Until(() => Directory.GetFiles(folder, "*.partial.mp4").Length == 1);
        return new HeldExport(destination, Path.Combine(folder, "finish"), toasts);
    }

    private static async Task Elapse(TaskCompletionSource delay)
    {
        delay.SetResult();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    private static async Task OpenAndLoad(MainViewModel vm, FakeMpv mpv, string path)
    {
        vm.OpenPath(path);
        await mpv.LoadedAsync(path);
        await Until(() => vm.State == PlayerState.Playing);
        await Until(() => Get(vm, "_pendingPlaylistMedia") is null);
    }

    private static Task WithPlayer(
        Func<MainViewModel, FakeMpv, string[], Task> action,
        Action<FakeMpv>? configure = null,
        bool connect = true)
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
                    configure?.Invoke(mpv);
                    using var vm = new MainViewModel(engine, new AppSettings { RecentFiles = [], WindowMaximized = false });
                    if (connect) Assert.True(await vm.ConnectIpcAsync());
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
        private double position;

        public ConcurrentQueue<string> Loads { get; } = new();
        public ConcurrentQueue<string> Subtitles { get; } = new();
        public HashSet<string> RejectedCommands { get; } = new();
        public ConcurrentQueue<(string Name, string Value)> SetProperties { get; } = new();
        public HashSet<string> RejectedProperties { get; } = new();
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
                        var rejected = RejectedCommands.Contains(command[0].GetString()!);
                        if (command[0].GetString() == "set_property")
                        {
                            SetProperties.Enqueue((command[1].GetString()!, command[2].GetRawText()));
                            rejected = RejectedProperties.Contains(command[1].GetString()!);
                        }
                        var data = 0.0;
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
                            case "seek":
                                if (idle) Interlocked.Increment(ref seeksWhileIdle);
                                position = command[2].GetString() == "absolute"
                                    ? command[1].GetDouble()
                                    : position + command[1].GetDouble();
                                seeks.Enqueue(new SeekCall(command[1].GetDouble(), command[2].GetString()!));
                                break;
                            case "sub-add":
                                Subtitles.Enqueue(command[1].GetString()!);
                                break;
                            case "get_property" when command[1].GetString() == "time-pos":
                                data = position;
                                break;
                        }
                        if (json.RootElement.TryGetProperty("request_id", out var id))
                            await EmitAsync(rejected
                                ? $"{{\"request_id\":{id.GetInt64()},\"error\":\"error running command\"}}"
                                : $"{{\"request_id\":{id.GetInt64()},\"error\":\"success\",\"data\":{data.ToString(CultureInfo.InvariantCulture)}}}");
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
