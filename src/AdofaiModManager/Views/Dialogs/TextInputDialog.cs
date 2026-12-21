using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AdofaiModManager.Views.Dialogs;

internal sealed class TextInputDialog(string title, string prompt, string initialText = "")
{
    internal string InputText { get; private set; } = initialText;

    internal async Task<bool> ShowAsync(FrameworkElement owner)
    {
        var input = new TextBox
        {
            Text = InputText,
            Header = new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap },
            MinWidth = 360
        };
        var dialog = new ContentDialog
        {
            Title = title, Content = input, PrimaryButtonText = "确定", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.Opened += (_, _) =>
        {
            input.Focus(FocusState.Programmatic);
            input.SelectAll();
        };
        if (await DialogHost.ShowAsync(owner, dialog) != ContentDialogResult.Primary) return false;
        InputText = input.Text;
        return true;
    }
}
