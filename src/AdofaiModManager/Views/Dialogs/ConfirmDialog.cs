using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AdofaiModManager.Views.Dialogs;

internal static class ConfirmDialog
{
    internal enum Choice { Cancel, Confirm, Other }

    internal static async Task<Choice> AskAsync(FrameworkElement owner, string title, string message, string action,
        string? other = null)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            PrimaryButtonText = action,
            SecondaryButtonText = other ?? "",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        return await DialogHost.ShowAsync(owner, dialog) switch
        {
            ContentDialogResult.Primary => Choice.Confirm,
            ContentDialogResult.Secondary => Choice.Other,
            _ => Choice.Cancel
        };
    }

    internal static async Task<bool> ConfirmAsync(FrameworkElement parent, string title, string message, string action) =>
        await AskAsync(parent, title, message, action) == Choice.Confirm;
}
