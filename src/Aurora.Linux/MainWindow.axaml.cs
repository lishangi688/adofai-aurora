using System.Diagnostics;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace AdofaiModManager.Linux;

internal sealed partial class MainWindow : Window
{
    private enum Tab { Home, Instances, Installed, Online, Favorites, Loader, Settings }

    private readonly Dictionary<Tab, Button> _tabs = [];
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _request;
    private LaunchArt? _art;
    private Button? _launch;
    private bool _previewRequested;
    private bool _canLaunch;
    private Tab _tab;
    private bool _writing;
    private bool _polling;
    private Task<IReadOnlyList<InstalledMod>>? _homeScan;
    private TextBlock? _installedCount;
    private TextBlock? _updateCount;
    private AppUpdateInfo? _release;
    private string? _recommendedKernel;
    private static AppSettings Config => AppServices.Settings.Settings;
    private static InstanceCatalog Catalog => AppServices.Instances;
    private static GameInstance? Game => Catalog.Active is { } active && InstanceCatalog.Valid(active.Path) ? active : null;

    public MainWindow()
    {
        InitializeComponent();
        Version.Text = $"Linux   /   {AppUpdateService.CurrentVersion}";
        AddTab(Tab.Home, "启动", "M5 3 L20 12 5 21 Z");
        AddTab(Tab.Instances, "版本管理", "M2 6 H10 L12 9 H22 V20 H2 Z M4 3 H11 L13 6 H21");
        AddTab(Tab.Installed, "已安装", "M3 6 L12 2 21 6 V18 L12 22 3 18 Z M3 6 L12 11 21 6 M12 11 V22");
        AddTab(Tab.Online, "在线 Mod", "M2 12 A10 10 0 1 1 22 12 A10 10 0 1 1 2 12 M2 12 H22 M12 2 Q3 12 12 22 Q21 12 12 2");
        AddTab(Tab.Favorites, "收藏", "M12 2 L15 9 22 9 17 14 18 21 12 17 6 21 7 14 2 9 9 9 Z");
        AddTab(Tab.Loader, "UMM 环境", "M5 5 H19 V19 H5 Z M9 9 H15 V15 H9 Z M9 2 V5 M15 2 V5 M9 19 V22 M15 19 V22 M2 9 H5 M2 15 H5 M19 9 H22 M19 15 H22");
        AddTab(Tab.Settings, "设置", "M2 6 H6 M10 6 H22 M2 12 H14 M18 12 H22 M2 18 H6 M10 18 H22 M6 4 H10 V8 H6 Z M14 10 H18 V14 H14 Z M6 16 H10 V20 H6 Z");

        Cancel.Click += (_, _) => _request?.Cancel();
        _poll.Tick += (_, _) => RefreshLaunchState();
        Opened += async (_, _) => await GuardAsync(async () =>
        {
            Navigate(Tab.Home);
            _poll.Start();
            if (Config.CheckUpdatesOnStartup && Config.HasCompletedSetup)
                await Task.WhenAll(CheckStartupVersionsAsync(), CheckModsAsync(false, initialScan: _homeScan));
        });
        Closing += (_, e) =>
        {
            if (!_writing && !CriticalWork.IsActive) return;
            e.Cancel = true;
            Report("正在写入游戏文件，请等待操作完成再退出。");
        };
        Closed += (_, _) =>
        {
            _poll.Stop();
            _request?.Cancel();
            _lifetime.Cancel();
            _art?.Dispose();
        };
    }

