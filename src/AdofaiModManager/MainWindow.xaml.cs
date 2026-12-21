using System.Runtime.InteropServices;
using AdofaiModManager.Services;
using AdofaiModManager.Views;
using AdofaiModManager.Views.Dialogs;
using AdofaiModManager.Views.Pages;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using WinRT.Interop;

namespace AdofaiModManager;

public sealed partial class MainWindow : Window
{
    private readonly Dictionary<string, Page> _pages = [];
    private readonly DispatcherQueue _ui;
    private bool _closingConfirmed;
    private bool _closed;
    private int _badgePending;

    public MainWindow()
    {
        InitializeComponent();
        _ui = DispatcherQueue;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleStrip);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico"));
        VersionLabel.Text = $"v{AppUpdateService.CurrentVersion}";
        ThemeService.Apply(AppServices.Settings.Settings.Theme, this);
        Root.ActualThemeChanged += (_, _) => ThemeService.UpdateCaption(this, Root.ActualTheme);
        SetInitialBounds();

        AppServices.Updates.Changed += OnUpdatesChanged;
        AppServices.InstanceChanged += OnInstanceChanged;
        AppWindow.Closing += Window_Closing;
        Closed += (_, _) =>
        {
            _closed = true;
            AppServices.Updates.Changed -= OnUpdatesChanged;
            AppServices.InstanceChanged -= OnInstanceChanged;
        };
        Root.Loaded += MainWindow_Loaded;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint handle);

    private void SetInitialBounds()
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var scale = GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96d;
        var width = Math.Min((int)(1200 * scale), area.Width);
        var height = Math.Min((int)(780 * scale), area.Height);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Math.Min((int)(920 * scale), area.Width);
            presenter.PreferredMinimumHeight = Math.Min((int)(620 * scale), area.Height);
        }
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2, width, height));
    }

    private void Root_KeyDown(object sender, KeyRoutedEventArgs e) => NavigationKeys.SuppressAltFocusCue(sender, e);

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= MainWindow_Loaded;
        Rail.SelectedItem = HomeNav;
        if (!AppServices.Settings.Settings.HasCompletedSetup)
        {
            var wizard = new FirstRunWizard();
            await DialogHost.ShowAsync(Root, wizard);
            wizard.CompleteInitialSetup();
            RefreshLaunchPage();
        }
        if (_closed) return;
#if DEBUG
        // 调试用：AURORA_PREVIEW_FILE_CHOICE=1 启动时直接打开「多文件选择」窗口看样式
        if (Environment.GetEnvironmentVariable("AURORA_PREVIEW_FILE_CHOICE") == "1")
        {
            await Task.Delay(700);
            await ModFileChoiceDialog.ShowPreviewAsync(Root);
            return;
        }
