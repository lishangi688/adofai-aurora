using System.ComponentModel;
using System.IO;
using System.Windows;
using AdofaiModManager.Views;
using System.Windows.Threading;
using Page = System.Windows.Controls.Page;
using RadioButton = System.Windows.Controls.RadioButton;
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
        KeyDown += NavigationKeys.SuppressAltFocusCue;
        var work = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, work.Width);
        MinHeight = Math.Min(MinHeight, work.Height);
        Width = Math.Min(Width, work.Width);
        Height = Math.Min(Height, work.Height);
        Viewport.SizeChanged += (_, _) =>
        {
            var scale = WindowLayout.Scale(Viewport.ActualWidth, Viewport.ActualHeight);
            if (scale != Shell.LayoutTransform.Value.M11)
                Shell.LayoutTransform = new System.Windows.Media.ScaleTransform(scale, scale);
        };

        VersionLabel.Text = $"v{AppUpdateService.CurrentVersion}";
        Register<LaunchPage>(HomeNav);
        Register<InstancesPage>(InstancesNav);
        Register<OnlineModsPage>(OnlineNav);
        Register<InstalledModsPage>(InstalledNav);
        Register<FavoritesPage>(FavoritesNav);
        Register<LoaderPage>(LoaderNav);
        Register<SettingsPage>(SettingsNav);
        NavigationKeys.Attach(Rail, System.Windows.Controls.Orientation.Vertical,
            HomeNav, InstancesNav, OnlineNav, InstalledNav, FavoritesNav, LoaderNav, SettingsNav);
        Rail.SizeChanged += (_, _) =>
        {
            // 小窗口也要给侧栏底部的进度留出空间，保持导航按钮的点击范围。
            var compact = Rail.ActualHeight < 680;
            RailBrand.Margin = new Thickness(23, 38, 0, compact ? 10 : 32);
            ModsHeading.Margin = EnvironmentHeading.Margin = new Thickness(28, compact ? 10 : 28, 0, 8);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_currentItem != null) AuroraMotion.Select(Rail, Indicator, _currentItem, false);
            });
        };

        AppServices.Updates.Changed += OnUpdatesChanged;
        AppServices.Updates.LocalModsChanged += RefreshLocalMods;
        AppServices.InstanceChanged += OnInstanceChanged;
        Closed += (_, _) =>
        {
            AppServices.Updates.Changed -= OnUpdatesChanged;
            AppServices.Updates.LocalModsChanged -= RefreshLocalMods;
            _checkCancellation?.Cancel();
            AppServices.InstanceChanged -= OnInstanceChanged;
        };
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;

        HomeNav.IsChecked = true;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

#if DEBUG
        // 调试用：AURORA_PREVIEW_FILE_CHOICE=1 启动时直接打开「多文件选择」窗口看样式
        if (Environment.GetEnvironmentVariable("AURORA_PREVIEW_FILE_CHOICE") == "1")
        {
            await Task.Delay(700);
            Views.Dialogs.ModFileChoiceDialog.ShowPreview(this);
            return;
        }