    private async Task CheckStartupVersionsAsync()
    {
        // 自动检查仅显示提示。下载、部署和回滚都需要用户明确选择，离线时仍可使用本地功能。
        var token = _lifetime.Token;
        try
        {
            if (Config.CheckGitHubUpdates)
                _release = await LinuxUpdates.CheckAsync(token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException
                                   or System.Text.Json.JsonException or InvalidDataException)
        {
            if (!token.IsCancellationRequested) AppPaths.AppendDebugLog($"[appupdate] {ex.Message}");
        }
        if (token.IsCancellationRequested) return;
        if (Game is { } game)
        {
            var loader = new LoaderService(game.Path);
            if (loader.Detect().IsInstalled)
            {
                var site = Services.Sources.RemoteSources.IsSiteEnabled() ? AppServices.CreateApiClient() : null;
                var recommended = await new KernelBootstrapper(loader).GetRecommendationAsync(site, token);
                _recommendedKernel = recommended?.Version;
            }
        }
        if (!token.IsCancellationRequested && _tab == Tab.Home) ShowVersionHints();
    }

    private void AddTab(Tab tab, string title, string geometry)
    {
        var button = ActionButton(title, () => Navigate(tab));
        button.Tag = title;
        button.Classes.Add("nav");
        button.Content = Row(new Avalonia.Controls.Shapes.Path
        {
            Data = StreamGeometry.Parse(geometry), StrokeThickness = 1.7, Stretch = Stretch.Uniform,
            Width = 18, Height = 18, StrokeLineCap = PenLineCap.Round,
            [!Shape.StrokeProperty] = button[!ForegroundProperty],
        }, new TextBlock { Text = title, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        _tabs.Add(tab, button);
        (tab == Tab.Settings ? Preferences : Navigation).Children.Add(button);
    }

    private void Navigate(Tab tab)
    {
        // 切页时先解绑进度提示，避免旧请求稍后返回「已取消」覆盖新一页的状态。
        var oldRequest = _request;
        _request = null;
        Cancel.IsVisible = false;
        oldRequest?.Cancel();
        _art?.Dispose();
        _art = null;
        _previewRequested = false;
        _launch = null;
        _homeScan = null;
        _installedCount = _updateCount = null;
        _tab = tab;
        foreach (var (key, button) in _tabs) button.Classes.Set("current", key == tab);

        Heading.Text = (string)_tabs[tab].Tag!;
        ActiveName.Text = Catalog.Active?.Name ?? "尚未添加游戏";
        ToolTip.SetTip(ActiveName, Catalog.Active?.Path);
        Actions.Children.Clear();
        Body.Children.Clear();
        Viewport.Offset = default;
        Report("");
        switch (tab)
        {
            case Tab.Home: HomePage(); break;
            case Tab.Instances: InstancesPage(); break;
            case Tab.Installed: InstalledPage(); break;
            case Tab.Online: OnlinePage(); break;
            case Tab.Favorites: FavoritesPage(); break;
            case Tab.Loader: LoaderPage(); break;
            case Tab.Settings: SettingsPage(); break;
        }
    }

    private void Report(string message)
    {
        Status.Text = AppPaths.Redact(message);
        ToolTip.SetTip(Status, Status.Text);
    }

    private async Task GuardAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppPaths.AppendDebugLog($"[ui] {ex}");
            Report(ex is OperationCanceledException ? "请求超时，请稍后重试。" : ex.Message);
        }
    }

    // 页面切换或发起新搜索时取消旧请求，避免旧结果覆盖新页面。
    private async Task<bool> FetchAsync(string message, Func<CancellationToken, Task> load)
    {
        _request?.Cancel();
        using var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _request = source;
        Cancel.IsVisible = true;
        Report(message);
        try
        {
            await load(source.Token);
            return !source.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            if (_request == source) Report("已取消。");
            return false;
        }
        catch (Exception ex) when (source.IsCancellationRequested)
        {
            // 某些来源在请求取消后仍会报告网络错误，不能覆盖新页面或写入操作的状态。
            AppPaths.AppendDebugLog($"[request] 已取消的请求返回错误：{ex.Message}");
            if (_request == source) Report("已取消。");
            return false;
        }
        finally
        {
            if (_request == source)
            {
                _request = null;
                Cancel.IsVisible = false;
            }
        }
    }

    private async Task<InstallResult> WriteAsync(string description, Func<Task<InstallResult>> operation, bool keepUpdates = false)
    {
        if (_writing || GameLaunch.IsPending(false)) throw new InvalidOperationException("请等待当前操作完成。");
        if (Game == null) throw new InvalidOperationException("请先添加有效的游戏目录。");
        var oldRequest = _request;
        _request = null;
        Cancel.IsVisible = false;
        oldRequest?.Cancel();
        _writing = true;
        Page.IsEnabled = Navigation.IsEnabled = Preferences.IsEnabled = false;
        Report(description + "…");
        using var lease = AppServices.HoldInstance();
        using var work = CriticalWork.Begin(description);
        InstallResult result;
        try
        {
            if (await Task.Run(SteamGameLocator.IsGameRunning))
                throw new InvalidOperationException(SteamGameLocator.GameRunningMessage);
            result = await operation();
        }
        finally
        {
            Page.IsEnabled = Navigation.IsEnabled = Preferences.IsEnabled = true;
            _writing = false;
        }
        if (result.Success)
        {
            // 修改启停状态和部署内核不会改变 Mod 版本。更新包可能合并同一 ID 的多个目录。
            if (!keepUpdates && result.ModId is { } id) AppServices.Updates.ClearMod(id);
            if (_tab != Tab.Online) Navigate(_tab);
        }
        Report(result.Message);
        return result;
    }

    private async Task<bool> ConfirmAsync(string title, string message, string accept, Control? extra = null)
    {
        var dialog = new Window
        {
            Title = title, Width = 475, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var buttons = Row(ActionButton("取消", () => dialog.Close(false)), ActionButton(accept, () => dialog.Close(true), true));
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var content = Column(TitleText(title), Text(message));
        content.Margin = new Thickness(24);
        if (extra != null) content.Children.Add(extra);
        content.Children.Add(buttons);
        dialog.Content = content;
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(false); };
        return await dialog.ShowDialog<bool>(this);
    }

    private async Task<string?> PickFileAsync(string title, params string[] patterns)
    {
        var items = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title, FileTypeFilter = [new FilePickerFileType(title) { Patterns = patterns }],
        });
        return items.FirstOrDefault()?.TryGetLocalPath();
    }

    private static void OpenDirectory(string directory)
    {
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("找不到目录 " + directory);
        using var process = Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { System.IO.Path.GetFullPath(directory) } });
    }

    private bool NeedsGame()
    {
        if (Game != null) return false;
        Body.Children.Add(Card(TitleText("需要游戏目录"), Muted("请选择已安装的《冰与火之舞》，或重新定位已移动的实例。"),
            ActionButton("管理游戏目录", () => Navigate(Tab.Instances), true)));
        return true;
    }

    private Button ActionButton(string title, Action action, bool primary = false) =>
        AsyncButton(title, () => { action(); return Task.CompletedTask; }, primary);

    private Button AsyncButton(string title, Func<Task> action, bool primary = false)
    {
        var button = new Button { Content = title, VerticalAlignment = VerticalAlignment.Center };
        if (primary) button.Classes.Add("primary");
        button.Click += async (_, _) => await GuardAsync(action);
        return button;
    }

    private static StackPanel Row(params Control[] controls) => Stack(Orientation.Horizontal, 8, controls);
    private static StackPanel Column(params Control[] controls) => Stack(Orientation.Vertical, 10, controls);

    private static StackPanel Stack(Orientation orientation, int spacing, Control[] children)
    {
        var panel = new StackPanel { Orientation = orientation, Spacing = spacing };
        panel.Children.AddRange(children);
        return panel;
    }

    private static Border Card(params Control[] children) => new() { Classes = { "card" }, Child = Column(children) };

    private Control ModTitle(string name, string? url)
    {
        var title = TitleText(name);
        if (!HttpUrl(url)) return title;
        var icon = new Image { Width = 36, Height = 36, Stretch = Stretch.Uniform };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
        Grid.SetColumn(title, 1);
        title.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(icon);
        grid.Children.Add(title);
        _ = GuardAsync(async () =>
        {
            icon.Source = await ImageLoader.LoadAsync(url, _lifetime.Token);
            icon.IsVisible = icon.Source != null;
        });
        return grid;
    }

    private static Grid Pair(Control start, Control end)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        start.VerticalAlignment = end.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(end, 1);
        grid.Children.Add(start);
        grid.Children.Add(end);
        return grid;
    }

    private static TextBlock Text(string? text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static TextBlock Muted(string? text) => new() { Text = text, Classes = { "muted" }, TextWrapping = TextWrapping.Wrap };
    private static TextBlock Signal(string text) => new() { Text = text, Classes = { "signal" }, TextWrapping = TextWrapping.Wrap };
    private static TextBlock TitleText(string text) => new()
    {
        Text = text, FontWeight = FontWeight.SemiBold, FontSize = 18, TextWrapping = TextWrapping.Wrap
    };
    private static TextBox Input(string hint, string? value = null) => new() { Watermark = hint, Text = value };
    private static CheckBox Check(string name, bool value) => new() { Content = name, IsChecked = value };
    private static ComboBox Choices(IEnumerable<string> items, int index = 0) =>
        new() { ItemsSource = items.ToArray(), SelectedIndex = index, MinWidth = 110, MaxWidth = 250 };
}
