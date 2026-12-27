using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using Wpf.Ui.Controls;

using AdofaiModManager.Services.Sources;

namespace AdofaiModManager.Views.Pages;

public partial class FavoritesPage : Page
{
    private readonly ObservableCollection<FavoriteMod> _items = [];

    private bool _busy;
    private int _scanRevision;

    public FavoritesPage()
    {
        InitializeComponent();
        FavList.ItemsSource = _items;
        Unloaded += (_, _) => ++_scanRevision;
        Loaded += (_, _) =>
        {
            PageScrollFix.DisableOuterPageScrolling(this);
            Reload();
        };
    }

    private void Reload()
    {
        var favorites = AppServices.Favorites.Items;
        if (!_items.SequenceEqual(favorites))
        {
            _items.Clear();
            foreach (var favorite in favorites) _items.Add(favorite);
        }

        SummaryText.Text = _items.Count == 0 ? "还没有收藏" : $"共 {_items.Count} 个收藏";
        _ = RefreshInstalledAsync();

        if (_items.Count == 0)
        {
            EmptyHint.Text = "在「在线 Mod」中选择一个 Mod，点击「收藏」即可添加到这里。";
            EmptyHint.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyHint.Visibility = Visibility.Collapsed;
            _ = LoadIconsAsync();
        }
    }

    private async Task<bool> RefreshInstalledAsync()
    {
        var revision = ++_scanRevision;
        if (_items.Count == 0) return false;
        var service = BuildModService();
        foreach (var item in _items) item.IsInstalled = null;
        if (service is null)
        {
            SummaryText.Text = $"共 {_items.Count} 个收藏 · 请先在设置中选择游戏目录";
            return false;
        }

        try
        {
            var mods = await Task.Run(service.Scan);
            if (revision != _scanRevision || !IsLoaded || service.GamePath != AppServices.Settings.Settings.GamePath)
                return false;
            AppServices.Updates.DiscardStaleResults(mods);
            var index = new FavoriteInstallIndex(mods);
            foreach (var item in _items)
                item.IsInstalled = index.Contains(item, AppServices.InstallMap.GetUmmId(item.SiteId));
            SummaryText.Text = $"共 {_items.Count} 个收藏 · {_items.Count(i => i.IsInstalled == true)} 个已安装";
            return true;
        }
        catch (Exception ex)
        {
            if (revision == _scanRevision) Report(false, $"读取安装状态失败，请刷新重试：{ex.Message}");
            return false;
        }
    }

    private async Task LoadIconsAsync()
    {
        var tasks = _items.Where(item => item.IconSource is null).Select(async item =>
        {
            var source = await ImageLoader.LoadAsync(item.IconUrl);
            if (source is not null)
            {
                item.IconSource = source;
            }
        });

        await Task.WhenAll(tasks);
    }

    internal void RefreshAfterInstall()
    {
        if (!_busy) _ = RefreshInstalledAsync();
    }

    private static ModService? BuildModService()
    {
        var gamePath = AppServices.Settings.Settings.GamePath;
        if (string.IsNullOrWhiteSpace(gamePath) || !InstanceCatalog.Valid(gamePath))
        {
            return null;
        }

        return new ModService(gamePath!);
    }

    private void Report(bool success, string message)
    {
        StatusBar.Severity = success ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        StatusBar.Title = success ? "提示" : "出错了";
        StatusBar.Message = message;
        StatusBar.IsOpen = true;
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Reload();

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || (sender as FrameworkElement)?.DataContext is not FavoriteMod favorite || !favorite.CanInstall)
        {
            return;
        }

        var service = BuildModService();
        if (service is null)
        {
            Report(false, "请先在「设置」里指定游戏目录。");
            return;
        }

        using var lease = AppServices.TryBeginModOperation();
        if (lease is null) { Report(false, AppServices.ModBusyMessage); return; }
        _busy = true;
        try
        {
            // 列表停留期间可能通过外部工具安装，下载前再核对一次。
            if (!await RefreshInstalledAsync() || !favorite.CanInstall || !_items.Contains(favorite)) return;
            var result = await InstallFavoriteAsync(favorite, service);
            if (result is { Success: true }) AppServices.Updates.Installed(result.ModId);
        }
        catch (Exception ex) { Report(false, ex.Message); }
        finally
        {
            ProgressDisplay.Finish(InstallProgress);
            _busy = false;
            if (IsLoaded) await RefreshInstalledAsync();
        }
    }

    private async Task<InstallResult?> InstallFavoriteAsync(FavoriteMod favorite, ModService service)
    {
        var source = RemoteSources.ById(favorite.SourceId);
        var client = source == null ? AppServices.CreateApiClient() : null;
        if (!favorite.MatchesSource(source?.Id, (source as AdofaiToolsSource)?.SiteIdentity ?? client?.SiteIdentity))
        {
            Report(false, "无法确认收藏的原站点。请恢复原站点设置，或在「在线 Mod」中核对后重新收藏。");
            return null;
        }
        var expectedId = AppServices.InstallMap.GetUmmId(favorite.SiteId);
        StatusBar.Severity = InfoBarSeverity.Informational;
        StatusBar.Title = favorite.DisplayName;
        StatusBar.IsOpen = true;
        var progress = ProgressDisplay.Start(InstallProgress, text => StatusBar.Message = text, "正在获取版本信息…");
        if (source != null)
        {
            var remoteDetail = await source.GetResourceAsync(favorite.Slug, favorite.ResourceType ?? "mod");
            if (remoteDetail is null || !string.Equals(remoteDetail.Mod.Slug, favorite.Slug, StringComparison.OrdinalIgnoreCase))
            {
                Report(false, $"在 {source.DisplayName} 上找不到这个 Mod。");
                return null;
            }
            var version = remoteDetail.FindVersion(favorite.VersionLabel);
            if (version is null)
            {
                Report(false, "收藏时的版本已不可用，请在「在线 Mod」中重新选择版本。");
                return null;
            }
            var result = await new RemoteInstaller(source, service).InstallAsync(remoteDetail.Mod, version, progress, expectedId: expectedId);
            Report(result.Success, result.Message);
            return result;
        }

        if (client is null)
        {
            Report(false, "请在设置中恢复收藏的原站点。");
            return null;
        }

        var detail = await client.GetModDetailAsync(favorite.ResourceType ?? "MOD", favorite.Slug);
        var selected = detail.FindVersion(favorite.VersionLabel);
        if (client.InstallKey(detail.Id) != favorite.SiteId || selected?.FindFile(favorite.FileId) is not { } file)
        {
            Report(false, "收藏的条目、版本或文件已不可用，请在「在线 Mod」中重新选择。");
            return null;
        }
        var installed = await new SiteInstaller(client, service).InstallAsync(detail, file,
            selected.VersionId, progress, expectedId: expectedId);
        Report(installed.Success, installed.Message);
        return installed;
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FavoriteMod favorite)
        {
            return;
        }

        var url = favorite.HomepageUrl
                  ?? favorite.SourceUrl
                  ?? AppServices.Settings.Settings.ApiBaseUrl;

        try
        {
            ExternalLinks.Open(url);
        }
        catch (Exception ex)
        {
            Report(false, $"打开链接失败：{ex.Message}");
        }
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FavoriteMod favorite)
        {
            return;
        }

        AppServices.Favorites.Remove(favorite.SiteId);
        Aurora.Motion.ListTransition.BeforeChange(FavList, item => (item as FavoriteMod)?.SiteId);
        Report(true, $"已取消收藏「{favorite.DisplayName}」。");
        Reload();
    }
}
