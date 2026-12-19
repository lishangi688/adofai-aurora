using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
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
    private bool _checking;
    private bool _starting;
    private long _pendingUntil;

    // UI 偏好独立存放，等多实例接入后迁入实例配置。
    private static readonly string Preference = Path.Combine(AppPaths.DataDirectory, "launch-mode.txt");

    public LaunchPage()
    {
        InitializeComponent();
        SizeChanged += (_, _) => Hero.Height = Math.Max(288, ActualHeight - 290);
        Loaded += LoadState;
        Loaded += (_, _) =>
        {
            _window = Shell;
            _window.StateChanged += SyncOrbit;
            _window.Activated += SyncOrbit;
            _window.Deactivated += SyncOrbit;
            SyncOrbit(null, EventArgs.Empty);
        };
        Unloaded += (_, _) =>
        {
            if (_window == null) return;
            _window.StateChanged -= SyncOrbit;
            _window.Activated -= SyncOrbit;
            _window.Deactivated -= SyncOrbit;
            _window = null;
            SyncOrbit(null, EventArgs.Empty);
        };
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

    private Window? _window;

    private void SyncOrbit(object? sender, EventArgs e)
    {
        var angle = Orbit.Angle;
        Orbit.BeginAnimation(RotateTransform.AngleProperty, null);
        Orbit.Angle = angle % 360;
        if (_window is not { IsActive: true } || _window.WindowState == WindowState.Minimized ||
            !SystemParameters.ClientAreaAnimation) return;

        var turn = new DoubleAnimation(Orbit.Angle, Orbit.Angle + 360, TimeSpan.FromSeconds(32))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        };
        Timeline.SetDesiredFrameRate(turn, 30);
        Orbit.BeginAnimation(RotateTransform.AngleProperty, turn);
    }

    private async void LoadState(object sender, RoutedEventArgs e)
    {
        var generation = ++_generation;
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

            var state = await Task.Run(() => (SteamGameLocator.IsGameRunning(), IsSteamInstall(loader.GamePath), ReadSteamPreference()));
            if (generation != _generation) return;
            _loader = loader;
            Instance.Text = Path.GetFileName(Path.TrimEndingDirectorySeparator(loader.GamePath));
            Folder.IsEnabled = true;
            Check.IsEnabled = !_checking;
            ShowRunning(state.Item1);
            _timer.Start();
            SetMode(state.Item2 && state.Item3, state.Item2);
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

    private static bool IsSteamInstall(string path)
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

    private static bool ReadSteamPreference()
    {
        try { return !File.Exists(Preference) || File.ReadAllText(Preference) != "Direct"; }
        catch { return true; }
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

    private async Task RememberAsync(bool steam)
    {
        SetMode(steam, true);
        Mode.IsEnabled = false;
        var generation = _generation;
        try { await File.WriteAllTextAsync(Preference, steam ? "Steam" : "Direct"); }
        catch { Feedback.Text = "无法保存启动方式"; }
        finally { if (generation == _generation) Mode.IsEnabled = true; }
    }

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        Mode.ContextMenu.PlacementTarget = Mode;
        Mode.ContextMenu.IsOpen = true;
    }

    private async void Steam_Click(object sender, RoutedEventArgs e) => await RememberAsync(true);
    private async void Direct_Click(object sender, RoutedEventArgs e) => await RememberAsync(false);
    private void Mods_Click(object sender, RoutedEventArgs e) => Shell.Navigate(nameof(InstalledModsPage));
    private void Loader_Click(object sender, RoutedEventArgs e) => Shell.Navigate(nameof(LoaderPage));

    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        if (_loader is not { } loader) { Shell.Navigate(nameof(SettingsPage)); return; }
        var steam = _steam;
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
        _checking = true;
        Check.IsEnabled = false;
        Check.Content = "正在检查…";
        var generation = _generation;
        var result = await Shell.CheckModsAsync(true);
        if (generation == _generation) Feedback.Text = result;
        Check.Content = "检查更新";
        _checking = false;
        Check.IsEnabled = _loader != null;
    }
}
