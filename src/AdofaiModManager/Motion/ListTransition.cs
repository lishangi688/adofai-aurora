using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Aurora.Motion;

internal static class ListTransition
{
    // 只读取已实现的可见容器；按数据对象匹配，容器回收后不沿用旧项目的偏移。
    private static IEnumerable<ListViewItem> Visible(ListView list)
    {
        if (list.ItemsPanelRoot is not { } panel) yield break;
        foreach (var row in panel.Children.OfType<ListViewItem>())
        {
            if (!row.IsLoaded || row.Visibility != Visibility.Visible || row.DataContext == null) continue;
            var y = row.TransformToVisual(list).TransformPoint(default).Y;
            if (y < list.ActualHeight && y + row.ActualHeight > 0) yield return row;
        }
    }

    internal static void BeforeChange(ListView list, Func<object, string?> key)
    {
        if (!SpringMotion.Enabled || !list.IsLoaded || list.Visibility != Visibility.Visible) return;
        var positions = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Visible(list))
            if (key(row.DataContext) is { } id) positions[id] = row.TransformToVisual(list).TransformPoint(default).Y;
        if (positions.Count == 0) return;
        list.LayoutUpdated += AfterLayout;
        void AfterLayout(object? sender, object args)
        {
            list.LayoutUpdated -= AfterLayout;
            if (!list.IsLoaded || list.Visibility != Visibility.Visible) return;
            foreach (var row in Visible(list))
            {
                if (key(row.DataContext) is not { } id || !positions.TryGetValue(id, out var before)) continue;
                if (row.RenderTransform == null || row.RenderTransform is MatrixTransform) row.RenderTransform = new TranslateTransform();
                if (row.RenderTransform is not TranslateTransform t) continue;
                var offset = before - row.TransformToVisual(list).TransformPoint(default).Y + t.Y;
                if (Math.Abs(offset) > 0.5) SpringMotion.Move(row, t, 0, item: row.DataContext, from: offset);
            }
        }
    }
}
