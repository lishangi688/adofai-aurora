using System.IO;
using System.Windows;
using System.Windows.Threading;
using AdofaiModManager.Services;
using AdofaiModManager.Views;
using AdofaiModManager.Views.Dialogs;
using AdofaiModManager.Views.Pages;
using Wpf.Ui.Controls;

namespace AdofaiModManager;

public partial class MainWindow
{
    // 拖动时只看路径格式，不读取压缩包，也不在每次鼠标移动时访问磁盘。
    internal static bool IsModZipDrop(string[]? paths) => paths is [string path]
        && Path.IsPathFullyQualified(path) && path.Length > 3 && char.IsAsciiLetter(path[0])
        && path[1] == ':' && Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase);

    private static string[]? ReadDrop(DragEventArgs e)
    {
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop, false)) return null;
            e.Handled = true;
            e.Effects = DragDropEffects.None;
            var paths = e.Data.GetData(DataFormats.FileDrop, false) as string[];
            if (IsModZipDrop(paths) && (e.AllowedEffects & DragDropEffects.Copy) != 0)
                e.Effects = DragDropEffects.Copy;
            return paths;
        }
        catch (System.Runtime.InteropServices.COMException) { return null; }
    }

    private void PreviewModDrag(object sender, DragEventArgs e)
    {
        if (ReadDrop(e) is not { } paths) return;
        var allowed = e.Effects == DragDropEffects.Copy;
        DropTitle.Text = allowed ? "松开以安装本地 Mod" : "请拖入一个本地 ZIP 文件";
        DropHint.Text = allowed ? $"{Path.GetFileName(paths[0])}\n安装前会请你确认目标实例。" : "仅支持 UMM 格式的 Mod，一次安装一个。";
        DropOverlay.Visibility = Visibility.Visible;
    }

    private void LeaveModDrag(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;

    private async void DropModZip(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        var paths = ReadDrop(e);
        if (paths is not [var file] || e.Effects != DragDropEffects.Copy) return;
        var context = AppServices.Updates;
        // 先结束资源管理器的拖放，再弹出模态对话框。
        await Dispatcher.Yield(DispatcherPriority.Normal);
        if (!IsVisible || context != AppServices.Updates) return;
        await InstallLocalZipAsync(file, confirm: true);
    }

    private void ShowZipStatus(InfoBarSeverity severity, string title, string message)
    {
        DropStatus.Severity = severity;
        DropStatus.Title = title;
        DropStatus.Message = message;
        DropStatus.IsOpen = true;
    }

    internal async Task InstallLocalZipAsync(string file, bool confirm)
    {
        if (AppServices.InstanceBusy)
        {
            ShowZipStatus(InfoBarSeverity.Warning, "暂时无法安装", "请等待当前操作完成后再试。");
            return;
        }
        var path = AppServices.Settings.Settings.GamePath;
        if (string.IsNullOrWhiteSpace(path) || !InstanceCatalog.Valid(path))
        {
            ShowZipStatus(InfoBarSeverity.Warning, "未找到游戏", "请先在「版本管理」中选择有效的游戏目录。");
            return;
        }
        if (!File.Exists(file))
        {
            ShowZipStatus(InfoBarSeverity.Error, "无法读取文件", "请选择一个本地 ZIP 文件。");
            return;
        }
        if (SteamGameLocator.IsGameRunning())
        {
            ShowZipStatus(InfoBarSeverity.Warning, "暂时无法安装", SteamGameLocator.GameRunningMessage);
            return;
        }

        using var lease = AppServices.HoldInstance();
        var name = Path.GetFileName(file);
        var instance = AppServices.Instances.Active?.Name ?? Path.GetFileName(path);
        if (confirm && !ConfirmDialog.Confirm(this, "安装本地 Mod",
            $"文件：{name}\n目标实例：{instance}\n{path}\n\n同 ID 的 Mod 将被更新。请仅安装来自可信来源的文件。", "确认安装")) return;

        var navigation = _navigation;
        var page = Host.Content;
        ShowZipStatus(InfoBarSeverity.Informational, "正在安装", name);
        ProgressDisplay.Show(LocalZipProgress);
        try
        {
            var result = await Task.Run(() => new ModService(path).InstallFromZip(file));
            ShowZipStatus(result.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error,
                result.Success ? "安装完成" : "安装失败", result.Message);
            if (result.Success)
            {
                AppServices.Updates.Installed(result.ModId);
                if (navigation == _navigation && page == Host.Content && page is not InstalledModsPage)
                    Navigate(nameof(InstalledModsPage));
            }
        }
        catch (Exception ex)
        {
            AppPaths.AppendDebugLog($"[install] 本地 ZIP 安装失败：{ex}");
            ShowZipStatus(InfoBarSeverity.Error, "安装失败", ex.Message);
        }
        finally { ProgressDisplay.Finish(LocalZipProgress); }
    }
}