#endif

        if (AppServices.Settings.Settings.CheckUpdatesOnStartup)
        {
            // 先查 Aurora 自身（GitHub + 资源站，通常两秒内出结果），提示条能立刻出现；
            // 再查已安装 mod 的更新 —— 那一步要跑各个来源，慢的时候要几十秒。
            await RunStartupAppUpdateCheckAsync();
            if (!_closed && !AppServices.Updates.HasChecked) await CheckModsAsync(false);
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
        catch (Exception ex)
        {
            AppPaths.AppendDebugLog($"检查 Aurora 更新失败：{ex.Message}");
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
        catch (Exception ex)
        {
            AppUpdateText.Text = $"无法打开发布页：{ex.Message}";
            return;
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
                _ui);

            var result = await AppSelfUpdater.ApplyAsync(
                _appUpdate,
                AppUpdateService.Distribution,
                progress);

            AppUpdateText.Text = result.Message;

            if (result.ShouldExit)
            {
                await Task.Delay(1500);

                // 退出程序，把"替换文件"交给更新脚本 / 安装程序
                Close();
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
        catch (Exception ex)
        {
            AppPaths.AppendDebugLog($"读取内核版本失败：{ex.Message}");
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
            var context = AppServices.Updates;
            if (await Task.Run(GetKernelState) is not { } state || context != AppServices.Updates)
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

            var recommendation = await new KernelBootstrapper(state.Loader).GetRecommendationAsync(client);
            if (context != AppServices.Updates || _closed) return;
            _kernelRecommendation = recommendation;
            await RefreshKernelUpdateBarAsync();
        }
        catch (Exception ex)
        {
            AppPaths.AppendDebugLog($"检查内核更新失败：{ex.Message}");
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
        if (ReferenceEquals(Rail.SelectedItem, LoaderNav))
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
        Navigate(nameof(LoaderPage));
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

    private Task<string>? _check;

    internal Task<string> CheckModsAsync(bool manual) => _check is { IsCompleted: false }
        ? _check : _check = RunCheckAsync(manual);

    private async Task<string> RunCheckAsync(bool manual)
    {
        try
        {
            var gamePath = AppServices.Settings.Settings.GamePath;
            if (string.IsNullOrWhiteSpace(gamePath))
            {
                return "请先选择游戏目录";
            }

            var updates = AppServices.Updates;
            if (!InstanceCatalog.Valid(gamePath)) return "请先重新定位游戏目录";
            var mods = await Task.Run(() => new ModService(gamePath).Scan());
            if (updates != AppServices.Updates) return "游戏目录已更改";
            // 空列表也需要提交，否则从外部移除最后一个 Mod 后首页仍会显示旧角标。
            await updates.CheckAllAsync(mods, forceRefresh: manual);
            if (updates != AppServices.Updates) return "游戏目录已更改";
            if (mods.Count == 0) return "尚未安装 Mod";
            var failed = mods.Count(m => updates.Get(m.UpdateKey)?.Success != true);
            return failed == 0 ? "检查完成" : $"{failed} 个 Mod 未能检查更新";
        }
        catch (Exception ex)
        {
            AppPaths.AppendDebugLog($"检查 Mod 更新失败：{ex.Message}");
            return "检查失败，请稍后重试";
        }
    }

    private void OnInstanceChanged(UpdateCenter previous)
    {
        previous.Changed -= OnUpdatesChanged;
        AppServices.Updates.Changed += OnUpdatesChanged;
        _check = null;
        // 游戏实例切换后不能重用旧列表中的路径、更新状态和下载目标。
        _pages.Remove(nameof(InstalledModsPage));
        _pages.Remove(nameof(FavoritesPage));
        _pages.Remove(nameof(OnlineModsPage));
        _pages.Remove(nameof(LoaderPage));
        _kernelOnlineCheckedAt = DateTime.MinValue;
        _kernelRecommendation = null;
        KernelUpdateBar.Visibility = Visibility.Collapsed;
        UpdateBadge();
        if (Host.Content is LaunchPage) _ = CheckKernelUpdateOnlineAsync();
    }

    private void OnUpdatesChanged()
    {
        if (Interlocked.Exchange(ref _badgePending, 1) == 0)
            _ui.TryEnqueue(DispatcherQueuePriority.Low, UpdateBadge);
    }

    private void UpdateBadge()
    {
        Interlocked.Exchange(ref _badgePending, 0);
        var count = AppServices.Updates.UpdatableCount;
        Badge.Value = count;
        Badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Host.Content is LaunchPage home) home.RefreshUpdates();
    }

    internal void RefreshLaunchPage()
    {
        if (!_closed && Host.Content is LaunchPage launch) launch.Reload();
    }

    internal void Navigate(string name)
    {
        Rail.SelectedItem = Rail.MenuItems.Concat(Rail.FooterMenuItems)
            .OfType<NavigationViewItem>().FirstOrDefault(item => item.Tag as string == name) ?? HomeNav;
    }

    private void Rail_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem { Tag: string name }) return;
        if (!_pages.TryGetValue(name, out var page))
        {
            page = name switch
            {
                nameof(InstancesPage) => new InstancesPage(),
                nameof(OnlineModsPage) => new OnlineModsPage(),
                nameof(InstalledModsPage) => new InstalledModsPage(),
                nameof(FavoritesPage) => new FavoritesPage(),
                nameof(LoaderPage) => new LoaderPage(),
                nameof(SettingsPage) => new SettingsPage(),
                _ => new LaunchPage()
            };
            _pages.Add(name, page);
        }

        Host.Content = page;
        if (page is LoaderPage)
        {
            KernelUpdateBar.Visibility = Visibility.Collapsed;
            return;
        }
        if (_kernelRecommendation != null) _ = RefreshKernelUpdateBarAsync();
        _ = CheckKernelUpdateOnlineAsync();
    }

    private async void Window_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closingConfirmed) return;
        if (DialogHost.Active is { } dialog)
        {
            // 关闭按钮优先作用于当前模态对话框。向导执行关键写入时会阻止自己被关闭。
            args.Cancel = true;
            dialog.Hide();
            return;
        }
        if (!CriticalWork.IsActive) return;

        // AppWindow 的关闭事件没有延迟对象，必须在第一个 await 前取消这次关闭。
        args.Cancel = true;
        var description = CriticalWork.Description;
        if (await ConfirmDialog.ConfirmAsync(Root, "操作尚未完成",
            $"Aurora 正在{description}。\\n\\n现在关闭可能会中断写入，游戏目录里可能留下不完整的文件。", "仍然退出"))
        {
            _closingConfirmed = true;
            AppPaths.AppendDebugLog($"[close] 用户确认退出：{description}");
            Close();
        }
        else AppPaths.AppendDebugLog($"[close] 已阻止退出：{description}");
    }
}
