using System.IO;
using DenoVideoPlayer.Services;

namespace DenoVideoPlayer.Tests;

public sealed class UpdateCheckStateTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "DenoUpdateState_" + Guid.NewGuid().ToString("N"));
    private DateTime _now = Start;

    public UpdateCheckStateTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private UpdateCheckState NewLaunch() => new(Path.Combine(_dir, "update-state.json"), () => _now);

    private static UpdateCheckResult Checked(bool failed = false) =>
        new(false, null, null, false, false, failed);

    [Fact]
    public void NextCheckWaitsForTheSixHourIntervalAcrossLaunches()
    {
        NewLaunch().RecordCheck(failed: false);

        _now = Start.AddHours(1);
        Assert.Equal(TimeSpan.FromHours(5), NewLaunch().TimeUntilNextCheck());

        _now = Start.AddHours(6);
        Assert.Equal(TimeSpan.Zero, NewLaunch().TimeUntilNextCheck());
    }

    [Fact]
    public void FirstEverLaunchChecksImmediately()
        => Assert.Equal(TimeSpan.Zero, NewLaunch().TimeUntilNextCheck());

    [Fact]
    public void FailedChecksBackOffAndSuccessResetsTheSchedule()
    {
        var delays = new List<TimeSpan>();
        for (var i = 0; i < 5; i++)
        {
            NewLaunch().RecordCheck(failed: true);
            delays.Add(NewLaunch().TimeUntilNextCheck());
        }

        Assert.Equal(
            new[] { 1, 2, 4, 6, 6 }.Select(hours => TimeSpan.FromHours(hours)),
            delays);

        NewLaunch().RecordCheck(failed: false);
        Assert.Equal(UpdateCheckState.CheckInterval, NewLaunch().TimeUntilNextCheck());
        NewLaunch().RecordCheck(failed: true);
        Assert.Equal(TimeSpan.FromHours(1), NewLaunch().TimeUntilNextCheck());
    }

    [Fact]
    public void ScheduleFromTheFutureDoesNotPostponeBeyondOneInterval()
    {
        NewLaunch().RecordCheck(failed: false);

        _now = Start.AddDays(-30);

        Assert.Equal(UpdateCheckState.CheckInterval, NewLaunch().TimeUntilNextCheck());
    }

    [Fact]
    public void UnreadableStateFileMeansTheCheckRunsNow()
    {
        File.WriteAllText(Path.Combine(_dir, "update-state.json"), "{ not json");

        Assert.Equal(TimeSpan.Zero, NewLaunch().TimeUntilNextCheck());
    }

    [Fact]
    public void FailedSaveDoesNotTurnTheLoopIntoAnImmediateRetry()
    {
        var blocked = Path.Combine(_dir, "blocked");
        File.WriteAllText(blocked, "a file where the directory should be");
        var state = new UpdateCheckState(Path.Combine(blocked, "update-state.json"), () => _now);

        state.RecordCheck(failed: false);

        Assert.Equal(UpdateCheckState.CheckInterval, state.TimeUntilNextCheck());
    }

    [Fact]
    public void DismissedVersionStaysDismissedForTwentyFourHoursAcrossLaunches()
    {
        NewLaunch().Dismiss("0.9.0");

        _now = Start.AddHours(23);
        Assert.True(NewLaunch().IsDismissed("0.9.0"));
        Assert.False(NewLaunch().IsDismissed("0.9.1"));

        _now = Start.AddHours(24).AddMinutes(1);
        Assert.False(NewLaunch().IsDismissed("0.9.0"));
    }

    [Fact]
    public async Task LoopWaitsOutThePersistedIntervalBeforeItsFirstCheck()
    {
        NewLaunch().RecordCheck(failed: false);
        _now = Start.AddHours(2);
        var delays = new List<TimeSpan>();
        var checks = 0;
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UpdateCheckLoop.RunAsync(
            NewLaunch(),
            _ => { checks++; return Task.FromResult(Checked()); },
            _ => { },
            TimeSpan.FromSeconds(3),
            cts.Token,
            (delay, token) =>
            {
                delays.Add(delay);
                if (delays.Count == 2) { cts.Cancel(); token.ThrowIfCancellationRequested(); }
                return Task.CompletedTask;
            }));

        Assert.Equal(new[] { TimeSpan.FromHours(4), UpdateCheckState.CheckInterval }, delays);
        Assert.Equal(1, checks);
    }

    [Fact]
    public async Task LaunchSoonAfterAFailedCheckWaitsOutTheBackoffInsteadOfRetrying()
    {
        var firstLaunchDelays = new List<TimeSpan>();
        using var first = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UpdateCheckLoop.RunAsync(
            NewLaunch(),
            _ => Task.FromResult(Checked(failed: true)),
            _ => { },
            TimeSpan.Zero,
            first.Token,
            (delay, token) =>
            {
                firstLaunchDelays.Add(delay);
                if (firstLaunchDelays.Count == 2) { first.Cancel(); token.ThrowIfCancellationRequested(); }
                return Task.CompletedTask;
            }));
        Assert.Equal(new[] { TimeSpan.Zero, TimeSpan.FromHours(1) }, firstLaunchDelays);

        _now = Start.AddMinutes(30);
        var checks = 0;
        var secondLaunchFirstDelay = TimeSpan.MinValue;
        using var second = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UpdateCheckLoop.RunAsync(
            NewLaunch(),
            _ => { checks++; return Task.FromResult(Checked(failed: true)); },
            _ => { },
            TimeSpan.FromSeconds(3),
            second.Token,
            (delay, token) =>
            {
                secondLaunchFirstDelay = delay;
                second.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }));

        Assert.Equal(0, checks);
        Assert.Equal(TimeSpan.FromMinutes(30), secondLaunchFirstDelay);
    }

    [Fact]
    public async Task OnlySuccessfulChecksThatFindAnUpdateReachTheUser()
    {
        var reported = new List<string>();
        var results = new Queue<UpdateCheckResult>(new[]
        {
            Checked(failed: true),
            new UpdateCheckResult(true, "0.9.0", null, false, false),
        });
        using var cts = new CancellationTokenSource();
        var delayCalls = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UpdateCheckLoop.RunAsync(
            NewLaunch(),
            _ => Task.FromResult(results.Dequeue()),
            result => reported.Add(result.NewVersion!),
            TimeSpan.Zero,
            cts.Token,
            (_, token) =>
            {
                if (++delayCalls == 3) { cts.Cancel(); token.ThrowIfCancellationRequested(); }
                return Task.CompletedTask;
            }));

        Assert.Equal(new[] { "0.9.0" }, reported);
    }
}
