using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Views.Dialogs;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Wpf.Ui.Controls;

namespace AdofaiModManager.Views.Pages;

public partial class LoaderPage : Page
{
    private bool _busy;
    private readonly System.Windows.Threading.DispatcherTimer _launchTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private int _launchGeneration;
    private bool _steamAvailable;

    /// <summary>上次联网查内核更新的时间（节流，避免每次刷新页面都打接口）。</summary>
    private DateTime _kernelOnlineCheckedAt = DateTime.MinValue;

    /// <summary>站点推荐的版本（来自 ATL 的「最新版本」标注）；站点连不上时为 null。</summary>
    private KernelRecommendation? _kernelRecommendation;

    public LoaderPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            PageScrollFix.DisableOuterPageScrolling(this);
            Refresh();
            RefreshLaunch(true);
        };
        Unloaded += (_, _) => { ++_launchGeneration; _launchTimer.Stop(); };
        _launchTimer.Tick += (_, _) => RefreshLaunch(false);
    }

    private LoaderService? CreateLoader()
    {
        var gamePath = AppServices.Settings.Settings.GamePath;
        if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath))
        {
            return null;
        }

        return new LoaderService(gamePath);
    }

    internal void Refresh()
    {
        var loader = CreateLoader();
        if (loader is null)
        {
            StateText.Text = "⚠ 尚未设置游戏目录";
            DetailText.Text = "请到「设置」里指定《冰与火之舞》的安装目录。";
            InstallButton.IsEnabled = false;
            UninstallButton.IsEnabled = false;
            RollbackButton.IsEnabled = false;
            CheckUpdateButton.IsEnabled = false;
            NeoStateText.Text = "未设置游戏目录";
            NeoInstallButton.IsEnabled = false;
            NeoRollbackButton.IsEnabled = false;
            NeoUninstallButton.IsEnabled = false;
            return;
        }

        var status = loader.Detect();
        var kernel = new KernelService(loader);
        var deployed = kernel.GetDeployedVersion();
        var kernels = kernel.GetLocalKernels();
        var bundled = kernel.GetBundled();
        var neoSvc = new NeoUmmService(loader);
        var neo = neoSvc.Detect();

        if (!status.GameExists)
        {
            StateText.Text = "⚠ 找不到游戏主程序";
            DetailText.Text = $"路径：{loader.ExecutablePath}";
            InstallButton.IsEnabled = false;
            UninstallButton.IsEnabled = false;
            RollbackButton.IsEnabled = false;
            CheckUpdateButton.IsEnabled = false;
            NeoStateText.Text = "无法检测：找不到游戏主程序";
            NeoInstallButton.IsEnabled = false;
            NeoRollbackButton.IsEnabled = false;
            NeoUninstallButton.IsEnabled = false;
            return;
        }

        var lines = new List<string>
        {
            $"游戏目录：{loader.GamePath}",
            $"游戏架构：{(status.Is64BitGame ? "64 位" : "32 位")}",
            $"Mods 目录：{(Directory.Exists(Path.Combine(loader.GamePath, "Mods")) ? "存在" : "不存在")}",
            string.Empty,
            $"内置内核：{(bundled is null ? "缺失" : KernelService.ToDisplayVersion(bundled.Version))}",
            $"已部署内核：{(deployed is null ? "未部署" : KernelService.ToDisplayVersion(deployed))}",
        };

        if (kernels.Count > 1)
        {
            lines.Add("本地内核包：" + string.Join("、", kernels.Select(k => $"{k.Version}({k.Source})")));
        }

        if (!string.IsNullOrWhiteSpace(bundled?.Notes))
        {
            lines.Add($"内核说明：{bundled!.Notes}");
        }

        if (neo.Active)
        {
            StateText.Text = "✓ 已启用 NeoUMM（测试版）";
            lines.Insert(1, $"当前加载器：NeoUMM {neo.Version}（测试版）");
            lines.Insert(2, $"运行时目录：{neoSvc.RuntimePath}");
            lines.Insert(3, "回退：在下方点击「切回之前的加载器」即可恢复原来的 UMM 配置，Mods 不受影响。");
            KernelUpdateBar.Visibility = Visibility.Collapsed;
        }
        else
        {
            // 更新提示只认站点标注的「最新版本」（见 RefreshKernelFromSiteAsync）：
            // 内置内核可能已经跟到上游最新版，但站长还没把它标为最新（例如 0.34.0 有问题时）。
            ApplyKernelUpdateBanner(deployed);

            RefreshKernelFromSiteAsync(loader, deployed);

            if (status.IsInstalled)
            {
                StateText.Text = "✓ 加载器已安装（DoorstopProxy）";
                lines.Insert(3, $"注入方式：UnityDoorstop / DoorstopProxy    winhttp.dll：已部署    doorstop_config.ini：已部署");
            }
            else if (status.IsPartial)
            {
                StateText.Text = "⚠ 加载器不完整";
                lines.Insert(1, "检测到部分加载器文件，建议点「安装 / 修复加载器」补齐。");
            }
            else
            {
                StateText.Text = "○ 尚未安装加载器";
                lines.Insert(1, "点击「安装 / 修复加载器」即可为游戏装上 mod 支持。");
            }
        }

        if (neo.Installed)
        {
            NeoStateText.Text = neo.Active
                ? $"✓ NeoUMM {neo.Version} 已启用"
                : $"NeoUMM {neo.Version} 已安装但未启用";
            NeoInstallButton.Content = neo.Active ? "NeoUMM 测试版已启用" : "启用 NeoUMM（测试版）";
        }
        else
        {
            NeoStateText.Text = "未安装 NeoUMM 运行时";
            NeoInstallButton.Content = "安装 NeoUMM（测试版）";
        }
        NeoInstallButton.IsEnabled = !_busy && !neo.Active;
        NeoRollbackButton.IsEnabled = !_busy && neo.CanRollback;
        NeoUninstallButton.IsEnabled = !_busy && neo.Installed;

        if (status.LegacyBackups.Length > 0)
        {
            lines.Add(string.Empty);
            lines.Add($"⚠ 检测到 {status.LegacyBackups.Length} 个旧版注入残留（Assembly 方式）："
                + string.Join("、", status.LegacyBackups.Select(Path.GetFileName)));
            lines.Add("建议先卸载加载器清理，再重新安装。");
        }

        DetailText.Text = string.Join(Environment.NewLine, lines);

        var hasAnything = status.IsInstalled || status.IsPartial;

        // NeoUMM 激活期间禁用 UMM 的部署/回滚/卸载，避免两套加载器互相覆盖；先切回 UMM 再操作。
        InstallButton.IsEnabled = !_busy && !neo.Active;
        UninstallButton.IsEnabled = !_busy && hasAnything && !neo.Active;
        RollbackButton.IsEnabled = !_busy && kernels.Count > 1 && !neo.Active;
        CheckUpdateButton.IsEnabled = !_busy && !neo.Active;
        UpdateKernelButton.IsEnabled = !_busy && !neo.Active;
        if (neo.Active)
            DetailText.Text += Environment.NewLine + Environment.NewLine
                + "UMM 维护操作已暂停：切回 UMM 后可以继续安装、更新或回滚 UMM 内核。";
    }

    /// <summary>
    /// 联网确认站长在 ATL 上标注的「最新版本」，比已部署的新时才显示提示条。
    /// 站点连不上就藏起来：内置内核不一定被站长标为最新（例如 0.34.0 有问题时），
    /// 不能拿内置版本去催用户升级。
    /// </summary>
    private async void RefreshKernelFromSiteAsync(LoaderService loader, string? deployed)
    {
        if (deployed is null || _busy ||
            DateTime.UtcNow - _kernelOnlineCheckedAt < TimeSpan.FromMinutes(2))
        {
            return;
        }

        _kernelOnlineCheckedAt = DateTime.UtcNow;

        try
        {
            var client = BuildClient(out _);
            if (client is null)
            {
                _kernelRecommendation = null;
                KernelUpdateBar.Visibility = Visibility.Collapsed;
                return;
            }

            _kernelRecommendation = await new KernelBootstrapper(loader).GetRecommendationAsync(client);
            ApplyKernelUpdateBanner(deployed);
        }
        catch
        {
            // 联网失败就保持当前状态，不打扰用户
        }
    }

    /// <summary>按缓存的推荐版本刷新顶部提示条。</summary>
    private void ApplyKernelUpdateBanner(string? deployed)
    {
        if (deployed is null || _kernelRecommendation is not { FromSite: true } recommendation ||
            KernelService.CompareVersions(recommendation.Version, deployed) <= 0 ||
            (CreateLoader() is { } current && new NeoUmmService(current).Detect().Active))
        {
            KernelUpdateBar.Visibility = Visibility.Collapsed;
            return;
        }

        KernelUpdateText.Text =
            $"{AppServices.SiteDisplayName} 推荐的内核版本 v{KernelService.ToDisplayVersion(recommendation.Version)}"
            + $"（当前 v{KernelService.ToDisplayVersion(deployed)}）　·　更新前会自动备份当前内核，可随时回退";
        KernelUpdateBar.Visibility = Visibility.Visible;
    }

    private IDisposable? _lease;

    /// <summary>取得排他许可后才能改动加载器。主窗口可能正在批量安装，不能同时写入。</summary>
    private bool TryBegin()
    {
        if (_lease != null) return false;
        _lease = AppServices.TryBeginModOperation();
        if (_lease == null)
        {
            Report(false, AppServices.ModBusyMessage);
            return false;
        }
        ShowBusy(true);
        return true;
    }

    private void End()
    {
        _lease?.Dispose();
        _lease = null;
        ShowBusy(false);
    }

    private void ShowBusy(bool busy)
    {
        _busy = busy;
        InstallButton.IsEnabled = !busy;
        UninstallButton.IsEnabled = !busy;
        RollbackButton.IsEnabled = !busy;
        CheckUpdateButton.IsEnabled = !busy;
        UpdateKernelButton.IsEnabled = !busy;
        NeoInstallButton.IsEnabled = !busy;
        NeoRollbackButton.IsEnabled = !busy;
        NeoUninstallButton.IsEnabled = !busy;
        if (IsLoaded) RefreshLaunch(true);
    }

    private void Report(InstallResult result)
    {
        StatusBar.Severity = result.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        StatusBar.Title = result.Success ? "操作成功" : "操作失败";
        StatusBar.Message = result.Message;
        StatusBar.IsOpen = true;
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        var loader = CreateLoader();
        if (loader is null)
        {
            Report(false, "请先在「设置」里指定游戏目录。");
            return;
        }

        var choice = new KernelSourceDialog { Owner = Window.GetWindow(this) };
        if (choice.ShowDialog() != true)
        {
            return;
        }

        if (choice.Choice == KernelSourceChoice.ImportZip)
        {
            await ImportKernelZipAsync(loader);
        }
        else if (choice.Choice == KernelSourceChoice.UseBundled)
        {
            if (!TryBegin()) return;
            try
            {
                var result = new KernelBootstrapper(loader).InstallBundled();
                Report(result.Success, result.Message);
            }
            finally
            {
                End();
                Refresh();
            }
        }
        else
        {
            await FetchOrBundledAsync(loader);
        }
    }

    /// <summary>从资源站取最新内核；没有更新或失败时用内置内核。</summary>
    private async Task FetchOrBundledAsync(LoaderService loader)
    {
        if (!TryBegin()) return;
        try
        {
            // 优先用资源站上更新的内核，否则用内置内核
            var client = BuildClient(out _);
            var progress = new InlineProgress<string>(message => Report(true, message), Dispatcher);

            var result = await new KernelBootstrapper(loader).InstallBestAsync(client, progress);
            Report(result.Success, result.Message);
        }
        finally
        {
            End();
            Refresh();
        }
    }

    /// <summary>检查内核更新（只查询，不改动）。推荐版本以 ATL 标注的「最新版本」为准。</summary>
    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        var loader = CreateLoader();
        if (loader is null)
        {
            Report(false, "请先在「设置」里指定游戏目录。");
            return;
        }

        var client = BuildClient(out _);
        var kernel = new KernelService(loader);
        if (!TryBegin()) return;

        try
        {
            var current = kernel.GetDeployedVersion();
            var bundled = kernel.GetBundled();

            Report(true, "正在检查内核更新…");

            // 工具库里的内核由站长维护：优先用站点标注的最新版本，
            // 站点不可用时才退回内置内核（内置可能比站点推荐版更新，不能直接当推荐版）。
            var recommendation = await new KernelBootstrapper(loader).GetRecommendationAsync(client);
            if (recommendation is null)
            {
                Report(false, "拿不到内核版本信息（站点不可用，内置内核也缺失）。");
                return;
            }

            _kernelRecommendation = recommendation;

            var source = recommendation.FromSite ? AppServices.SiteDisplayName : "内置内核";
            var summary = $"推荐 {recommendation.Version}（{source}）　·　内置 {bundled?.Version ?? "无"}"
                          + $"　·　已部署 {(current is null ? "未部署" : KernelService.ToDisplayVersion(current))}";

            if (current is not null &&
                KernelService.CompareVersions(recommendation.Version, current) <= 0)
            {
                Report(true, $"内核已是最新（{summary}）。");
                return;
            }

            if (!ConfirmDialog.Confirm(this, "更新内核",
                $"{source}推荐的内核版本是 {recommendation.Version}（当前：{current ?? "未部署"}）。\n\n更新前会自动备份当前内核，方便回滚。", "更新内核"))
            {
                return;
            }

            Report(await new KernelBootstrapper(loader).InstallBestAsync(client));
        }
        catch (Exception ex)
        {
            Report(false, ex.Message);
        }
        finally
        {
            End();
            Refresh();
        }
    }

    /// <summary>
    /// 一键更新到当前可用的最新内核：资源站上有更新的版本就下载站点版本（带 SHA256 校验），
    /// 否则用内置内核；两种方式都会先备份当前内核，可回滚。
    /// </summary>
    private async void UpdateKernelNow_Click(object sender, RoutedEventArgs e)
    {
        var loader = CreateLoader();
        if (loader is null)
        {
            Report(false, "请先在「设置」里指定游戏目录。");
            return;
        }

        if (!TryBegin()) return;
        try
        {
            var client = BuildClient(out _);
            var progress = new Progress<string>(text =>
            {
                StatusBar.Severity = InfoBarSeverity.Informational;
                StatusBar.Title = "正在更新内核";
                StatusBar.Message = text;
                StatusBar.IsOpen = true;
            });

            Report(await new KernelBootstrapper(loader).InstallBestAsync(client, progress));
        }
        catch (Exception ex)
        {
            Report(false, $"更新失败：{ex.Message}");
        }
        finally
        {
            End();

            // 让提示条和版本号立刻反映更新后的状态；下次刷新重新联网确认一次
            _kernelOnlineCheckedAt = DateTime.MinValue;
            Refresh();
        }
    }

    private void Rollback_Click(object sender, RoutedEventArgs e)
    {
        var loader = CreateLoader();
        if (loader is null)
        {
            return;
        }

        if (!TryBegin()) return;
        try
        {
            var kernel = new KernelService(loader);
            var current = kernel.GetDeployedVersion();
            if (kernel.GetRollbackTarget() is not { } target)
            {
                Report(kernel.Rollback());
                return;
            }

            if (ConfirmDialog.Confirm(this, "回滚内核",
                $"{(current is null ? "未部署" : KernelService.ToDisplayVersion(current))} → {KernelService.ToDisplayVersion(target.Version)}\n\n切换前会先备份当前版本。", "确认回滚"))
                Report(kernel.Rollback());
        }
        finally
        {
            End();
            Refresh();
        }
    }

    private void Report(bool success, string message)
    {
        StatusBar.Severity = success ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        StatusBar.Title = success ? "提示" : "出错了";
        StatusBar.Message = message;
        StatusBar.IsOpen = true;
    }

    private static AdofaiToolsClient? BuildClient(out string error)
    {
        error = string.Empty;
        var client = AppServices.CreateApiClient();

        if (client is null)
        {
            error = "尚未配置 ADOFAITools 地址。请到「设置」里填写。";
        }

        return client;
    }

    /// <summary>导入本地 UnityModManager 压缩包（例如从 Nexus Mods 下载的）。</summary>
    private async Task ImportKernelZipAsync(LoaderService loader)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 UnityModManager 压缩包（可从 Nexus Mods 下载）",
            Filter = "压缩包 (*.zip)|*.zip|所有文件 (*.*)|*.*",
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        if (!TryBegin()) return;

        try
        {
            Report(true, "正在核对并导入 UMM…");
            var result = await LocalKernel.ImportAsync(this, loader, dialog.FileName);
            if (result is null) StatusBar.IsOpen = false;
            else Report(result);
        }
        finally
        {
            End();
            Refresh();
        }
    }

    private void NeoInstall_Click(object sender, RoutedEventArgs e)
    {
        var loader = CreateLoader();
        if (loader is null)
        {
            Report(false, "请先在「设置」里指定游戏目录。");
            return;
        }

        var service = new NeoUmmService(loader);
        var current = service.Detect();
        var message = "将安装并启用 NeoUMM 测试版运行时（v26.1.20）。\n\n"
            + "它会替换当前加载器的注入代理和 doorstop_config.ini，但不会改动 Mods 里的任何文件。"
            + "安装前会备份当前加载器，随时可以点击「切回之前的加载器」恢复。\n\n"
            + "已知问题：ADOFAI Tweaks 的设置菜单可能无法正常显示；部分新 Mod 的兼容性尚未完整验证。";
        if (current.Installed && !current.Active)
            message += "\n\n检测到游戏目录里已有未启用的 NeoUMM 运行时，本次会重新部署测试版运行时。";
        if (!ConfirmDialog.Confirm(this, "启用 NeoUMM（测试版）", message, "安装并启用"))
            return;
        if (!TryBegin()) return;
        try
        {
            Report(new NeoUmmService(loader).InstallBundled());
        }
        finally
        {
            End();
            Refresh();
        }
    }

    private void NeoRollback_Click(object sender, RoutedEventArgs e)
    {
        var loader = CreateLoader();
        if (loader is null) return;
        var service = new NeoUmmService(loader);
        if (!service.Detect().CanRollback)
        {
            Report(false, "没有可以恢复的 NeoUMM 安装备份。");
            return;
        }
        if (!ConfirmDialog.Confirm(this, "切回之前的加载器",
                "将恢复安装 NeoUMM 之前保存的 winhttp.dll 和 doorstop_config.ini。\n\n"
                + "已安装的 Mod 和 Mods 目录不会改动；NeoUMM 的运行时文件如仍存在，只会作为未启用的备份保留。",
                "确认切回"))
            return;
        if (!TryBegin()) return;
        try
        {
            Report(new NeoUmmService(loader).Rollback());
        }
        finally
        {
            End();
            Refresh();
        }
    }

    private void NeoUninstall_Click(object sender, RoutedEventArgs e)
    {
        var loader = CreateLoader();
        if (loader is null) return;
        if (!ConfirmDialog.Confirm(this, "卸载 NeoUMM",
                "将卸载 NeoUMM 测试版运行时并恢复之前的加载器代理配置。\n\n"
                + "已安装的 Mod、Mods 目录以及 NeoUMM 运行目录里的 Params.xml / 日志等用户文件会保留。",
                "确认卸载"))
            return;
        if (!TryBegin()) return;
        try
        {
            Report(new NeoUmmService(loader).Uninstall());
        }
        finally
        {
            End();
            Refresh();
        }
    }

    private void Uninstall_Click(object sender, RoutedEventArgs e)    {
        var loader = CreateLoader();
        if (loader is null)
        {
            return;
        }

        if (!TryBegin()) return;
        try
        {
            if (ConfirmDialog.Confirm(this, "卸载游戏加载器",
                "将移除 UMM 代理、启动配置和加载器组件。\n\n已安装的 Mod、启用状态和自定义配置会保留。", "确认卸载"))
                Report(loader.Uninstall());
        }
        finally
        {
            End();
            Refresh();
        }
    }

    private void OpenGameFolder_Click(object sender, RoutedEventArgs e)
    {
        var loader = CreateLoader();
        if (loader is null)
        {
            return;
        }

        try
        {
            PathToExplorer.Open(loader.GamePath);
        }
        catch (InvalidPathException ex)
        {
            AppPaths.AppendDebugLog($"[open] 无效路径: {loader.GamePath}");
            Report(new InstallResult(false, $"游戏目录路径包含无效字符，无法打开（{ex.Message}）。请到「设置」里检查游戏目录。"));
        }
        catch (Exception ex)
        {
            Report(new InstallResult(false, $"打开目录失败：{ex.Message}"));
        }
    }

    private async void RefreshLaunch(bool checkDirectory)
    {
        _launchTimer.Stop();
        var generation = ++_launchGeneration;
        if (checkDirectory) LaunchSteamButton.IsEnabled = LaunchDirectButton.IsEnabled = false;
        if (_busy) return;
        var loader = CreateLoader();
        if (loader == null || !File.Exists(loader.ExecutablePath))
        {
            LaunchSteamButton.IsEnabled = LaunchDirectButton.IsEnabled = false;
            LaunchHint.Text = "请先在版本管理中确认游戏目录。";
            return;
        }
        var state = await Task.Run(() => (Running: SteamGameLocator.IsGameRunning(),
            Steam: checkDirectory && GameLaunch.IsSteamInstall(loader.GamePath)));
        if (generation != _launchGeneration || !IsLoaded) return;
        if (checkDirectory) _steamAvailable = state.Steam;
        var pending = GameLaunch.IsPending(state.Running);
        LaunchDirectButton.IsEnabled = !pending && !state.Running;
        LaunchSteamButton.IsEnabled = _steamAvailable && LaunchDirectButton.IsEnabled;
        LaunchHint.Text = state.Running ? "游戏运行中" : pending ? "正在启动…" : _steamAvailable
            ? "Steam 只会启动游戏库中安装的版本。" : "未确认当前目录为 Steam 安装位置，请选择“直接启动”。";
        _launchTimer.Start();
    }

    private void Launch_Click(object sender, RoutedEventArgs e) => Launch(true);
    private void LaunchDirect_Click(object sender, RoutedEventArgs e) => Launch(false);

    private async void Launch(bool steam)
    {
        var loader = CreateLoader();
        if (loader == null || _busy) return;
        LaunchSteamButton.IsEnabled = LaunchDirectButton.IsEnabled = false;
        LaunchHint.Text = "正在启动…";
        try
        {
            if (await GameLaunch.StartAsync(loader, steam))
                Report(new InstallResult(true, steam ? "已请求通过 Steam 启动游戏。" : "已直接启动游戏。成就 / 云存档可能不同步。"));
        }
        catch (Exception ex)
        {
            Report(new InstallResult(false, $"启动失败：{ex.Message}"));
        }
        finally { if (IsLoaded) RefreshLaunch(true); }
    }
}
