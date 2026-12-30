using System.IO;
using System.Windows;
using System.Windows.Threading;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Views;
using AdofaiModManager.Views.Dialogs;
using AdofaiModManager.Views.Pages;
using Wpf.Ui.Controls;

namespace AdofaiModManager;

public partial class MainWindow
{
    // 拖动时只看路径格式，不读取压缩包，也不在每次鼠标移动时访问磁盘。
    internal static bool IsZipDrop(string[]? paths) => paths is { Length: > 0 } && paths.All(path =>
        Path.IsPathFullyQualified(path) && path.Length > 3 && char.IsAsciiLetter(path[0])
        && path[1] == ':' && Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase));

    private static string[]? ReadDrop(DragEventArgs e)
    {
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop, false)) return null;
            e.Handled = true;
            e.Effects = DragDropEffects.None;
            var paths = e.Data.GetData(DataFormats.FileDrop, false) as string[];
            if (IsZipDrop(paths) && (e.AllowedEffects & DragDropEffects.Copy) != 0)
                e.Effects = DragDropEffects.Copy;
            return paths;
        }
        catch (System.Runtime.InteropServices.COMException) { return null; }
    }

    private void PreviewModDrag(object sender, DragEventArgs e)
    {
        if (ReadDrop(e) is not { } paths) return;
        var allowed = e.Effects == DragDropEffects.Copy;
        DropTitle.Text = !allowed ? "请拖入本地 ZIP 文件" : paths.Length == 1 ? "松开以安装" : $"松开以安装 {paths.Length} 个文件";
        DropHint.Text = !allowed ? "支持 UMM 格式的 Mod 和 UnityModManager 压缩包，可以一次拖入多个。"
            : string.Join("\n", paths.Take(4).Select(Path.GetFileName)) + (paths.Length > 4 ? "\n…" : "");
        DropOverlay.Visibility = Visibility.Visible;
    }

    private void LeaveModDrag(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;

    private async void DropModZip(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        var paths = ReadDrop(e);
        if (paths is null || e.Effects != DragDropEffects.Copy) return;
        var context = AppServices.Updates;
        // 先结束资源管理器的拖放，再弹出模态对话框。
        await Dispatcher.Yield(DispatcherPriority.Normal);
        if (!IsVisible || context != AppServices.Updates) return;
        await InstallLocalZipsAsync(paths, dropped: true);
    }

    private void ShowZipStatus(InfoBarSeverity severity, string title, string message)
    {
        DropStatus.Severity = severity;
        DropStatus.Title = title;
        DropStatus.Message = message;
        DropStatus.IsOpen = true;
    }

    /// <summary>
    /// 安装一个或多个本地 ZIP（Mod 或 UMM）。先识别全部文件，再逐个安装，某个失败不影响其它文件。
    /// 只有一个实例时，Mod 直接安装；有多个实例时，拖放可能装错目录，需要确认。更换 UMM 影响所有 Mod，始终确认。
    /// </summary>
    internal async Task InstallLocalZipsAsync(IReadOnlyList<string> files, bool dropped)
    {
        using var lease = AppServices.TryBeginModOperation();
        if (lease is null)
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
        if (SteamGameLocator.IsGameRunning())
        {
            ShowZipStatus(InfoBarSeverity.Warning, "暂时无法安装", SteamGameLocator.GameRunningMessage);
            return;
        }

        var navigation = _navigation;
        var page = Host.Content;
        try
        {
            ShowZipStatus(InfoBarSeverity.Informational, "正在检查文件", files.Count == 1 ? Path.GetFileName(files[0]) : $"共 {files.Count} 个文件");
            ProgressDisplay.Show(LocalZipProgress);
            var packages = await Task.Run(() => files.Distinct(StringComparer.OrdinalIgnoreCase).Select(LocalPackage.Inspect).ToList());
            var failures = packages.Where(p => p.Kind == LocalPackageKind.Invalid).Select(p => $"{p.FileName}：{p.Error}").ToList();

            if (ChooseVersions(packages) is not { } chosen) { DropStatus.IsOpen = false; return; }
            var kernel = chosen.FirstOrDefault(p => p.Kind == LocalPackageKind.Kernel);
            var mods = chosen.Where(p => p.Kind == LocalPackageKind.Mod).ToList();
            if (chosen.Count == 0)
            {
                ShowZipStatus(InfoBarSeverity.Error, "无法安装", string.Join("\n", failures));
                return;
            }

            var loader = new LoaderService(path);
            KernelVerdict? verdict = null;
            var instance = AppServices.Instances.Active?.Name ?? Path.GetFileName(path);
            var detail = $"目标实例：{instance}\n{path}";
            if (mods.Count > 0)
                detail += "\n\n" + (mods.Count == 1 ? "Mod：" : $"{mods.Count} 个 Mod：\n") + string.Join("\n", mods.Select(m => m.Label));
            if (failures.Count > 0) detail += "\n\n以下文件会跳过：\n" + string.Join("\n", failures);

            if (kernel != null)
            {
                ShowZipStatus(InfoBarSeverity.Informational, "正在核对 UMM", kernel.FileName);
                verdict = await KernelVerifier.VerifyAsync(kernel);
                var deployed = await Task.Run(() => new KernelService(loader).GetDeployedVersion());
                var change = $"UMM：{(deployed is null ? "未安装" : KernelService.ToDisplayVersion(deployed))} → {kernel.Version}";
                var decision = LocalKernel.Ask(this, kernel, verdict, $"\n\n{change}\n{detail}", mods.Count > 0);
                if (decision == LocalKernel.Decision.Install && verdict.Trust == KernelTrust.Official &&
                    !ConfirmDialog.Confirm(this, mods.Count > 0 ? "安装 UMM 和 Mod" : "安装 UMM",
                        $"{change}\n{verdict.Confirmation}\n\n{detail}\n\n安装前会备份当前 UMM，可在「UMM 环境」中回滚。", "确认安装"))
                    decision = LocalKernel.Decision.Cancel;
                if (decision == LocalKernel.Decision.Cancel) { DropStatus.IsOpen = false; return; }
                if (decision == LocalKernel.Decision.ModsOnly) kernel = null;
            }
            else if (dropped && AppServices.Instances.Items.Count > 1 &&
                !ConfirmDialog.Confirm(this, "安装本地 Mod", $"{detail}\n\n同 ID 的 Mod 将被更新。", "确认安装"))
            {
                DropStatus.IsOpen = false;
                return;
            }

            var total = mods.Count + (kernel is null ? 0 : 1);
            var done = 0;
            var installed = new List<string>();
            void Step(LocalPackage package)
            {
                ShowZipStatus(InfoBarSeverity.Informational, total == 1 ? "正在安装" : $"正在安装（{done + 1}/{total}）", package.Label);
                if (total == 1) ProgressDisplay.Show(LocalZipProgress);
                else ProgressDisplay.Show(LocalZipProgress, done, total);
                ++done;
            }

            var kernelInstalled = false;
            if (kernel != null)
            {
                // 新 Mod 可能依赖新 UMM，所以先装 UMM
                Step(kernel);
                var result = await LocalKernel.InstallAsync(loader, kernel, verdict!);
                kernelInstalled = result.Success;
                if (result.Success) installed.Add(result.Message);
                else
                {
                    failures.Add($"UMM：{result.Message}");
                    if (mods.Count > 0 && !ConfirmDialog.Confirm(this, "UMM 安装失败",
                        $"{result.Message}\n\n还有 {mods.Count} 个 Mod 没有安装。它们可能需要新版 UMM，是否继续安装？", "继续安装 Mod"))
                    {
                        failures.AddRange(mods.Select(m => $"{m.Label}：已取消"));
                        mods.Clear();
                    }
                }
            }

            var service = new ModService(path);
            var modInstalled = false;
            foreach (var mod in mods)
            {
                Step(mod);
                InstallResult result;
                try { result = await Task.Run(() => service.InstallFromZip(mod.Path, mod.Id)); }
                catch (Exception ex)
                {
                    AppPaths.AppendDebugLog($"[install] 本地 ZIP 安装失败：{ex}");
                    result = new(false, ex.Message);
                }
                if (result.Success)
                {
                    modInstalled = true;
                    installed.Add(result.Message);
                    AppServices.Updates.Installed(result.ModId);
                }
                else failures.Add($"{mod.Label}：{result.Message}");
            }

            ShowZipStatus(failures.Count == 0 ? InfoBarSeverity.Success : installed.Count == 0 ? InfoBarSeverity.Error : InfoBarSeverity.Warning,
                failures.Count == 0 ? "安装完成" : installed.Count == 0 ? "安装失败" : $"已安装 {installed.Count} 个，{failures.Count} 个未安装",
                string.Join("\n", failures.Concat(installed)));

            if (kernelInstalled)
            {
                _ = RefreshKernelUpdateBarAsync();
                if (Host.Content is LoaderPage current) current.Refresh();
            }
            if ((modInstalled || kernelInstalled) && navigation == _navigation && page == Host.Content)
            {
                var target = modInstalled ? nameof(InstalledModsPage) : nameof(LoaderPage);
                if (page?.GetType().Name != target) Navigate(target);
            }
        }
        catch (Exception ex)
        {
            AppPaths.AppendDebugLog($"[install] 本地 ZIP 安装失败：{ex}");
            ShowZipStatus(InfoBarSeverity.Error, "安装失败", ex.Message);
        }
        finally { ProgressDisplay.Finish(LocalZipProgress); }
    }

    /// <summary>同一个 Mod（或 UMM）有多个文件时让用户选一个，默认选版本最高的。返回 null 表示取消整次安装。</summary>
    private List<LocalPackage>? ChooseVersions(IEnumerable<LocalPackage> packages)
    {
        var result = new List<LocalPackage>();
        foreach (var group in packages.Where(p => p.Kind != LocalPackageKind.Invalid)
                     .GroupBy(p => (p.Kind, Id: p.Id.ToUpperInvariant())))
        {
            var items = group.OrderByDescending(p => p.Version, Comparer<string?>.Create(KernelService.CompareVersions)).ToList();
            if (items.Count == 1) { result.Add(items[0]); continue; }
            var choices = items.Select(p => new ModVersionFile
            {
                Id = p.Path,
                Name = string.IsNullOrWhiteSpace(p.Version) ? p.FileName : $"{p.Version}　·　{p.FileName}",
                Size = new FileInfo(p.Path).Length,
            }).ToList();
            var dialog = ModFileChoiceDialog.ForLocalFiles(items[0].Name, choices);
            dialog.Owner = this;
            if (dialog.ShowDialog() != true || dialog.Selected is not { } selected) return null;
            result.Add(items.First(p => p.Path == selected.Id));
        }
        return result;
    }
}
