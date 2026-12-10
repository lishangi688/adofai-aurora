using System.ComponentModel;
using System.IO;
using System.Windows;
using AdofaiModManager.Services;
using AdofaiModManager.Views.Pages;
using Wpf.Ui.Controls;

namespace AdofaiModManager;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : FluentWindow
{
    public MainWindow()
    {
        InitializeComponent();

        RootNavigation.SetPageProviderService(
            new NavigationViewPageProvider(type => Activator.CreateInstance(type)));

        AppServices.Updates.Changed += OnUpdatesChanged;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;

        // 打开上次停留的页面；新装 / 认不出时默认「已安装」（最常用）
        var page = AppServices.Settings.Settings.LastPage switch
        {
            nameof(OnlineModsPage) => typeof(OnlineModsPage),
            nameof(FavoritesPage) => typeof(FavoritesPage),
            nameof(LoaderPage) => typeof(LoaderPage),
            nameof(SettingsPage) => typeof(SettingsPage),
            _ => typeof(InstalledModsPage),
        };

        RootNavigation.Navigate(page, null);

#if DEBUG
        // 调试用：AURORA_PREVIEW_FILE_CHOICE=1 启动时直接打开「多文件选择」窗口看样式
        if (Environment.GetEnvironmentVariable("AURORA_PREVIEW_FILE_CHOICE") == "1")
        {
            await Task.Delay(700);
            Views.Dialogs.ModFileChoiceDialog.ShowPreview(this);
            return;
        }
#endif

        // 内置 UMM 内核比已部署的新时，在顶部给出提示（不联网，读本地文件，很快）
        // UMM 环境页自己有更醒目的提示，那里不重复显示
        if (page != typeof(LoaderPage))
        {
            RefreshKernelUpdateBar();

            // 资源站上的内核可能比内置的新（站长手动维护），再联网确认一次
            _ = CheckKernelUpdateOnlineAsync();
        }

        if (AppServices.Settings.Settings.CheckUpdatesOnStartup)
        {
            // 先查 Aurora 自身（GitHub + 资源站，通常两秒内出结果），提示条能立刻出现；
            // 再查已安装 mod 的更新 —— 那一步要跑各个来源，慢的时候要几十秒。
            await RunStartupAppUpdateCheckAsync();
            await RunStartupUpdateCheckAsync();
        }
    }

    private AppUpdateInfo? _appUpdate;

    /// <summary>内置于当前版本、且比已部署的 UMM 内核更新的版本号（有更新时才非空）。</summary>
    private string? _kernelUpdateVersion;

    /// <summary>上次联网查内核更新的时间（节流，避免每次切页都打接口）。</summary>
    private DateTime _kernelOnlineCheckedAt = DateTime.MinValue;

    /// <summary>站点推荐的版本（ATL 的「最新版本」标注）；站点连不上时为 null。</summary>
    private KernelRecommendation? _kernelRecommendation;

