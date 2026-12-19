namespace DenoVideoPlayer.ViewModels;

/// <summary>
/// 휠 Delta를 누적해 120 단위 notch로만 돌려준다. 정밀 터치패드나 free-spin 휠의 작은 Delta 연타가
/// 이벤트마다 한 번씩 동작하지 않게 한다.
/// </summary>
public sealed class WheelNotchAccumulator
{
    private const int NotchDelta = 120;
    private int _remainder;

    public int Add(int delta)
    {
        _remainder += delta;
        var notches = _remainder / NotchDelta;
        _remainder -= notches * NotchDelta;
        return notches;
    }
}
