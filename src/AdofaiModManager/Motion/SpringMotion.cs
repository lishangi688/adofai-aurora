using System.Diagnostics;
using System.Windows;
using System.Windows.Media;

namespace Aurora.Motion;

// 临界阻尼的解析解，按实际时间推进，跳帧时无需补算中间帧。
internal readonly record struct Spring(double Position, double Velocity)
{
    internal Spring Advance(double target, double seconds)
    {
        const double rate = 34;
        var distance = Position - target;
        var c = Velocity + rate * distance;
        var decay = Math.Exp(-rate * seconds);
        return new(target + (distance + c * seconds) * decay,
            (Velocity - rate * c * seconds) * decay);
    }
}

internal static class SpringMotion
{
    private sealed record Track(FrameworkElement Owner, object? Item, Spring Start, double Target, long Time);
    private static readonly Dictionary<TranslateTransform, Track> Active = [];
    private static readonly List<TranslateTransform> Finished = [];
    internal static bool Enabled => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

    internal static void Move(FrameworkElement owner, TranslateTransform transform, double target,
        bool animate = true, object? item = null, double? from = null, int delayMs = 0)
    {
        if (!animate || !Enabled)
        {
            Active.Remove(transform);
            transform.Y = target;
            StopIfIdle();
            return;
        }
        var now = Stopwatch.GetTimestamp();
        var velocity = Active.TryGetValue(transform, out var old) && old.Item == item
            ? old.Start.Advance(old.Target, Math.Max(0, Stopwatch.GetElapsedTime(old.Time, now).TotalSeconds)).Velocity : 0;
        if (from.HasValue) transform.Y = from.Value;
        if (Active.Count == 0) CompositionTarget.Rendering += Tick;
        Active[transform] = new(owner, item, new(transform.Y, velocity), target, now + Stopwatch.Frequency * delayMs / 1000);
    }

    private static void Tick(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        var enabled = Enabled;
        foreach (var (transform, track) in Active)
        {
            var state = track.Start.Advance(track.Target, Math.Max(0, Stopwatch.GetElapsedTime(track.Time, now).TotalSeconds));
            if (!enabled || !track.Owner.IsVisible || track.Item != null && track.Owner.DataContext != track.Item ||
                Math.Abs(state.Position - track.Target) < 0.1 && Math.Abs(state.Velocity) < 4)
            {
                transform.Y = track.Target;
                Finished.Add(transform);
            }
            else transform.Y = state.Position;
        }
        foreach (var transform in Finished) Active.Remove(transform);
        Finished.Clear();
        StopIfIdle();
    }

    private static void StopIfIdle()
    {
        if (Active.Count == 0) CompositionTarget.Rendering -= Tick;
    }
}
