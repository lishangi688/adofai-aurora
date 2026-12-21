using System.Diagnostics;
using Microsoft.UI.Xaml;
using Windows.UI.ViewManagement;
using Microsoft.UI.System;
using AdofaiModManager;
using Microsoft.UI.Xaml.Media;

namespace Aurora.Motion;

internal static class SpringMotion
{
    private sealed record Track(FrameworkElement Owner, object? Item, Spring Start, double Target, long Time);
    private static readonly Dictionary<TranslateTransform, Track> Active = [];
    private static readonly List<TranslateTransform> Finished = [];
    internal static readonly UISettings Settings = new();
    // 桌面窗口没有 CoreWindow，高对比度事件必须来自当前 AppWindow 的 ThemeSettings。
    internal static readonly ThemeSettings Accessibility = ThemeSettings.CreateForWindowId(App.Shell.AppWindow.Id);
    internal static bool Enabled => Settings.AnimationsEnabled && !Accessibility.HighContrast;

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

    private static void Tick(object? sender, object e)
    {
        var now = Stopwatch.GetTimestamp();
        var enabled = Enabled;
        foreach (var (transform, track) in Active)
        {
            var state = track.Start.Advance(track.Target, Math.Max(0, Stopwatch.GetElapsedTime(track.Time, now).TotalSeconds));
            if (!enabled || !track.Owner.IsLoaded || track.Owner.Visibility != Visibility.Visible || track.Item != null && track.Owner.DataContext != track.Item ||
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