#endif

        if (AppServices.Settings.Settings.CheckUpdatesOnStartup)
        {
            // 先查 Aurora 自身（GitHub + 资源站，通常两秒内出结果），提示条能立刻出现；
            // 再查已安装 mod 的更新 —— 那一步要跑各个来源，慢的时候要几十秒。
            await RunStartupAppUpdateCheckAsync();
            if (!AppServices.Updates.HasChecked) await CheckModsAsync(false);
        }
    }

    private AppUpdateInfo? _appUpdate;
    private int _appCheckRevision;

    internal void ResetAppUpdateBar()
    {
        _appCheckRevision++;
        _appUpdate = null;
        // 保留用户已确认的下载进度，移除尚未开始的旧来源提示。
        if (UpdateNowButton.IsEnabled) AppUpdateBar.Visibility = Visibility.Collapsed;
    }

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
            var revision = _appCheckRevision;
            var info = await AppUpdateService.CheckAsync();
            if (revision != _appCheckRevision) return;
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
            UpdateNowButton.Visibility = string.IsNullOrWhiteSpace(info.UrlFor(AppUpdateService.Distribution))
                ? Visibility.Collapsed : Visibility.Visible;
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
            var progress = ProgressDisplay.Start(AppUpdateProgress, text => AppUpdateText.Text = text, "正在准备更新…");

            var result = await AppSelfUpdater.ApplyAsync(
                _appUpdate,
                AppUpdateService.Distribution,
                progress);

            AppUpdateText.Text = result.Message;
            ProgressDisplay.Finish(AppUpdateProgress);

            if (result.ShouldExit)
            {
                Application.Current.Shutdown();
                return;
            }
        }
        finally
        {
            UpdateNowButton.IsEnabled = true;
            OpenReleaseButton.IsEnabled = true;
            SkipVersionButton.IsEnabled = true;
            if (_appUpdate is null) AppUpdateBar.Visibility = Visibility.Collapsed;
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
    private async Task RefreshKernelUpdateBarAsync()
    {
        try
        {
            var path = AppServices.Settings.Settings.GamePath;
            var state = await Task.Run(GetKernelState);
            if (path != AppServices.Settings.Settings.GamePath) return;
            if (state is null)
            {
                KernelUpdateBar.Visibility = Visibility.Collapsed;
                return;
            }

            ApplyKernelUpdateBar(state.Value.Deployed);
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
            if (await Task.Run(GetKernelState) is not { } state)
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
            await RefreshKernelUpdateBarAsync();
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
        if (LoaderNav.IsChecked == true)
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
        LoaderNav.IsChecked = true;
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

    private Task<(bool Success, string Message)>? _check;

    private CancellationTokenSource? _checkCancellation;

    internal Task<(bool Success, string Message)> CheckModsAsync(bool manual)
    {
        if (_check is { IsCompleted: false } && _checkCancellation is { IsCancellationRequested: false }) return _check;
        _checkCancellation = new CancellationTokenSource();
        return _check = RunCheckAsync(manual, _checkCancellation);
    }

    private async Task<(bool Success, string Message)> RunCheckAsync(bool manual, CancellationTokenSource cancellation)
    {
        var updates = AppServices.Updates;
        var ct = cancellation.Token;
        updates.Invalidated += cancellation.Cancel;
        try
        {
            var gamePath = AppServices.Settings.Settings.GamePath;
            if (string.IsNullOrWhiteSpace(gamePath))
            {
                return (false, "请先选择游戏目录");
            }

            if (!InstanceCatalog.Valid(gamePath)) return (false, "请先重新定位游戏目录");
            var progress = new InlineProgress<ModCheckProgress>(step =>
            {
                if (ct.IsCancellationRequested || cancellation != _checkCancellation || updates != AppServices.Updates) return;
                CheckPanel.Visibility = Visibility.Visible;
                ProgressDisplay.Show(CheckProgress, step.Total == 0 ? null : step.Completed, step.Total);
                CheckLabel.Text = step.Total == 0 ? step.Message : $"检查更新  {step.Completed} / {step.Total}";
                CheckPanel.ToolTip = step.Completed > 0 ? $"已检查：{step.Message}" : step.Message;
            }, Dispatcher);
            progress.Report(new("正在扫描本地 Mod…"));
            var revision = updates.Revision;
            var mods = await Task.Run(() => new ModService(gamePath).Scan());
            if (updates != AppServices.Updates) return (false, "游戏目录已更改");
            // 空列表也需要提交，否则从外部移除最后一个 Mod 后首页仍会显示旧角标。
            if (revision != updates.Revision || !await updates.CheckAllAsync(mods, progress, ct, forceRefresh: manual))
                return (false, "更新来源或本地 Mod 已改变，请重新检查。");
            if (updates != AppServices.Updates) return (false, "游戏目录已更改");
            if (mods.Count == 0) return (true, "尚未安装 Mod");
            var failed = mods.Count(m => updates.Get(m.UpdateKey)?.Success != true);
            var summary = $"已检查 {mods.Count} 个 Mod，{updates.UpdatableCount} 个可更新";
            return (failed == 0, failed == 0 ? summary : $"{summary}，{failed} 个检查失败");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, updates != AppServices.Updates ? "游戏目录已更改" : "更新来源或本地 Mod 已改变，请重新检查。");
        }
        catch
        {
            return (false, "检查失败，请稍后重试");
        }
        finally
        {
            updates.Invalidated -= cancellation.Cancel;
            if (_checkCancellation == cancellation)
            {
                _checkCancellation = null;
                HideCheckProgress();
            }
            cancellation.Dispose();
        }
    }

    private void HideCheckProgress()
    {
        CheckPanel.Visibility = Visibility.Collapsed;
        ProgressDisplay.Finish(CheckProgress);
    }

    private void OnInstanceChanged(UpdateCenter previous)
    {
        previous.Changed -= OnUpdatesChanged;
        previous.LocalModsChanged -= RefreshLocalMods;
        AppServices.Updates.Changed += OnUpdatesChanged;
        AppServices.Updates.LocalModsChanged += RefreshLocalMods;
        _checkCancellation?.Cancel();
        _checkCancellation = null;
        _check = null;
        HideCheckProgress();
        DropStatus.IsOpen = false;
        KernelUpdateBar.Visibility = Visibility.Collapsed;
        UpdateBadge();
    }

    private void RefreshLocalMods()
    {
        switch (Host.Content)
        {
            case InstalledModsPage installed: installed.RefreshAfterInstall(); break;
            case LaunchPage home: home.RefreshAfterInstall(); break;
            case FavoritesPage favorites: favorites.RefreshAfterInstall(); break;
            case OnlineModsPage online: online.RefreshAfterInstall(); break;
        }
    }

    private void OnUpdatesChanged()
    {
        if (Interlocked.Exchange(ref _badgePending, 1) == 0)
            Dispatcher.InvokeAsync(UpdateBadge, DispatcherPriority.Background);
    }

    private void UpdateBadge()
    {
        Interlocked.Exchange(ref _badgePending, 0);
        var count = AppServices.Updates.UpdatableCount;
        Badge.Text = count > 0 ? count.ToString() : "";
        if (Host.Content is LaunchPage home) home.RefreshUpdates();
    }

    private int _badgePending;
    private readonly Dictionary<string, RadioButton> _routes = [];
    private RadioButton? _currentItem;
    private int _navigation;

    internal void Navigate(string name) => (_routes.GetValueOrDefault(name) ?? HomeNav).IsChecked = true;

    private void Register<T>(RadioButton item) where T : Page, new()
    {
        _routes.Add(typeof(T).Name, item);
        T? cached = null;
        UpdateCenter? context = null;
        item.Checked += async (_, _) =>
        {
            var request = ++_navigation;
            AuroraMotion.Select(Rail, Indicator, item, _currentItem != null);
            _currentItem = item;
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (request != _navigation || !IsLoaded) return;
            if (context != AppServices.Updates && item != HomeNav && item != InstancesNav && item != SettingsNav)
                cached = null;
            context = AppServices.Updates;
            cached ??= new T();
            if (Host.Content is Page previous && previous != cached)
            {
                await AuroraMotion.ExitAsync(previous);
                if (request != _navigation || !IsLoaded) return;
            }
            // 退场期间仍能在首页切换目录，不能显示切换前构造的页面。
            if (context != AppServices.Updates && item != HomeNav && item != InstancesNav && item != SettingsNav)
            {
                context = AppServices.Updates;
                cached = new T();
            }
            if (Host.Content == cached) AuroraMotion.Enter(cached, resume: true);
            else Host.Navigate(cached);
            if (item == LoaderNav) KernelUpdateBar.Visibility = Visibility.Collapsed;
            else if (_kernelRecommendation != null) _ = RefreshKernelUpdateBarAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (item.IsChecked == true && item != LoaderNav) _ = CheckKernelUpdateOnlineAsync();
        };
    }

    private void Host_Navigated(object sender, System.Windows.Navigation.NavigationEventArgs e)
    {
        while (Host.CanGoBack) Host.RemoveBackEntry();
        if (e.Content is Page page)
        {
            // Frame 会阻断 AllowDrop 的属性继承，OLE 只向鼠标下允许拖放的控件发送事件。
            page.AllowDrop = true;
            AuroraMotion.Enter(page);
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

        if (!Views.Dialogs.ConfirmDialog.ConfirmExit(this, CriticalWork.Description))
        {
            e.Cancel = true;
            AppPaths.AppendDebugLog($"[close] 已阻止退出：{CriticalWork.Description}");
            return;
        }

        AppPaths.AppendDebugLog($"[close] 关键操作进行中，用户仍选择退出：{CriticalWork.Description}");
    }
}
