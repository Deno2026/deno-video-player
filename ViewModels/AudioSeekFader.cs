using System.Diagnostics;
using System.Globalization;
using DenoVideoPlayer.Models;

namespace DenoVideoPlayer.ViewModels;

/// <summary>
/// mpv는 seek마다 오디오 출력을 멈췄다 새 위치에서 곧바로 다시 시작해, 파형이 끊긴 자리에서 틱/퍽 소리가 난다.
/// 오디오 파일에서는 옛 소리를 15ms 동안 줄인 뒤 seek하고 새 위치에서 15ms 동안 키운다.
/// mpv는 출력 앞쪽으로 약 0.2초를 이미 필터에 통과시켜 쌓아 두므로, 줄이기는 그 뒤 시점에 걸고 그때까지 seek를 미룬다
/// (헤드셋 루프백 실측: 0.2초 앞은 계속 튀고 0.25초 앞에서 튀지 않음).
/// UI 스레드에서만 호출한다.
/// </summary>
internal sealed class AudioSeekFader
{
    // 재생 속도와 상관없이 귀에 들리는 길이. 필터 식은 미디어 시간으로 계산하므로 속도를 곱한다.
    private const double FadeSeconds = 0.015;
    private static readonly TimeSpan FadeOutLead = TimeSpan.FromMilliseconds(250);
    // 새 위치의 time-pos가 올 때까지 옛 위치 time-pos가 시크바를 되돌리지 않게 막는 시간.
    private static readonly TimeSpan SettleWindow = TimeSpan.FromMilliseconds(250);
    // mpv는 seek마다 필터를 새로 만든다. 새 필터가 seek 직후(목표보다 0.25초 앞부터 디코드)에 만들어졌을 때만 페이드인하고,
    // 반복 재생(한 곡 반복은 0, 구간 반복은 IN)으로 되돌아가며 만든 필터는 그대로 둔다. 되돌아간 지점의 디코드 시작이 이 창에
    // 들어올 수 있으면 둘을 구분할 수 없어 페이드인하지 않는다 — 구분하지 못하면 매 반복마다 목표 전까지가 무음이 된다.
    private const double FadeInStartWindow = 0.4;
    // 반복으로 w에 돌아갈 때 디코드가 시작될 수 있는 범위: w보다 0.25초 앞(hr-seek-demuxer-offset)에서 한 프레임 더 앞까지.
    private const double LoopDecodeLeadMin = 0.24;
    private const double LoopDecodeLeadMax = 0.36;
    private const string Label = "denofade";

    private readonly record struct FadeIn(double Target, double Length);

    private readonly Func<object[][], Task<bool>> _send;
    private readonly Func<double> _playbackPosition;
    private readonly Func<double> _speed;
    private readonly Func<IReadOnlyList<double>> _loopRestarts;
    private readonly Func<double?> _playbackEnd;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _active;
    private double? _pendingTarget;
    // 대기 중인 seek가 사용자가 고른 위치가 아니라 필터 교체용 이어 재생이면 그 이어질 위치(반복 처리 전).
    private double? _continuationAt;
    private FadeIn? _fadeIn;
    private double _lastTarget;
    private TimeSpan _settledAt;
    private int _generation;

    public AudioSeekFader(
        Func<object[][], Task<bool>> send,
        Func<double> playbackPosition,
        Func<double> speed,
        Func<IReadOnlyList<double>> loopRestarts,
        Func<double?> playbackEnd)
    {
        _send = send;
        _playbackPosition = playbackPosition;
        _speed = speed;
        _loopRestarts = loopRestarts;
        _playbackEnd = playbackEnd;
    }

    /// <summary>요청한 seek가 아직 mpv에 가지 않았거나 막 보내져 옛 위치 time-pos를 무시해야 하는 동안 true.</summary>
    public bool IsBusy => _pendingTarget is not null || _clock.Elapsed < _settledAt;

    /// <summary>진행 중인 seek의 목표. 연속 키 입력은 이 위치를 기준으로 더한다.</summary>
    public double? Target => IsBusy ? _pendingTarget ?? _lastTarget : null;

    /// <summary>새 파일을 loadfile하기 직전에 호출한다. 오디오면 페이드 필터를, 아니면 빈 필터를 건다.</summary>
    public void Load(MediaKind kind, double? startAtSec)
    {
        Cancel();
        _settledAt = TimeSpan.Zero;
        _active = kind == MediaKind.Audio;
        _fadeIn = _active && startAtSec is { } start ? FadeInFor(start) : null;
        _ = _send([["set_property", "af", _active ? Filter(_fadeIn) : ""]]);
    }

    public void Seek(double target, bool paused)
    {
        target = Math.Max(0, target);
        _lastTarget = target;
        if (!_active)
        {
            _ = _send([["seek", target, "absolute", "exact"]]);
            return;
        }
        if (_pendingTarget is not null)
        {
            _pendingTarget = target;
            _continuationAt = null;
            return;
        }
        if (paused)
        {
            Commit(target);
            return;
        }

        _continuationAt = null;
        var speed = Speed();
        var fadeAt = _playbackPosition() + FadeOutLead.TotalSeconds * speed;
        var length = FadeSeconds * speed;
        var fadeOut = Invariant($"if(lt(t,{fadeAt}),1,max(0,1-(t-{fadeAt})/{length}))");
        var expression = _fadeIn is { } fadeIn ? $"min({FadeInExpression(fadeIn)},{fadeOut})" : fadeOut;
        _generation++;
        _pendingTarget = target;
        _ = _send([["af-command", Label, "volume", expression]]);
        _ = CommitAfterFadeOutAsync(_generation, FadeOutLead + TimeSpan.FromSeconds(FadeSeconds + 0.005));
    }

