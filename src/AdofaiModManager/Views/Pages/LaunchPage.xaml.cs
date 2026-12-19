using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AdofaiModManager.Services;

namespace AdofaiModManager.Views.Pages;

public partial class LaunchPage : Page
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private MainWindow Shell => (MainWindow)Window.GetWindow(this);
    private LoaderService? _loader;
    private int _generation;
    private bool _steam;
    private UpdateCenter? _checking;
    private bool _starting;
    private long _pendingUntil;

    private bool _syncing;

    private void InstanceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || Instances.SelectedItem is not Models.GameInstance item || item == AppServices.Instances.Active) return;
        if (AppServices.InstanceBusy || _starting || !InstanceCatalog.Valid(item.Path))
        {
            _syncing = true;
            Instances.SelectedItem = AppServices.Instances.Active;
            _syncing = false;
            Feedback.Text = AppServices.InstanceBusy || _starting ? "请等待当前操作完成" : "路径无效，请到版本管理重新定位";
            return;
        }
        AppServices.Instances.Activate(item);
        AppServices.SaveInstance(true);
        LoadState(this, new RoutedEventArgs());
    }

    public LaunchPage()
    {
        InitializeComponent();
        SizeChanged += (_, _) => Hero.Height = Math.Max(288, ActualHeight - 290);
        Loaded += LoadState;
        RefreshBackground();
        Loaded += async (_, _) =>
        {
            LaunchBackground.Changed += RefreshBackground;
            await LaunchBackground.InitializeAsync();
            RefreshBackground();
        };
        Unloaded += (_, _) => LaunchBackground.Changed -= RefreshBackground;
        Unloaded += (_, _) => { ++_generation; _timer.Stop(); };
        _timer.Tick += async (_, _) =>
        {
            var generation = _generation;
            _timer.Stop();
            var running = await Task.Run(SteamGameLocator.IsGameRunning);
            if (generation != _generation) return;
            ShowRunning(running);
            _timer.Start();
        };
    }

    private void RefreshBackground()
    {
        Hero.Background = LaunchBackground.Current;
        Shade.Visibility = LaunchBackground.IsCustom ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void LoadState(object sender, RoutedEventArgs e)
    {
        var generation = ++_generation;
        _timer.Stop();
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
                LaunchText.Text = "去设置";
                Launch.IsEnabled = true;
                return;
            }

            var state = await Task.Run(() => (SteamGameLocator.IsGameRunning(), IsSteamInstall(loader.GamePath)));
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
            var count = await Task.Run(() => new ModService(loader.GamePath).Scan().Count);
            if (generation == _generation) Mods.Text = count.ToString();
        }
        catch (Exception ex)
        {
            if (generation != _generation) return;
            Feedback.Text = $"读取失败：{ex.Message}";
            if (_loader == null) { LaunchText.Text = "去设置"; Launch.IsEnabled = true; }
        }
    }

    internal static bool IsSteamInstall(string path)
    {
        try
        {
            var candidates = AppServices.GameLocator.FindCandidates().Where(p =>
                File.Exists(Path.Combine(p, "..", "..", $"appmanifest_{SteamGameLocator.AppId}.acf"))).ToList();
            return candidates.Count == 1 && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)),
                Path.GetFullPath(candidates[0]), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    internal void RefreshUpdates() => Updates.Text = _loader == null ? "—" : AppServices.Updates.HasChecked
        ? AppServices.Updates.UpdatableCount.ToString() : "尚未检查";

    private void ShowRunning(bool running)
    {
        if (running) _pendingUntil = 0;
        bool pending = _starting || Environment.TickCount64 < _pendingUntil;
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
        if (_loader is not { } loader) { Shell.Navigate(nameof(SettingsPage)); return; }
        var steam = _steam;
        using var lease = AppServices.HoldInstance();
        _starting = true;
        ShowRunning(false);
        try
        {
            await Task.Run(() =>
            {
                if (SteamGameLocator.IsGameRunning()) return;
                if (!File.Exists(loader.ExecutablePath)) throw new FileNotFoundException("找不到游戏主程序");
                if (steam && !IsSteamInstall(loader.GamePath)) throw new IOException("Steam 安装位置已变化，请重新选择游戏目录");
                if (steam) loader.LaunchGame(); else loader.LaunchGameDirectly();
            });
            _pendingUntil = Environment.TickCount64 + 12000;
        }
        catch (Exception ex) { Feedback.Text = $"启动失败：{ex.Message}"; }
        finally { _starting = false; if (_loader == loader) ShowRunning(false); }
    }

    private void Folder_Click(object sender, RoutedEventArgs e)
    {
        try { if (_loader != null) Process.Start(new ProcessStartInfo(_loader.GamePath) { UseShellExecute = true }); }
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
        if (generation == _generation) Feedback.Text = result;
        Check.Content = "检查更新";
        Check.IsEnabled = _loader != null;
    }
}
