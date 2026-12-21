using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AdofaiModManager.Views.Dialogs;

/// <summary>WinUI 同一窗口同时只能打开一个对话框。页面已离开或已有弹窗时，按取消处理。</summary>
internal static class DialogHost
{
    internal static ContentDialog? Active { get; private set; }

    internal static async Task<ContentDialogResult> ShowAsync(FrameworkElement owner, ContentDialog dialog)
    {
        if (owner.XamlRoot == null || !owner.IsLoaded || Active != null) return ContentDialogResult.None;
        dialog.XamlRoot = owner.XamlRoot;
        dialog.RequestedTheme = ((FrameworkElement)App.Shell.Content).RequestedTheme;
        Active = dialog;
        try { return await dialog.ShowAsync(); }
        finally { Active = null; }
    }
}
