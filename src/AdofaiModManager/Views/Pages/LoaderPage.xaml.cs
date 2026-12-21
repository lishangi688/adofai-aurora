using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Views.Dialogs;
using System.IO;

namespace AdofaiModManager.Views.Pages;

public sealed partial class LoaderPage : Page
{
    private bool _busy;
    private readonly DispatcherTimer _launchTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private int _launchGeneration;
    private bool _steamAvailable;

    /// <summary>上次联网查内核更新的时间（节流，避免每次刷新页面都打接口）。</summary>
    private DateTime _kernelOnlineCheckedAt = DateTime.MinValue;

    /// <summary>站点推荐的版本（来自 ATL 的「最新版本」标注）；站点连不上时为 null。</summary>
    private KernelRecommendation? _kernelRecommendation;

    public LoaderPage()
    {
        InitializeComponent();
        ThemeService.TrackNoticeTheme(StatusBar);
        Loaded += (_, _) =>
        {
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

    private void Refresh()
    {
        var loader = CreateLoader();
        GameFolderButton.IsEnabled = loader != null;
        KernelUpdateBar.Visibility = Visibility.Collapsed;
        if (loader is null)
        {
            StateText.Text = "⚠ 尚未设置游戏目录";
            DetailText.Text = "请到「设置」里指定《冰与火之舞》的安装目录。";
            InstallButton.IsEnabled = false;
            UninstallButton.IsEnabled = false;
            RollbackButton.IsEnabled = false;
            CheckUpdateButton.IsEnabled = false;
            return;
        }

        var status = loader.Detect();
        var kernel = new KernelService(loader);
        var deployed = kernel.GetDeployedVersion();
        var kernels = kernel.GetLocalKernels();
        var bundled = kernel.GetBundled();

        if (!status.GameExists)
        {
            StateText.Text = "⚠ 找不到游戏主程序";
            DetailText.Text = $"路径：{loader.ExecutablePath}";
            InstallButton.IsEnabled = false;
            UninstallButton.IsEnabled = false;
            RollbackButton.IsEnabled = false;
            CheckUpdateButton.IsEnabled = false;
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

        if (status.LegacyBackups.Length > 0)
        {
            lines.Add(string.Empty);
            lines.Add($"⚠ 检测到 {status.LegacyBackups.Length} 个旧版注入残留（Assembly 方式）："
                + string.Join("、", status.LegacyBackups.Select(Path.GetFileName)));
            lines.Add("建议先卸载加载器清理，再重新安装。");
        }

        DetailText.Text = string.Join(Environment.NewLine, lines);

        var hasAnything = status.IsInstalled || status.IsPartial;

        InstallButton.IsEnabled = !_busy;
        UninstallButton.IsEnabled = !_busy && hasAnything;
        RollbackButton.IsEnabled = !_busy && kernels.Count > 1;
        CheckUpdateButton.IsEnabled = !_busy;
        UpdateKernelButton.IsEnabled = !_busy;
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

            var recommendation = await new KernelBootstrapper(loader).GetRecommendationAsync(client);
            if (!IsCurrent(loader) || _busy) return;
            _kernelRecommendation = recommendation;
            ApplyKernelUpdateBanner(new KernelService(loader).GetDeployedVersion());
        }
        catch (Exception ex) { AppPaths.AppendDebugLog($"查询 UMM 版本失败：{ex.Message}"); }
    }

    /// <summary>按缓存的推荐版本刷新顶部提示条。</summary>
    private void ApplyKernelUpdateBanner(string? deployed)
    {
        if (deployed is null || _kernelRecommendation is not { FromSite: true } recommendation ||
            KernelService.CompareVersions(recommendation.Version, deployed) <= 0)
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
    private void SetBusy(bool busy)
    {
        if (busy) _lease ??= AppServices.HoldInstance();
        else { _lease?.Dispose(); _lease = null; }
        _busy = busy;
        InstallButton.IsEnabled = !busy;
        UninstallButton.IsEnabled = !busy;
        RollbackButton.IsEnabled = !busy;
        CheckUpdateButton.IsEnabled = !busy;
        UpdateKernelButton.IsEnabled = !busy;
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

        var choice = new KernelSourceDialog();
        await DialogHost.ShowAsync(this, choice);
        if (choice.Choice == KernelSourceChoice.Cancel || !IsCurrent(loader))
        {
            return;
        }

        if (choice.Choice == KernelSourceChoice.ImportZip)
        {
            await ImportKernelZipAsync(loader);
        }
        else if (choice.Choice == KernelSourceChoice.UseBundled)
        {
            SetBusy(true);
            try
            {
                var result = await Task.Run(() => new KernelBootstrapper(loader).InstallBundled());
                Report(result.Success, result.Message);
            }
            finally
            {
                SetBusy(false);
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
        SetBusy(true);
        try
        {
            // 优先用资源站上更新的内核，否则用内置内核
            var client = BuildClient(out _);
            var progress = new InlineProgress<string>(message => Report(true, message), DispatcherQueue);

            var result = await new KernelBootstrapper(loader).InstallBestAsync(client, progress);
            Report(result.Success, result.Message);
        }
        finally
        {
            SetBusy(false);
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
        SetBusy(true);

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

            if (!await ConfirmDialog.ConfirmAsync(this, "更新内核",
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
            SetBusy(false);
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

        SetBusy(true);
        try
        {
            var client = BuildClient(out _);
            var progress = new InlineProgress<string>(text =>
            {
                StatusBar.Severity = InfoBarSeverity.Informational;
                StatusBar.Title = "正在更新内核";
                StatusBar.Message = text;
                StatusBar.IsOpen = true;
            }, DispatcherQueue);

            Report(await new KernelBootstrapper(loader).InstallBestAsync(client, progress));
        }
        catch (Exception ex)
        {
            Report(false, $"更新失败：{ex.Message}");
        }
        finally
        {
            SetBusy(false);

            // 让提示条和版本号立刻反映更新后的状态；下次刷新重新联网确认一次
            _kernelOnlineCheckedAt = DateTime.MinValue;
            Refresh();
        }
    }

    private async void Rollback_Click(object sender, RoutedEventArgs e)
    {
        var loader = CreateLoader();
        if (loader is null)
        {
            return;
        }

        var kernel = new KernelService(loader);
        var current = kernel.GetDeployedVersion();

        if (!await ConfirmDialog.ConfirmAsync(this, "回滚内核",
            $"当前已部署：{current ?? "未部署"}\n\n将先备份当前版本，再切换到本地保存的上一个内核版本。", "确认回滚"))
        {
            return;
        }

        await ChangeLoaderAsync(loader, kernel.Rollback);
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
        var zip = await FilePicker.OpenAsync("导入内核", ".zip");
        if (zip == null || !IsCurrent(loader)) return;

        var kernel = new KernelService(loader);
        SetBusy(true);

        try
        {
            Report(true, "正在导入内核…");
            var (imported, message) = await kernel.ImportAsync(zip, allowLocalFile: true);
            if (imported is null)
            {
                Report(false, message);
                return;
            }

            Report(await Task.Run(() => kernel.Deploy(imported)));
        }
        finally
        {
            SetBusy(false);
            Refresh();
        }
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        var loader = CreateLoader();
        if (loader is null)
        {
            return;
        }

        if (!await ConfirmDialog.ConfirmAsync(this, "卸载游戏加载器",
            "将移除 UMM 代理、启动配置和加载器组件。\n\n已安装的 Mod、启用状态和自定义配置会保留。", "确认卸载"))
        {
            return;
        }

        await ChangeLoaderAsync(loader, loader.Uninstall);
    }

    private bool IsCurrent(LoaderService loader) =>
        IsLoaded && loader.GamePath == AppServices.Settings.Settings.GamePath;

    private async Task ChangeLoaderAsync(LoaderService loader, Func<InstallResult> change)
    {
        if (_busy || !IsCurrent(loader)) return;
        SetBusy(true);
        try { Report(await Task.Run(change)); }
        catch (Exception ex) { Report(false, ex.Message); }
        finally
        {
            SetBusy(false);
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
