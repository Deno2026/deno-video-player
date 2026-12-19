using System.IO;
using System.Text.Json;

namespace DenoVideoPlayer.Services;

/// <summary>
/// 업데이트 확인 간격과 "나중에"로 미룬 버전을 실행 사이에 유지한다. GitHub 비인증 API 한도를
/// 실행 횟수가 아니라 시간으로 제한하기 위한 것이며, settings.json의 저장 시점과 겹쳐 서로
/// 덮어쓰지 않도록 별도 파일에 둔다.
/// </summary>
public sealed class UpdateCheckState
{
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);
    public static readonly TimeSpan DismissDuration = TimeSpan.FromHours(24);
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static UpdateCheckState Default { get; } = new(
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DenoVideoPlayer",
            "update-state.json"),
        () => DateTime.UtcNow);

    private sealed class Snapshot
    {
        public DateTime? NextCheckUtc { get; set; }
        public int ConsecutiveFailures { get; set; }
        public string? DismissedVersion { get; set; }
        public DateTime? DismissedUntilUtc { get; set; }
    }

    private readonly string _path;
    private readonly Func<DateTime> _utcNow;
    private readonly object _sync = new();
    private Snapshot? _state;

    public UpdateCheckState(string path, Func<DateTime> utcNow)
    {
        _path = path;
        _utcNow = utcNow;
    }

    public TimeSpan TimeUntilNextCheck()
    {
        DateTime? next;
        lock (_sync) next = Current().NextCheckUtc;
        if (next is null) return TimeSpan.Zero;

        var remaining = next.Value - _utcNow();
        if (remaining <= TimeSpan.Zero) return TimeSpan.Zero;
        // 우리가 쓰는 어떤 일정보다 먼 시각이 저장돼 있다면 시계가 바뀐 것이다.
        return remaining < CheckInterval ? remaining : CheckInterval;
    }

    public void RecordCheck(bool failed)
    {
        lock (_sync)
        {
            var state = Current();
            state.ConsecutiveFailures = failed ? state.ConsecutiveFailures + 1 : 0;
            state.NextCheckUtc = _utcNow() + (failed ? RetryDelay(state.ConsecutiveFailures) : CheckInterval);
            Save(state);
        }
    }

    public void Dismiss(string version)
    {
        lock (_sync)
        {
            var state = Current();
            state.DismissedVersion = version;
            state.DismissedUntilUtc = _utcNow() + DismissDuration;
            Save(state);
        }
    }

    public bool IsDismissed(string version)
    {
        string? dismissed;
        DateTime? until;
        lock (_sync)
        {
            var state = Current();
            dismissed = state.DismissedVersion;
            until = state.DismissedUntilUtc;
        }
        if (until is null || !string.Equals(dismissed, version, StringComparison.OrdinalIgnoreCase))
            return false;

        var remaining = until.Value - _utcNow();
        return remaining > TimeSpan.Zero && remaining <= DismissDuration;
    }

    // 디스크 저장이 실패해도 메모리 사본을 기준으로 삼아, 확인 loop가 즉시 재확인으로 되돌아가지 않게 한다.
    private Snapshot Current() => _state ??= Load();

    internal static TimeSpan RetryDelay(int consecutiveFailures)
    {
        var doublings = Math.Clamp(consecutiveFailures - 1, 0, 8);
        var delay = TimeSpan.FromTicks(FirstRetryDelay.Ticks << doublings);
        return delay < CheckInterval ? delay : CheckInterval;
    }

    private Snapshot Load()
    {
        try
        {
            if (!File.Exists(_path)) return new Snapshot();
            using var stream = File.OpenRead(_path);
            return JsonSerializer.Deserialize<Snapshot>(stream, JsonOpts) ?? new Snapshot();
        }
        catch
        {
            // 다시 만들 수 있는 cache라서 읽지 못하면 다음 확인을 지금 하면 된다.
            return new Snapshot();
        }
    }

    private void Save(Snapshot state)
    {
        var temp = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var stream = File.Create(temp))
                JsonSerializer.Serialize(stream, state, JsonOpts);
            if (File.Exists(_path))
                File.Replace(temp, _path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else
                File.Move(temp, _path);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Update state save failed: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }
}

internal static class UpdateCheckLoop
{
    public static async Task RunAsync(
        UpdateCheckState state,
        Func<CancellationToken, Task<UpdateCheckResult>> check,
        Action<UpdateCheckResult> onUpdateAvailable,
        TimeSpan startupDelay,
        CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        delay ??= Task.Delay;
        var wait = Max(state.TimeUntilNextCheck(), startupDelay);
        while (!ct.IsCancellationRequested)
        {
            await delay(wait, ct).ConfigureAwait(false);
            var result = await check(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            state.RecordCheck(result.Failed);
            if (result.Available && result.NewVersion is not null)
                onUpdateAvailable(result);

            wait = state.TimeUntilNextCheck();
        }
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a >= b ? a : b;
}
