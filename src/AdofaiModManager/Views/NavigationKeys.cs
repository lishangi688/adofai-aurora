using System.Windows.Controls;
using System.Windows.Input;

namespace AdofaiModManager.Views;

internal static class NavigationKeys
{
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
