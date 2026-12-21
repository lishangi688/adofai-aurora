namespace AdofaiModManager.Views;

internal sealed class FrameTiming
{
    private TimeSpan _due, _nextDisplay;

    internal TimeSpan? WaitForFrame(TimeSpan elapsed, TimeSpan delay)
    {
        // 保留文件的时间轴。60 Hz 刷新窗口内完全过去的短帧只合成、不显示，
        // 否则例如 10 ms 后跟 500 ms 的两帧动画会永远跳过第二帧。
        if (elapsed - _due > TimeSpan.FromMilliseconds(100)) _due = elapsed;
        var displayAt = _due > _nextDisplay ? _due : _nextDisplay;
        _due += delay > TimeSpan.Zero ? delay : TimeSpan.FromMilliseconds(100);
        if (_due <= displayAt) return null;
        _nextDisplay = displayAt + TimeSpan.FromSeconds(1d / 60);
        return displayAt - elapsed;
    }
}
