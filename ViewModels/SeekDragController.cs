namespace DenoVideoPlayer.ViewModels;

/// <summary>
/// 시크바 한 번의 포인터 드래그(클릭 포함). 드래그 시작·종료를 정확히 한 번씩만 뷰모델에 전달하고,
/// 버튼이 이미 떼어진 상태의 move나 capture 상실로도 드래그를 끝낸다.
/// </summary>
public sealed class SeekDragController
{
    private static readonly TimeSpan LiveSeekInterval = TimeSpan.FromMilliseconds(80);

    private readonly MainViewModel _vm;
    private readonly Func<DateTime> _utcNow;
    private DateTime _lastLiveSeek;

    public SeekDragController(MainViewModel vm, Func<DateTime>? utcNow = null)
    {
        _vm = vm;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public bool IsDragging { get; private set; }

    public void Press(double seconds)
    {
        IsDragging = true;
        _vm.BeginSeek();
        _lastLiveSeek = _utcNow();
        _vm.LiveSeek(seconds);
    }

    /// <returns>드래그가 계속되면 true. 버튼이 이미 떼어져 있으면 여기서 끝내고 false.</returns>
    public bool Move(double seconds, bool leftButtonDown)
    {
        if (!IsDragging) return false;
        if (!leftButtonDown)
        {
            End(seconds);
            return false;
        }

        var now = _utcNow();
        if (now - _lastLiveSeek >= LiveSeekInterval)
        {
            _lastLiveSeek = now;
            _vm.LiveSeek(seconds);
        }
        return true;
    }

    /// <summary>버튼 해제, capture 상실, 놓친 해제 어느 경로로 와도 드래그당 한 번만 확정한다.</summary>
    public bool End(double seconds)
    {
        if (!IsDragging) return false;
        IsDragging = false;
        _vm.EndSeek(seconds);
        return true;
    }

    /// <summary>호출자가 이미 위치를 확정한 뒤 드래그 표시만 내린다.</summary>
    public void Abandon() => IsDragging = false;
}
