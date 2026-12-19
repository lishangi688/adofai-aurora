using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Aurora.Motion;

internal static class ListTransition
{
    private static VirtualizingStackPanel? FindPanel(DependencyObject root)
    {
        if (root is VirtualizingStackPanel panel && panel.IsItemsHost) return panel;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); ++i)
            if (FindPanel(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    // 只读取已实现的可见容器；按数据对象匹配，容器回收后不沿用旧项目的偏移。
    private static IEnumerable<ListBoxItem> Visible(ListBox list)
    {
        if (FindPanel(list) is not { } panel) yield break;
        foreach (var row in panel.Children.OfType<ListBoxItem>())
        {
            if (!row.IsVisible || row.DataContext == null) continue;
            var y = row.TranslatePoint(default, list).Y;
            if (y < list.ActualHeight && y + row.ActualHeight > 0) yield return row;
        }
    }

    internal static void BeforeChange(ListBox list, Func<object, string?> key)
    {
        if (!SpringMotion.Enabled || !list.IsVisible) return;
        var positions = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Visible(list))
            if (key(row.DataContext) is { } id) positions[id] = row.TranslatePoint(default, list).Y;
        if (positions.Count == 0) return;
        list.LayoutUpdated += AfterLayout;
        void AfterLayout(object? sender, EventArgs args)
        {
            list.LayoutUpdated -= AfterLayout;
            if (!list.IsVisible) return;
            foreach (var row in Visible(list))
            {
                if (key(row.DataContext) is not { } id || !positions.TryGetValue(id, out var before)) continue;
                if (row.RenderTransform == Transform.Identity) row.RenderTransform = new TranslateTransform();
                if (row.RenderTransform is not TranslateTransform t || t.IsFrozen) continue;
                var offset = before - row.TranslatePoint(default, list).Y + t.Y;
                if (Math.Abs(offset) > 0.5) SpringMotion.Move(row, t, 0, item: row.DataContext, from: offset);
            }
        }
    }
}
