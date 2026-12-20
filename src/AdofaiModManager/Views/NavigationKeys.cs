using System.Windows.Controls;
using System.Windows.Input;

namespace AdofaiModManager.Views;

internal static class NavigationKeys
{
    // WPF 在未处理的 Alt 按下事件结束后给当前控件补画焦点框，松键也不会移除。
    // 让子控件先处理按键，只在窗口冒泡末端处理修饰键本身。组合键中的 A、F4 等仍正常传递。
    internal static void SuppressAltFocusCue(object sender, KeyEventArgs e)
    {
        if (IsAltModifier(e.Key, e.SystemKey)) e.Handled = true;
    }

    internal static bool IsAltModifier(Key key, Key systemKey) =>
        (key == Key.System ? systemKey : key) is Key.LeftAlt or Key.RightAlt;

    internal static void Attach(Panel container, Orientation direction, params RadioButton[] items)
    {
        container.PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.None || e.OriginalSource is not RadioButton current) return;
            var index = Array.IndexOf(items, current);
            if (index < 0) return;
            var vertical = direction == Orientation.Vertical;
            var next = e.Key switch
            {
                Key.Home => 0,
                Key.End => items.Length - 1,
                Key.Up when vertical => (index + items.Length - 1) % items.Length,
                Key.Down when vertical => (index + 1) % items.Length,
                Key.Left when !vertical => (index + items.Length - 1) % items.Length,
                Key.Right when !vertical => (index + 1) % items.Length,
                Key.Enter => index,
                _ => -1,
            };
            if (next < 0) return;
            e.Handled = true;
            if (items[next].Focus()) items[next].IsChecked = true;
        };
    }
}
