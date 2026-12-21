using AdofaiModManager.Views;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace AdofaiModManager.Controls;

/// <summary>
/// 高 DPI 或小屏幕下，先让双栏内容按可用的最小逻辑尺寸排版，再等比缩放到窗口。
/// 常规大小时直接使用原生尺寸。此容器只承载主窗口的 NavigationView。
/// </summary>
public sealed partial class WindowViewport : Panel
{
    private readonly ScaleTransform _transform = new();

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 0) return default;

        // 必须在第一次测量时提供完整的宽度。若等到 SizeChanged 才设置，
        // NavigationView 的内部 SplitView 可能会一直按紧凑模式裁剪菜单文字。
        var child = Children[0];
        var scale = WindowLayout.Scale(availableSize.Width, availableSize.Height);
        child.Measure(new Size(availableSize.Width / scale, availableSize.Height / scale));
        return new Size(child.DesiredSize.Width * scale, child.DesiredSize.Height * scale);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count == 0) return finalSize;

        // 直接把完整逻辑区域交给子元素，避免 Grid 先按缩放前的尺寸裁掉右侧和底部。
        var child = Children[0];
        var scale = WindowLayout.Scale(finalSize.Width, finalSize.Height);
        _transform.ScaleX = _transform.ScaleY = scale;
        child.RenderTransform = _transform;
        child.Arrange(new Rect(0, 0, finalSize.Width / scale, finalSize.Height / scale));
        return finalSize;
    }
}
