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
    private const double FadeSeconds = 0.015;
    private static readonly TimeSpan FadeOutLead = TimeSpan.FromMilliseconds(250);
    // 새 위치의 time-pos가 올 때까지 옛 위치 time-pos가 시크바를 되돌리지 않게 막는 시간.
    private static readonly TimeSpan SettleWindow = TimeSpan.FromMilliseconds(250);
    // mpv는 seek마다 필터를 새로 만든다. 새 필터가 seek 직후(목표보다 0.25초 앞부터 디코드)에 만들어졌을 때만 페이드인하고,
    // 반복 재생이 파일 처음으로 돌아가며 만든 필터는 그대로 둔다. 목표가 파일 처음에 가까우면 둘을 구분할 수 없어 페이드인하지 않는다.
    private const double FadeInStartWindow = 0.4;
    private const double MinFadeInTarget = 0.5;
    private const string Label = "denofade";

    private readonly Func<object[][], Task> _send;
    private readonly Func<double> _playbackPosition;
    private readonly Func<double> _speed;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _active;
    private double? _pendingTarget;
    private double? _fadeInTarget;
    private double _lastTarget;
    private TimeSpan _settledAt;
    private int _generation;

    public AudioSeekFader(Func<object[][], Task> send, Func<double> playbackPosition, Func<double> speed)
    {
        _send = send;
        _playbackPosition = playbackPosition;
        _speed = speed;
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
        _fadeInTarget = _active ? FadeInTargetOrNull(startAtSec) : null;
        _ = _send([["set_property", "af", _active ? Filter(_fadeInTarget) : ""]]);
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

        var speed = Math.Max(_speed(), 0.01);
        var fadeAt = _playbackPosition() + FadeOutLead.TotalSeconds * speed;
        var fadeOut = Invariant($"if(lt(t,{fadeAt}),1,max(0,1-(t-{fadeAt})/{FadeSeconds}))");
        var expression = _fadeInTarget is { } fadeIn ? $"min({FadeInExpression(fadeIn)},{fadeOut})" : fadeOut;
        _pendingTarget = target;
        _ = _send([["af-command", Label, "volume", expression]]);
        _ = CommitAfterFadeOutAsync(_generation, FadeOutLead + TimeSpan.FromSeconds(FadeSeconds / speed + 0.005));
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
        _fadeInTarget = FadeInTargetOrNull(target);
        _settledAt = _clock.Elapsed + SettleWindow;
        _ = _send([["set_property", "af", Filter(_fadeInTarget)], ["seek", target, "absolute", "exact"]]);
    }

    private static double? FadeInTargetOrNull(double? target) =>
        target is { } t && t >= MinFadeInTarget ? t : null;

    // asetnsamples로 32샘플씩 나눠야 프레임 단위로 계산되는 volume이 계단 없이 부드럽게 바뀐다.
    private static string Filter(double? fadeInTarget) =>
        $"@{Label}:lavfi=[asetnsamples=n=32:p=0,volume=volume='{(fadeInTarget is { } t ? FadeInExpression(t) : "1")}':eval=frame]";

    private static string FadeInExpression(double target) =>
        Invariant($"if(between(startt,{target - FadeInStartWindow},{target + 0.01}),clip((t-{target})/{FadeSeconds},0,1),1)");

    private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
