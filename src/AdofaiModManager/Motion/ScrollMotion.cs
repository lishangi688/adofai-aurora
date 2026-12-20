namespace Aurora.Motion;

internal sealed class ScrollMotion(double position)
{
    private Spring _spring = new(position, 0);
    private double _frameSeconds = 1.0 / 120;
    internal double Position => _spring.Position;

    internal double Advance(double target, double seconds)
    {
        if (seconds <= 0) return Position;

        // 偶发长帧只追赶一小段；持续低刷新率时逐渐放宽步长。
        var step = Math.Min(seconds, _frameSeconds * 1.25);
        _frameSeconds += (Math.Min(seconds, _frameSeconds * 1.5) - _frameSeconds) * 0.2;
        _frameSeconds = Math.Clamp(_frameSeconds, 1.0 / 240, 0.04);

        // 目标突然拉近时，临界阻尼解的速度上限为 rate × 剩余距离。
        // 反向时清除旧方向速度，避免列表越过目标后再折返。
        const double rate = 25;
        var limit = rate * (target - Position);
        var velocity = Math.Clamp(_spring.Velocity, Math.Min(0, limit), Math.Max(0, limit));
        _spring = new Spring(Position, velocity).Advance(target, step, rate);
        return Position;
    }
}
