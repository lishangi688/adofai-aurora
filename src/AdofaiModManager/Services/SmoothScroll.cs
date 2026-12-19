using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace AdofaiModManager.Services;

/// <summary>
/// 让滚轮滚动变成平滑动画（WPF 原生是"一格一跳"）。
///
/// 关键点：
/// 1) 用「目标值 + 逐帧逼近」，滚轮只抬高目标值，不重启动画 → 快速滚动不抖动；
/// 2) 用 CompositionTarget.Rendering（与显示器刷新同步）而不是固定 16ms 定时器
///    → 在高刷新率屏幕上同样丝滑；
/// 3) 逼近速度按时间计算（与帧率无关），不同刷新率手感一致。
///
/// 用法：在任意元素上设置 services:SmoothScroll.IsEnabled="True"。
/// </summary>
public static class SmoothScroll
{
    /// <summary>每格滚轮滚动的像素数。</summary>
    private const double PixelsPerNotch = 90;

    /// <summary>指数逼近的时间常数（秒），越小越"跟手"。</summary>
    private const double TimeConstant = 0.075;

    /// <summary>小于该距离就直接到位。</summary>
    private const double MinStep = 0.5;

    /// <summary>
    /// 在程序集加载时给所有 ComboBox 挂一个类级处理器。
    /// 背景：ComboBox 的下拉列表活在独立的弹层树里，窗口/控件上的 PreviewMouseWheel 收不到它的
    /// 滚轮事件；只有在下拉打开后，把平滑滚动挂到弹层自己的 ScrollViewer 上，下拉才会同样丝滑。
    /// （DropDownOpened 不是 public 的 RoutedEvent，无法直接做类级注册，所以在 Loaded 时挂 CLR 事件。）
    /// </summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Initialize()
    {
        EventManager.RegisterClassHandler(
            typeof(ComboBox),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnComboBoxLoaded));
    }

    private static void OnComboBoxLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is ComboBox combo)
        {
            combo.DropDownOpened -= OnComboBoxDropDownOpened;
            combo.DropDownOpened += OnComboBoxDropDownOpened;
        }
    }

    private static void OnComboBoxDropDownOpened(object? sender, EventArgs e)
    {
        if (sender is not ComboBox combo)
        {
            return;
        }

        // WPF-UI 的 ComboBox 模板里，下拉是个视觉树上的 Popup（名字不是 PART_Popup），
        // 所以直接遍历找 Popup，再在它的内容里找 ScrollViewer。
        if (FindVisualChild<Popup>(combo)?.Child is not DependencyObject popupContent)
        {
            return;
        }

        if (FindScrollViewer(popupContent) is not { } scrollViewer)
        {
            return;
        }

        // 下拉默认是"按项滚动"（CanContentScroll=true），那样动画只能整项跳、不丝滑；
        // 改成按像素滚动，平滑滚动才能逐帧逼近。
        if (scrollViewer.CanContentScroll)
        {
            scrollViewer.CanContentScroll = false;
        }

        if (!GetIsEnabled(scrollViewer))
        {
            SetIsEnabled(scrollViewer, true);
            AppPaths.AppendDebugLog($"[SmoothScroll] 已为下拉弹层启用平滑滚动（CanContentScroll={scrollViewer.CanContentScroll}）");
        }
    }

    private static T? FindVisualChild<T>(DependencyObject? element) where T : DependencyObject
    {
        if (element is null)
        {
            return null;
        }

        var count = VisualTreeHelper.GetChildrenCount(element);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(element, i);
            if (child is T typed)
            {
                return typed;
            }

            var nested = FindVisualChild<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(SmoothScroll),
            new PropertyMetadata(false, OnIsEnabledChanged));

    private static readonly DependencyProperty StateProperty =
        DependencyProperty.RegisterAttached(
            "State",
            typeof(ScrollState),
            typeof(SmoothScroll),
            new PropertyMetadata(null));

    public static void SetIsEnabled(DependencyObject element, bool value) =>
        element.SetValue(IsEnabledProperty, value);

    public static bool GetIsEnabled(DependencyObject element) =>
        (bool)element.GetValue(IsEnabledProperty);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element)
        {
            return;
        }

        element.PreviewMouseWheel -= OnPreviewMouseWheel;

        if (e.NewValue is true)
        {
            element.PreviewMouseWheel += OnPreviewMouseWheel;
        }
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0)
        {
            return;
        }

        try
        {
            // 鼠标其实悬在下拉弹层上时，滚轮却会落到这里 —— 因为弹层是独立窗口，
            // 而 Windows 的 WM_MOUSEWHEEL 发给"有键盘焦点的窗口"（＝主窗口），不是鼠标下的窗口。
            // 结果就是"下拉划不动、背后的详情却在滚"。这种情况要把滚动转交给弹层自己的 ScrollViewer。
            if (FindPopupScrollViewerUnderMouse(out var popupScroll) &&
                !ReferenceEquals(popupScroll, sender as ScrollViewer))
            {
                if (popupScroll is not null)
                {
                    SmoothScrollBy(popupScroll, e.Delta);
                }

                // 无论弹层能不能滚（比如项目太少），都别让背后的详情跟着动。
                e.Handled = true;
                return;
            }

            var target = FindScrollViewer(sender as DependencyObject);
            if (target is null)
            {
                return;
            }

            if (SmoothScrollBy(target, e.Delta, sender as ItemsControl))
            {
                e.Handled = true;
            }
        }
        catch (Exception ex)
        {
            // 滚轮是高频输入回调，任何意外都不该让整个程序崩掉（写进日志便于排查）。
            AppPaths.AppendDebugLog($"[scroll] 滚轮处理异常（已忽略）：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool SmoothScrollBy(ScrollViewer target, int delta, ItemsControl? owner = null)
    {
        var max = target.ScrollableHeight;
        if (max <= MinStep)
        {
            return false;
        }

        var state = GetState(target);

        if (!state.Running)
        {
            state.Target = target.VerticalOffset;
        }

        // CanContentScroll 只表示由面板负责滚动；虚拟化列表的偏移单位由 ScrollUnit 决定。
        owner ??= target.TemplatedParent as ItemsControl;
        var byItem = target.CanContentScroll && (owner is null || VirtualizingPanel.GetScrollUnit(owner) == ScrollUnit.Item);
        var step = byItem ? 1.0 : PixelsPerNotch;

        state.Target = Math.Clamp(state.Target - delta / 120.0 * step, 0, max);

        if (!Aurora.Motion.SpringMotion.Enabled)
        {
            target.ScrollToVerticalOffset(state.Target);
            return true;
        }
        StartAnimation(target, state, owner);
        return true;
    }

    /// <summary>
    /// 鼠标当前是否悬在下拉弹层（Popup）上；是的话顺带取出弹层里的 ScrollViewer。
    /// PopupRoot 是 WPF 内部类型，无法直接引用，所以从鼠标元素往上找、按类型名判断。
    /// </summary>
    private static bool FindPopupScrollViewerUnderMouse(out ScrollViewer? scrollViewer)
    {
        scrollViewer = null;

        try
        {
            for (var node = Mouse.DirectlyOver as DependencyObject; node is not null; node = GetParentSafe(node))
            {
                if (node.GetType().Name == "PopupRoot")
                {
                    scrollViewer = FindScrollViewer(node);
                    return true;
                }
            }
        }
        catch
        {
            // 鼠标可能落在非 Visual 的元素上（例如链接里的 Run），这时按"不在弹层里"处理
        }

        return false;
    }

    /// <summary>
    /// 安全地取父级：Visual 走视觉树；非 Visual（例如 Hyperlink 里的 Run 这类 ContentElement）
    /// 走逻辑树。VisualTreeHelper.GetParent 对非 Visual 会直接抛异常，不能无脑调。
    /// </summary>
    private static DependencyObject? GetParentSafe(DependencyObject node)
    {
        if (node is Visual || node is System.Windows.Media.Media3D.Visual3D)
        {
            return VisualTreeHelper.GetParent(node);
        }

        return LogicalTreeHelper.GetParent(node);
    }

    private static void StartAnimation(ScrollViewer scrollViewer, ScrollState state, ItemsControl? owner)
    {
        if (state.Running)
        {
            return;
        }

        state.Running = true;
        // 列表直接更新负责滚动的面板，避免每一帧向 ScrollViewer 排队一次滚动命令。
        var panel = owner is ListBox && scrollViewer.CanContentScroll
            ? FindVisualChild<VirtualizingStackPanel>(scrollViewer) : null;
        void SetOffset(double offset)
        {
            if (panel?.ScrollOwner == scrollViewer) panel.SetVerticalOffset(offset);
            else scrollViewer.ScrollToVerticalOffset(offset);
        }
        TimeSpan? lastFrame = null;
        // 独立累积小数位移，避免高刷新率下布局取整导致动画停在终点前。
        var position = scrollViewer.VerticalOffset;
        // 连续滚轮输入以短时间平滑目标，避免每一格都使瞬时速度陡增。
        var input = position;
        var frameSeconds = 1.0 / 60;
#if AURORA_PROBE
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var samples = new List<(double Ms, double Offset)>(100);
#endif

        void OnRendering(object? sender, EventArgs args)
        {
            // 布局期间可能在相同的呈现时间收到多次回调。只在帧时间前进时更新一次偏移。
            if (args is not RenderingEventArgs rendering) return;
            var now = rendering.RenderingTime;
            if (scrollViewer.IsLoaded && now == lastFrame) return;
            var dt = lastFrame.HasValue ? (now - lastFrame.Value).TotalSeconds : 0;
            lastFrame = now;
#if AURORA_PROBE
            if (AppPaths.DiagnosticLogEnabled && samples.Count < 500)
                samples.Add((watch.Elapsed.TotalMilliseconds, scrollViewer.VerticalOffset));
#endif
            state.Target = Math.Min(state.Target, scrollViewer.ScrollableHeight);
            var diff = state.Target - position;

            if (!scrollViewer.IsLoaded || !Aurora.Motion.SpringMotion.Enabled || Math.Abs(diff) <= MinStep)
            {
                if (scrollViewer.IsLoaded) SetOffset(state.Target);
                CompositionTarget.Rendering -= state.Handler!;
                state.Handler = null;
                state.Running = false;
#if AURORA_PROBE
                if (samples.Count > 1)
                {
                    var name = (scrollViewer.TemplatedParent as FrameworkElement)?.Name ?? scrollViewer.Name;
                    _ = Task.Run(() => AppPaths.AppendDebugLog($"[wheel] pid={Environment.ProcessId} {name} " +
                        string.Join(" ", samples.Select(s => FormattableString.Invariant($"{s.Ms:F1}:{s.Offset:F2}")))));
                }
#endif
                return;
            }

            // 首帧只建立时间基准，切回前台时限制单次位移。
            if (dt <= 0) return;
            // 依据近期帧间隔限制追赶幅度，持续低帧率时仍按实际时间推进。
            frameSeconds += (Math.Min(dt, 0.05) - frameSeconds) * 0.1;
            var step = Math.Min(dt, Math.Min(0.05, frameSeconds * 1.35));
            // 反向时丢掉旧方向的剩余速度，目标也始终限制在有效区间内。
            input = Math.Clamp(input, Math.Min(position, state.Target), Math.Max(position, state.Target));
            input += (state.Target - input) * (1 - Math.Exp(-step / 0.018));
            position += (input - position) * (1 - Math.Exp(-step / TimeConstant));
            SetOffset(position);
        }

        state.Handler = OnRendering;
        CompositionTarget.Rendering += OnRendering;
    }

    private static ScrollState GetState(ScrollViewer scrollViewer)
    {
        if (scrollViewer.GetValue(StateProperty) is ScrollState state)
        {
            return state;
        }

        state = new ScrollState();
        scrollViewer.SetValue(StateProperty, state);
        return state;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject? element)
    {
        if (element is null)
        {
            return null;
        }

        if (element is ScrollViewer scrollViewer)
        {
            return scrollViewer;
        }

        var count = VisualTreeHelper.GetChildrenCount(element);
        for (var i = 0; i < count; i++)
        {
            var found = FindScrollViewer(VisualTreeHelper.GetChild(element, i));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private sealed class ScrollState
    {
        public double Target;

        public bool Running;

        public EventHandler? Handler;
    }
}
