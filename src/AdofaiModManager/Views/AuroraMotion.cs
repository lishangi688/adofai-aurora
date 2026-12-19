using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Diagnostics;
using Aurora.Motion;

namespace AdofaiModManager.Views;

internal static class AuroraMotion
{
    private static bool Enabled => SpringMotion.Enabled;

    internal static void Dialog(Window window)
    {
        window.Loaded += (_, _) =>
        {
            if (!Enabled || window.Content is not FrameworkElement root || root.RenderTransform != Transform.Identity) return;
            var transform = new TranslateTransform();
            root.RenderTransform = transform;
            SpringMotion.Move(root, transform, 0, from: 9);
            root.BeginAnimation(UIElement.OpacityProperty, Move(0.4, root.Opacity, 115));
        };
    }

    internal static void Select(Grid rail, Border indicator, RadioButton item, bool animate)
    {
        var transform = (TranslateTransform)indicator.RenderTransform;
        var to = item.TranslatePoint(new Point(), rail).Y;
        indicator.Visibility = Visibility.Visible;
        SpringMotion.Move(indicator, transform, to, animate);
    }

    // 只处理页面顶层布局分区，不遍历列表项，也不接管控件自己的变换。
    private static IEnumerable<FrameworkElement> Sections(Page page)
    {
        var root = page.Content is ScrollViewer viewer ? viewer.Content : page.Content;
        if (root is not Panel panel) yield break;
        foreach (FrameworkElement child in panel.Children)
        {
            if (child.GetAnimationBaseValue(UIElement.OpacityProperty) is double value && value < 1) continue;
            if (child.RenderTransform is TranslateTransform || child.RenderTransform == Transform.Identity)
                yield return child;
        }
    }

    internal static Task ExitAsync(Page page)
    {
        if (!Enabled) return Task.CompletedTask;
        var index = 0;
        foreach (var section in Sections(page))
        {
            if (section.Visibility != Visibility.Visible) continue;
            if (section.RenderTransform is not TranslateTransform transform) continue;
            var start = index++ * 8;
            var fade = Move(section.Opacity, 0.32, 75, start, hold: true);
            var slide = Move(transform.Y, -5, 75, start, hold: true);
            section.BeginAnimation(UIElement.OpacityProperty, fade);
            transform.BeginAnimation(TranslateTransform.YProperty, slide);
            if (index == 5) break;
        }
        if (index == 0) return Task.CompletedTask;

        // 在已有动画的帧回调中检查实际耗时，不等计时器消息或被替换的动画。
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startTime = Stopwatch.GetTimestamp();
        void Tick(object? sender, EventArgs args)
        {
            if (page.IsVisible && Stopwatch.GetElapsedTime(startTime).TotalMilliseconds < 75) return;
            CompositionTarget.Rendering -= Tick;
            page.IsVisibleChanged -= VisibilityChanged;
            done.TrySetResult();
        }
        void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => Tick(null, EventArgs.Empty);
        page.IsVisibleChanged += VisibilityChanged;
        CompositionTarget.Rendering += Tick;
        return done.Task;
    }

    internal static void Enter(Page page)
    {
        var index = 0;
        foreach (var section in Sections(page))
        {
            if (section.RenderTransform is TranslateTransform previous)
            {
                previous.BeginAnimation(TranslateTransform.YProperty, null);
                section.BeginAnimation(UIElement.OpacityProperty, null);
            }
            if (!Enabled || index >= 5 || section.Visibility != Visibility.Visible) continue;
            if (section.RenderTransform == Transform.Identity) section.RenderTransform = new TranslateTransform();
            var transform = (TranslateTransform)section.RenderTransform;
            var delay = index++ * 23;
            var slide = Move(-14, 0, 315, delay, bounce: true);
            section.BeginAnimation(UIElement.OpacityProperty, Move(0.1, section.Opacity, 125, delay));
            transform.BeginAnimation(TranslateTransform.YProperty, slide);
        }
    }

    // 第一帧就固定起点，避免 BeginTime 延迟期间控件先以最终状态闪现。
    private static DoubleAnimationUsingKeyFrames Move(double from, double to, int duration, int delay = 0,
        bool hold = false, bool bounce = false) => new()
    {
        FillBehavior = hold ? FillBehavior.HoldEnd : FillBehavior.Stop,
        KeyFrames =
        {
            new DiscreteDoubleKeyFrame(from, TimeSpan.Zero),
            new LinearDoubleKeyFrame(from, TimeSpan.FromMilliseconds(delay)),
            new EasingDoubleKeyFrame(to, TimeSpan.FromMilliseconds(delay + duration), bounce
                ? new BackEase { Amplitude = 0.45, EasingMode = EasingMode.EaseOut }
                : new CubicEase { EasingMode = EasingMode.EaseOut }),
        },
    };
}
