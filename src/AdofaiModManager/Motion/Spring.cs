namespace Aurora.Motion;

// 临界阻尼的解析解，按实际时间推进，跳帧时无需补算中间帧。
internal readonly record struct Spring(double Position, double Velocity)
{
    internal Spring Advance(double target, double seconds, double rate = 34)
    {
        var distance = Position - target;
        var c = Velocity + rate * distance;
        var decay = Math.Exp(-rate * seconds);
        return new(target + (distance + c * seconds) * decay,
            (Velocity - rate * c * seconds) * decay);
    }
}
