using AdofaiModManager.Models;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AdofaiModManager.Services;

namespace AdofaiModManager.Views.Pages;

public partial class LaunchPage : Page
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly BackgroundPlayback _background;
    private MainWindow Shell => (MainWindow)Window.GetWindow(this);
    private LoaderService? _loader;
    private int _generation;
    private bool _steam;
    private UpdateCenter? _checking;

    private bool _syncing;

    private void InstanceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || Instances.SelectedItem is not Models.GameInstance item || item == AppServices.Instances.Active) return;
        if (AppServices.InstanceBusy || !InstanceCatalog.Valid(item.Path))
        {
            _syncing = true;
            Instances.SelectedItem = AppServices.Instances.Active;
            _syncing = false;
            Feedback.Text = AppServices.InstanceBusy ? "请等待当前操作完成" : "路径无效，请到版本管理重新定位";
            return;
        }
        AppServices.Instances.Activate(item);
        AppServices.SaveInstance(true);
        LoadState(this, new RoutedEventArgs());
    }

    public LaunchPage()
    {
        InitializeComponent();
        _background = new BackgroundPlayback(Hero);
        SizeChanged += (_, _) => Hero.Height = Math.Max(288, ActualHeight - 290);
        Loaded += (sender, e) =>
        {
            LaunchBackground.Changed += RefreshBackground;
            Shade.Visibility = LaunchBackground.IsCustom ? Visibility.Visible : Visibility.Collapsed;
            _ = LaunchBackground.InitializeAsync();
            LoadState(sender, e);
        };
        Unloaded += (_, _) =>
        {
            LaunchBackground.Changed -= RefreshBackground;
            ++_generation;
            _timer.Stop();
        };
        _timer.Tick += (_, _) => PollRunning();
    }

    private void RefreshBackground()
    {
        Shade.Visibility = LaunchBackground.IsCustom ? Visibility.Visible : Visibility.Collapsed;
        // 未配置目录时只为动态背景检查外部启动的游戏。背景可能在切回首页后才完成导入。
        if (IsLoaded && _loader == null && Launch.IsEnabled) PollRunning();
    }

    private async void PollRunning()
    {
        var generation = _generation;
        _timer.Stop();
        if (_loader == null && (LaunchBackground.Asset?.MotionPath == null || LaunchBackground.PlaybackFailed)) return;
        var running = await Task.Run(SteamGameLocator.IsGameRunning);
        if (generation != _generation) return;
        ShowRunning(running);
        _timer.Start();
    }

    internal void RefreshAfterInstall() => LoadState(this, new RoutedEventArgs());

    private async void LoadState(object sender, RoutedEventArgs e)
    {
        var generation = ++_generation;
        _timer.Stop();
        _background.Enabled = false;
        _syncing = true;
        Instances.ItemsSource = AppServices.Instances.Items.ToArray();
        Instances.SelectedItem = AppServices.Instances.Active;
        Instances.Visibility = Instances.Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _syncing = false;
        var path = AppServices.Settings.Settings.GamePath;
        _loader = null;
        Folder.IsEnabled = Launch.IsEnabled = Check.IsEnabled = false;
        Mode.Visibility = Visibility.Collapsed;
        Feedback.Text = "";
        Mods.Text = Kernel.Text = Updates.Text = "—";
        Instance.Text = path ?? "";
        Instance.ToolTip = path;
        GameVersion.Text = "正在读取游戏版本…";
        try
        {
            var loader = string.IsNullOrWhiteSpace(path) ? null : new LoaderService(path);
            if (loader == null || !await Task.Run(() => File.Exists(loader.ExecutablePath)))
            {
                if (generation != _generation) return;
                GameVersion.Text = loader == null ? "尚未设置游戏目录" : "找不到游戏主程序";
                LaunchText.Text = loader == null ? "去设置" : "重新定位";
                if (loader != null) Feedback.Text = "请在版本管理中重新定位当前实例，原记录已保留。";
                Launch.IsEnabled = true;
                PollRunning();
                return;
            }

            var state = await Task.Run(() => (SteamGameLocator.IsGameRunning(), GameLaunch.IsSteamInstall(loader.GamePath)));
            if (generation != _generation) return;
            _loader = loader;
            Instance.Text = AppServices.Instances.Active?.Name ?? Path.GetFileName(loader.GamePath);
            Folder.IsEnabled = true;
            Check.IsEnabled = _checking != AppServices.Updates;
            Check.Content = Check.IsEnabled ? "检查更新" : "正在检查…";
            ShowRunning(state.Item1);
            _timer.Start();
            SetMode(state.Item2 && AppServices.Instances.Active?.PreferSteam == true, state.Item2);
            RefreshUpdates();

            var details = await Task.Run(() => (AppServices.GameVersion, loader.Detect()));
            if (generation != _generation) return;
            GameVersion.Text = details.Item1 is { } version ? $"游戏版本   {version}" : "游戏版本未知";
            var status = details.Item2;
            Kernel.Text = status.IsInstalled ? status.LoaderVersion is { } v ? KernelService.ToDisplayVersion(v) : "已安装"
                : status.IsPartial ? "去修复 ›" : "去安装 ›";
            Feedback.Text = status.IsInstalled ? "" : status.IsPartial ? "加载器不完整" : "加载器未安装";
            var mods = await Task.Run(() => new ModService(loader.GamePath).Scan());
            if (generation != _generation || loader.GamePath != AppServices.Settings.Settings.GamePath) return;
            AppServices.Updates.DiscardStaleResults(mods);
            Mods.Text = mods.Count.ToString();
        }
        catch (Exception ex)
        {
            if (generation != _generation) return;
            Feedback.Text = $"读取失败：{ex.Message}";
            if (_loader == null) { LaunchText.Text = "去设置"; Launch.IsEnabled = true; }
        }
    }

    internal void RefreshUpdates() => Updates.Text = _loader == null ? "—" : AppServices.Updates.HasChecked
        ? AppServices.Updates.UpdatableCount.ToString() : "尚未检查";

    private void ShowRunning(bool running)
    {
        bool pending = GameLaunch.IsPending(running);
        _background.Enabled = !running && !pending;
        if (_loader == null) return;
        Launch.IsEnabled = !running && !pending;
        LaunchText.Text = running ? "游戏运行中" : pending ? "正在启动" : "启动游戏";
    }

    private void SetMode(bool steam, bool available)
    {
        _steam = steam;
        Mode.Visibility = Visibility.Visible;
        Mode.IsEnabled = available;
        ModeText.Text = steam ? "Steam 启动" : "直接启动";
        Mode.ToolTip = available ? "选择启动方式" : "未确认此目录为 Steam 安装目录，仅可直接启动";
        ToolTipService.SetShowOnDisabled(Mode, true);
    }

    private void Remember(bool steam)
    {
        if (AppServices.Instances.Active is not { } active) return;
        active.PreferSteam = steam;
        AppServices.Settings.Save();
        SetMode(steam, true);
    }

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        Mode.ContextMenu.PlacementTarget = Mode;
        Mode.ContextMenu.IsOpen = true;
    }

    private void Steam_Click(object sender, RoutedEventArgs e) => Remember(true);
    private void Direct_Click(object sender, RoutedEventArgs e) => Remember(false);
    private void Mods_Click(object sender, RoutedEventArgs e) => Shell.Navigate(nameof(InstalledModsPage));
    private void Loader_Click(object sender, RoutedEventArgs e) => Shell.Navigate(nameof(LoaderPage));

    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        if (_loader is not { } loader)
        {
            Shell.Navigate(AppServices.Instances.Active == null ? nameof(SettingsPage) : nameof(InstancesPage));
            return;
        }
        var running = false;
        try
        {
            var start = GameLaunch.StartAsync(loader, _steam);
            ShowRunning(false);
            running = !await start;
        }
        catch (Exception ex) { Feedback.Text = $"启动失败：{ex.Message}"; }
        finally { if (_loader == loader) ShowRunning(running); }
    }

    private void Folder_Click(object sender, RoutedEventArgs e)
    {
        try { if (_loader != null) PathToExplorer.Open(_loader.GamePath); }
        catch (Exception ex) { Feedback.Text = ex.Message; }
    }

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        var context = _checking = AppServices.Updates;
        Check.IsEnabled = false;
        Check.Content = "正在检查…";
        var generation = _generation;
        var result = await Shell.CheckModsAsync(true);
        if (_checking != context) return;
        _checking = null;
        if (context != AppServices.Updates) return;
        if (generation == _generation) Feedback.Text = result.Message;
        Check.Content = "检查更新";
        Check.IsEnabled = _loader != null;
    }
}
