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
    // 한 곡 반복이 파일 처음으로 돌아가며 만든 필터는 그대로 둔다. 한 곡 반복 중 목표가 파일 처음에 가까우면 둘을 구분할 수 없어
    // 페이드인하지 않는다 — 구분하지 못하면 매 반복마다 처음 몇백 ms가 무음이 된다.
    private const double FadeInStartWindow = 0.4;
    private const double MinLoopSafeFadeInTarget = 0.5;
    private const string Label = "denofade";

    private readonly record struct FadeIn(double Target, double Length);

    private readonly Func<object[][], Task<bool>> _send;
    private readonly Func<double> _playbackPosition;
    private readonly Func<double> _speed;
    private readonly Func<bool> _loopsCurrentFile;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _active;
    private double? _pendingTarget;
    private FadeIn? _fadeIn;
    private double _lastTarget;
    private TimeSpan _settledAt;
    private int _generation;

    public AudioSeekFader(
        Func<object[][], Task<bool>> send,
        Func<double> playbackPosition,
        Func<double> speed,
        Func<bool> loopsCurrentFile)
    {
        _send = send;
        _playbackPosition = playbackPosition;
        _speed = speed;
        _loopsCurrentFile = loopsCurrentFile;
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
            return;
        }
        if (paused)
        {
            Commit(target);
            return;
        }

        var speed = Speed();
        var fadeAt = _playbackPosition() + FadeOutLead.TotalSeconds * speed;
        var length = FadeSeconds * speed;
        var fadeOut = Invariant($"if(lt(t,{fadeAt}),1,max(0,1-(t-{fadeAt})/{length}))");
        var expression = _fadeIn is { } fadeIn ? $"min({FadeInExpression(fadeIn)},{fadeOut})" : fadeOut;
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

    /// <summary>보내지 못한 seek 목표를 꺼내고 취소한다. 그 사이 파일이 끝나면 그 위치에서 다시 연다.</summary>
    public double? TakePendingTarget()
    {
        var pending = _pendingTarget;
        Cancel();
        return pending;
    }

    /// <summary>한 곡 반복이 켜졌을 때, 파일 처음 근처로 걸어 둔 페이드인이 반복마다 무음을 만들지 않게 지운다.</summary>
    public void LoopModeChanged()
    {
        if (!_active || _fadeIn is not { } fadeIn || FadeInFor(fadeIn.Target) is not null) return;
        _fadeIn = null;
        _ = _send([["set_property", "af", Filter(null)]]);
    }

    public void Cancel()
    {
        _generation++;
        _pendingTarget = null;
    }

    private async Task CommitAfterFadeOutAsync(int generation, TimeSpan wait)
    {
        await Task.Delay(wait).ConfigureAwait(true);
        if (generation != _generation || _pendingTarget is not { } target) return;
        _pendingTarget = null;
        Commit(target);
    }

    // 필터 교체는 그 순간 출력을 끊으므로 옛 소리가 이미 0이 된 뒤에만 한다. seek와 같은 쓰기로 보내 순서를 지킨다.
    private void Commit(double target)
    {
        _fadeIn = FadeInFor(target);
        _settledAt = _clock.Elapsed + SettleWindow;
        _ = SendCommitAsync([["set_property", "af", Filter(_fadeIn)], ["seek", target, "absolute", "exact"]]);
    }

    // 줄이기는 이미 걸렸으므로 이 묶음이 가지 않으면 옛 소리가 0으로 남는다. 쓰기가 실패하면 한 번 더 보낸다
    // (연결이 끊긴 경우는 복구 경로가 파일을 다시 열며 필터를 새로 건다).
    private async Task SendCommitAsync(object[][] batch)
    {
        if (await _send(batch).ConfigureAwait(true)) return;
        await _send(batch).ConfigureAwait(true);
    }

    private FadeIn? FadeInFor(double target) =>
        target >= MinLoopSafeFadeInTarget || !_loopsCurrentFile()
            ? new FadeIn(target, FadeSeconds * Speed())
            : null;

    private double Speed() => Math.Max(_speed(), 0.01);

    // asetnsamples로 32샘플씩 나눠야 프레임 단위로 계산되는 volume이 계단 없이 부드럽게 바뀐다.
    private static string Filter(FadeIn? fadeIn) =>
        $"@{Label}:lavfi=[asetnsamples=n=32:p=0,volume=volume='{(fadeIn is { } f ? FadeInExpression(f) : "1")}':eval=frame]";

    private static string FadeInExpression(FadeIn fadeIn) =>
        Invariant($"if(between(startt,{fadeIn.Target - FadeInStartWindow},{fadeIn.Target + 0.01}),clip((t-{fadeIn.Target})/{fadeIn.Length},0,1),1)");

    private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
