using System.Windows;
using Wpf.Ui.Controls;

namespace AdofaiModManager.Views.Dialogs;

public partial class ConfirmDialog : FluentWindow
{
    internal enum Choice { Cancel, Confirm, Other }
    private Choice _choice;

    private ConfirmDialog(string title, string message, string action, string? other)
    {
        InitializeComponent();
        AuroraMotion.Dialog(this);
        Title = Heading.Text = title;
        Message.Text = message;
        ConfirmAction.Content = action;
        MaxHeight = SystemParameters.WorkArea.Height;
        if (other != null)
        {
            OtherAction.Content = other;
            OtherAction.Visibility = Visibility.Visible;
        }
        Loaded += (_, _) => CancelAction.Focus();
    }

    internal static Choice Ask(FrameworkElement parent, string title, string message, string action, string? other = null)
    {
        var owner = parent as Window ?? Window.GetWindow(parent);
        if (owner?.IsVisible != true) return Choice.Cancel;
        var dialog = new ConfirmDialog(title, message, action, other) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog._choice : Choice.Cancel;
    }

    internal static bool Confirm(FrameworkElement parent, string title, string message, string action) =>
        Ask(parent, title, message, action) == Choice.Confirm;

    /// <summary>只展示内容（可滚动），没有需要确认的操作。</summary>
    internal static void Show(FrameworkElement parent, string title, string message)
    {
        var owner = parent as Window ?? Window.GetWindow(parent);
        if (owner?.IsVisible != true) return;
        var dialog = new ConfirmDialog(title, message, "", null) { Owner = owner };
        dialog.CancelAction.Content = "关闭";
        dialog.ConfirmAction.Visibility = Visibility.Collapsed;
        dialog.ShowDialog();
    }

    internal static bool ConfirmExit(Window owner, string work) => Confirm(owner, "操作尚未完成",
        $"Aurora 正在{work}。\n\n现在关闭可能会中断写入，游戏目录里可能留下不完整的文件。", "仍然退出");

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        _choice = Choice.Confirm;
        DialogResult = true;
    }

    private void Other_Click(object sender, RoutedEventArgs e)
    {
        _choice = Choice.Other;
        DialogResult = true;
    }
}