    /// <summary>아무 소리도 나지 않는 시점(파일을 막 다시 연 직후)에 기다리지 않고 바로 seek한다.</summary>
    public void SeekNow(double target)
    {
        Cancel();
        _lastTarget = Math.Max(0, target);
        if (_active) Commit(_lastTarget);
        else _ = _send([["seek", _lastTarget, "absolute", "exact"]]);
    }

    /// <summary>보내지 못한 사용자 seek 목표를 꺼내고 취소한다. 그 사이 파일이 끝나면 그 위치에서 다시 연다.
    /// 필터 교체용 이어 재생은 사용자가 고른 위치가 아니므로 돌려주지 않는다 — 파일 끝은 평소처럼 처리된다.</summary>
    public double? TakePendingTarget()
    {
        var pending = _continuationAt is null ? _pendingTarget : null;
        Cancel();
        return pending;
    }

    /// <summary>반복 설정이 바뀌어 걸어 둔 페이드인이 반복마다 무음을 만들 수 있게 되면 필터를 바꾼다.
    /// 소리가 나는 중에 필터를 바로 바꾸면 그 순간 튀므로, 지금 재생이 이어질 지점으로 페이드 seek를 한 번 해서 바꾼다.</summary>
    public void LoopModeChanged(bool paused)
    {
        if (!_active || _pendingTarget is not null || _fadeIn is not { } fadeIn || FadeInFor(fadeIn.Target) is not null) return;
        if (paused)
        {
            _fadeIn = null;
            _ = _send([["set_property", "af", Filter(null)]]);
            return;
        }
        var continuation = _playbackPosition() + (FadeOutLead.TotalSeconds + FadeSeconds) * Speed();
        Seek(ResolveContinuation(continuation), paused: false);
        _continuationAt = continuation;
    }

    public void Cancel()
    {
        _generation++;
        _pendingTarget = null;
        _continuationAt = null;
    }

    private async Task CommitAfterFadeOutAsync(int generation, TimeSpan wait)
    {
        await Task.Delay(wait).ConfigureAwait(true);
        if (generation != _generation || _pendingTarget is not { } target) return;
        if (_continuationAt is { } continuation) target = ResolveContinuation(continuation);
        _pendingTarget = null;
        _continuationAt = null;
        Commit(target);
    }

    // 이어질 위치가 곡 끝이나 구간 끝을 넘으면, 보내는 시점의 반복 설정으로 돌아갈 시작점을 정한다.
    // 그 사이 반복이 꺼졌으면 끝으로 보내 평소처럼 끝나게 한다.
    private double ResolveContinuation(double continuation)
    {
        if (_playbackEnd() is not { } end || continuation < end) return continuation;
        var restarts = _loopRestarts();
        return restarts.Count > 0 ? restarts[^1] : end;
    }

    // 필터 교체는 그 순간 출력을 끊으므로 옛 소리가 이미 0이 된 뒤에만 한다. seek와 같은 쓰기로 보내 순서를 지킨다.
    private void Commit(double target)
    {
        // 앞선 commit의 재전송이 이 seek를 덮어쓰지 않도록 세대를 넘긴다.
        var generation = ++_generation;
        _fadeIn = FadeInFor(target);
        _settledAt = _clock.Elapsed + SettleWindow;
        _ = SendCommitAsync(generation, [["set_property", "af", Filter(_fadeIn)], ["seek", target, "absolute", "exact"]]);
    }

    // 줄이기는 이미 걸렸으므로 이 묶음이 가지 않으면 옛 소리가 0으로 남는다. 쓰기가 실패하면 다시 보내되,
    // 그 사이 다른 파일을 열었거나 새 seek가 시작됐으면 옛 묶음을 보내지 않는다
    // (연결이 끊긴 경우는 복구 경로가 파일을 다시 열며 필터를 새로 건다).
    private async Task SendCommitAsync(int generation, object[][] batch)
    {
        for (var attempt = 0; attempt < 3 && generation == _generation; attempt++)
        {
            if (await _send(batch).ConfigureAwait(true)) return;
        }
    }

    private FadeIn? FadeInFor(double target)
    {
        foreach (var restart in _loopRestarts())
        {
            // 반복이 바로 이 위치로 돌아오면 돌아올 때마다 같은 페이드인이 걸리는 게 맞다.
            if (Math.Abs(restart - target) < 0.001) continue;
            var earliest = Math.Max(0, restart - LoopDecodeLeadMax);
            var latest = Math.Max(0, restart - LoopDecodeLeadMin);
            if (latest >= target - FadeInStartWindow && earliest <= target + 0.01) return null;
        }
        return new FadeIn(target, FadeSeconds * Speed());
    }

    private double Speed() => Math.Max(_speed(), 0.01);

    // asetnsamples로 32샘플씩 나눠야 프레임 단위로 계산되는 volume이 계단 없이 부드럽게 바뀐다.
    private static string Filter(FadeIn? fadeIn) =>
        $"@{Label}:lavfi=[asetnsamples=n=32:p=0,volume=volume='{(fadeIn is { } f ? FadeInExpression(f) : "1")}':eval=frame]";

    private static string FadeInExpression(FadeIn fadeIn) =>
        Invariant($"if(between(startt,{fadeIn.Target - FadeInStartWindow},{fadeIn.Target + 0.01}),clip((t-{fadeIn.Target})/{fadeIn.Length},0,1),1)");

    private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