    /// <summary>启动时静默检查 Aurora 自身有没有新版本（有新版本才显示提示条）。</summary>
    private async Task RunStartupAppUpdateCheckAsync()
    {
        try
        {
            var info = await AppUpdateService.CheckAsync();
            if (info is null)
            {
                AppPaths.AppendDebugLog("[appupdate] 检查结果：没有新版本");
                return;
            }

            AppPaths.AppendDebugLog($"[appupdate] 发现新版本 {info.Version}（来源 {info.SourceLabel}）");

            // 用户点过「忽略此版本」就不再提示（换新版本还会提示）
            if (string.Equals(
                    AppServices.Settings.Settings.SkippedAppVersion,
                    info.Version,
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _appUpdate = info;
            AppUpdateText.Text =
                $"Aurora 有新版本 v{info.Version}（来源：{info.SourceLabel}）　·　当前 v{AppUpdateService.CurrentVersion}"
                + $"\n{AppUpdateService.DistributionHint}";
            AppUpdateBar.Visibility = Visibility.Visible;
        }
        catch
        {
            // 自身更新检查失败不打扰用户
        }
    }

    private void OpenAppRelease_Click(object sender, RoutedEventArgs e)
    {
        if (_appUpdate is null)
        {
            return;
        }

        try
        {
            ExternalLinks.Open(_appUpdate.PageUrl);
        }
        catch
        {
            // 打开失败就算了
        }

        AppUpdateBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>下载新版本并自动替换（绿色版解压覆盖；安装版调用安装程序）。</summary>
    private async void UpdateNow_Click(object sender, RoutedEventArgs e)
    {
        if (_appUpdate is null)
        {
            return;
        }

        UpdateNowButton.IsEnabled = false;
        OpenReleaseButton.IsEnabled = false;
        SkipVersionButton.IsEnabled = false;

        try
        {
            var progress = new InlineProgress<string>(
                text => AppUpdateText.Text = text,
                Dispatcher);

            var result = await AppSelfUpdater.ApplyAsync(
                _appUpdate,
                AppUpdateService.Distribution,
                progress);

            AppUpdateText.Text = result.Message;

            if (result.ShouldExit)
            {
                await Task.Delay(1500);

                // 退出程序，把"替换文件"交给更新脚本 / 安装程序
                Application.Current.Shutdown();
                return;
            }
        }
        finally
        {
            UpdateNowButton.IsEnabled = true;
            OpenReleaseButton.IsEnabled = true;
            SkipVersionButton.IsEnabled = true;
        }
    }

    private void SkipAppVersion_Click(object sender, RoutedEventArgs e)
    {
        if (_appUpdate is not null)
        {
            AppServices.Settings.Settings.SkippedAppVersion = _appUpdate.Version;
            AppServices.Settings.Save();
        }

        AppUpdateBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 内核更新提示：只认站长在 ATL 上标注的「最新版本」，比已部署的新时才显示。
    /// 内置内核可能已经跟到上游最新版，但站长还没标为最新（例如 0.34.0 有问题时），
    /// 所以不能用「内置版本」去催用户升级；站点连不上时不提示。
    /// </summary>
    private void RefreshKernelUpdateBar()
    {
        try
        {
            if (GetKernelState() is not { } state)
            {
                KernelUpdateBar.Visibility = Visibility.Collapsed;
                return;
            }

            ApplyKernelUpdateBar(state.Deployed);
        }
        catch
        {
            // 读不到就当作没有更新，不影响使用
            KernelUpdateBar.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>联网取 ATL 标注的「最新版本」，再看要不要显示提示条。</summary>
    private async Task CheckKernelUpdateOnlineAsync()
    {
        if (DateTime.UtcNow - _kernelOnlineCheckedAt < TimeSpan.FromMinutes(10))
        {
            return;
        }

        _kernelOnlineCheckedAt = DateTime.UtcNow;

        try
        {
            if (GetKernelState() is not { } state)
            {
                return;
            }

            var client = AppServices.CreateApiClient();
            if (client is null)
            {
                _kernelRecommendation = null;
                KernelUpdateBar.Visibility = Visibility.Collapsed;
                return;
            }

            _kernelRecommendation = await new KernelBootstrapper(state.Loader).GetRecommendationAsync(client);
            ApplyKernelUpdateBar(state.Deployed);
        }
        catch
        {
            // 联网检查失败：保持现状，不打扰用户
        }
    }

    /// <summary>把已部署的加载器和它的版本读出来；没装加载器时返回 null（不提示）。</summary>
    private (KernelService Kernel, LoaderService Loader, string Deployed)? GetKernelState()
    {
        var gamePath = AppServices.Settings.Settings.GamePath;
        if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath))
        {
            return null;
        }

        var loader = new LoaderService(gamePath);
        var kernel = new KernelService(loader);
        var deployed = kernel.GetDeployedVersion();
        return deployed is null ? null : (kernel, loader, deployed);
    }

    private void ApplyKernelUpdateBar(string deployedVersion)
    {
        // UMM 环境页自己有更醒目的提示，那里不重复显示
        if ((RootNavigation.SelectedItem as INavigationViewItem)?.TargetPageType == typeof(LoaderPage))
        {
            KernelUpdateBar.Visibility = Visibility.Collapsed;
            return;
        }

        if (_kernelRecommendation is not { FromSite: true } recommendation ||
            KernelService.CompareVersions(recommendation.Version, deployedVersion) <= 0 ||
            string.Equals(
                AppServices.Settings.Settings.SkippedKernelVersion,
                recommendation.Version,
                StringComparison.OrdinalIgnoreCase))
        {
            KernelUpdateBar.Visibility = Visibility.Collapsed;
            return;
        }

        _kernelUpdateVersion = recommendation.Version;
        KernelUpdateText.Text =
            $"UMM 内核有新版本 v{KernelService.ToDisplayVersion(recommendation.Version)}"
            + $"（当前 v{KernelService.ToDisplayVersion(deployedVersion)}）"
            + $"　·　来源：{AppServices.SiteDisplayName}　·　更新后重启游戏生效";
        KernelUpdateBar.Visibility = Visibility.Visible;
    }

    private void OpenKernelPage_Click(object sender, RoutedEventArgs e)
    {
        RootNavigation.Navigate(typeof(LoaderPage), null);
    }

    private void SkipKernelVersion_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_kernelUpdateVersion))
        {
            AppServices.Settings.Settings.SkippedKernelVersion = _kernelUpdateVersion;
            AppServices.Settings.Save();
        }

        KernelUpdateBar.Visibility = Visibility.Collapsed;
    }

    private async Task RunStartupUpdateCheckAsync()
    {
        try
        {
            var gamePath = AppServices.Settings.Settings.GamePath;
            if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath))
            {
                return;
            }

            var mods = new ModService(gamePath).Scan();
            if (mods.Count == 0)
            {
                return;
            }

            await AppServices.Updates.CheckAllAsync(mods);
        }
        catch
        {
            // 启动检查失败不影响使用
        }
    }

    private void OnUpdatesChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(UpdateBadge);
            return;
        }

        UpdateBadge();
    }

    private void UpdateBadge()
    {
        var count = AppServices.Updates.UpdatableCount;

        InstalledNavItem.InfoBadge = count > 0
            ? new InfoBadge { Value = count.ToString(), Severity = InfoBadgeSeverity.Attention }
            : null;
    }

    private void RootNavigation_SelectionChanged(NavigationView sender, RoutedEventArgs args)
    {
        if (sender.SelectedItem is INavigationViewItem item && item.TargetPageType is { } pageType)
        {
            // 切页会同步构造目标页面（页面构造 / Loaded 里的同步工作会直接卡住切换动画），
            // 记一笔耗时，方便判断"顿一下"是不是页面初始化导致的。
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            sender.Navigate(pageType, null);
            AppPaths.AppendDebugLog($"[perf] 导航 -> {pageType.Name} {stopwatch.ElapsedMilliseconds}ms");

            AppServices.Settings.Settings.LastPage = pageType.Name;
            AppServices.Settings.Save();

            // 顶部内核提示只在本页之外显示：UMM 环境页自己有更醒目的更新提示，避免重复
            if (pageType == typeof(LoaderPage))
            {
                KernelUpdateBar.Visibility = Visibility.Collapsed;
            }
            else
            {
                RefreshKernelUpdateBar();
                _ = CheckKernelUpdateOnlineAsync();
            }
        }
    }

    /// <summary>
    /// 安装 / 更新 / 卸载还没写完时，用户误关窗口会留下半个 Mod 或半个加载器。
    /// 这里先确认一次；默认选"否"，让操作继续跑完。
    /// </summary>
    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!CriticalWork.IsActive)
        {
            return;
        }

        var answer = System.Windows.MessageBox.Show(
            $"Aurora 正在{CriticalWork.Description}。\n\n"
            + "现在关闭可能会中断写入，游戏目录里可能留下不完整的文件。\n\n"
            + "确定要退出吗？",
            "操作尚未完成",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No);

        if (answer != System.Windows.MessageBoxResult.Yes)
        {
            e.Cancel = true;
            AppPaths.AppendDebugLog($"[close] 已阻止退出：{CriticalWork.Description}");
            return;
        }

        AppPaths.AppendDebugLog($"[close] 关键操作进行中，用户仍选择退出：{CriticalWork.Description}");
    }
}
