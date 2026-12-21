using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace AdofaiModManager.Views;

internal static class NavigationKeys
{
    // WinUI 把左右 Alt 投影为 Menu，原始按键可进一步区分左右。不要吞掉 Alt+F4 等组合键。
    internal static void SuppressAltFocusCue(object sender, KeyRoutedEventArgs e)
    {
        if (IsAltModifier(e.Key, e.OriginalKey)) e.Handled = true;
    }

    internal static bool IsAltModifier(VirtualKey key, VirtualKey originalKey) =>
        (key == VirtualKey.Menu && originalKey != VirtualKey.None ? originalKey : key)
            is VirtualKey.LeftMenu or VirtualKey.RightMenu or VirtualKey.Menu;
}
