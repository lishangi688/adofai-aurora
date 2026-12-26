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
            var index = await Task.Run(() => new FavoriteInstallIndex(service.Scan()));
            if (revision != _scanRevision || !IsLoaded || service.GamePath != AppServices.Settings.Settings.GamePath)
                return false;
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

        using var lease = AppServices.HoldInstance();
        _busy = true;
        try
        {
            // 列表停留期间可能通过外部工具安装，下载前再核对一次。
            if (!await RefreshInstalledAsync() || !favorite.CanInstall || !_items.Contains(favorite)) return;
            var result = await InstallFavoriteAsync(favorite, service);
            if (result is { Success: true }) AppServices.Updates.ClearForMod(result.ModId);
        }
        catch (Exception ex) { Report(false, ex.Message); }
        finally
        {
            _busy = false;
            if (IsLoaded) await RefreshInstalledAsync();
        }
    }

    private async Task<InstallResult?> InstallFavoriteAsync(FavoriteMod favorite, ModService service)
    {
        Report(true, $"正在获取「{favorite.DisplayName}」…");
        if (RemoteSources.ById(favorite.SourceId) is { } source)
        {
            var remoteDetail = await source.GetModDetailAsync(favorite.Slug);
            if (remoteDetail is null)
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
            var result = await new RemoteInstaller(source, service).InstallAsync(remoteDetail.Mod, version);
            Report(result.Success, result.Message);
            return result;
        }

        var client = BuildClient(out var error);
        if (client is null)
        {
            Report(false, error);
            return null;
        }

        var detail = await client.GetModDetailAsync(favorite.ResourceType ?? "MOD", favorite.Slug);
        var installed = await new SiteInstaller(client, service).InstallAsync(detail);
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
