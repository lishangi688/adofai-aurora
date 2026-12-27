using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;
using Wpf.Ui.Controls;

namespace AdofaiModManager.Views.Pages;

public partial class OnlineModsPage : Page
{
    private readonly ObservableCollection<ModListItem> _mods = [];

    private FavoriteInstallIndex _installed = new([]);
    private readonly Dictionary<string, string?> _installedVersions = new(StringComparer.OrdinalIgnoreCase);

    private readonly bool _ready;

    private bool _fetching;
    private bool _busy => _fetching || _installing;
    private int _scanRevision;
    private bool _searchPending;
    private string? _lastPreference;
    private string? _lastSiteUrl;
    private AdofaiToolsClient? _siteClient;
    private string? _cacheScope;
    private TaskCompletionSource? _installFinished;
    private bool _installing => _installFinished != null;

    // 缓存列表/详情已经可以操作时，联网刷新可能仍在路上。等安装结束才可替换列表。
    private Task WaitForInstallAsync() => _installFinished?.Task ?? Task.CompletedTask;

    private int _page = 1;

    private int _total;

    /// <summary>是否已经把所有页都加载完了（用于滚动加载）</summary>
    private bool _allLoaded;

    private ScrollViewer? _listScroller;

    private bool _scrollHooked;

    private readonly int _pageSize = 30;

    private ModDetail? _detail;
    private readonly ObservableCollection<ModVersion> _history = [];
    private string? _historyId;

    /// <summary>当前选中的第三方来源；为 null 表示走原有资源站通道。</summary>
    private IRemoteSource? _remoteSource;

    /// <summary>第三方来源的原始详情（安装时要用它解析下载地址）。</summary>
    private RemoteModDetail? _remoteDetail;

    /// <summary>当前来源的详情按资源类型和 slug 缓存；搜索或切换来源时取消旧请求。</summary>
    private readonly Dictionary<string, ModDetail> _siteDetails = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource _historyRequests = new();
    private int _catalogGeneration = ApiCache.Generation;
    private readonly SemaphoreSlim _historyGate = new(4);

    private static string DetailCacheKey(string? resourceType, string slug) =>
        $"{resourceType ?? "MOD"}|{slug}";

    private static string DetailCacheKey(ModListItem item) => DetailCacheKey(item.ResourceType, item.Slug);
    private static string DetailCacheKey(ModDetail detail) => DetailCacheKey(detail.ResourceType, detail.Slug);

    private void InvalidateSiteDetails()
    {
        _detailRequestId++;
        _historyRequests.Cancel();
        _historyRequests.Dispose();
        _historyRequests = new();
        _siteDetails.Clear();
    }

    public OnlineModsPage()
    {
        InitializeComponent();

        ModList.ItemsSource = _mods;
        VersionHistory.ItemsSource = _history;
        SortCombo.SelectedIndex = 0;

        var choices = RemoteSources.Choices;
        _lastPreference = AppServices.Settings.Settings.PreferredModSource;
        _lastSiteUrl = AppServices.Settings.Settings.ApiBaseUrl;
        _siteClient = AppServices.CreateApiClient();
        _cacheScope = AppServices.Settings.Settings.SiteCacheScope;
        SourceCombo.ItemsSource = choices;
        SourceCombo.SelectedIndex = RemoteSources.PreferredIndex(choices, _lastPreference);
        _remoteSource = (SourceCombo.SelectedItem as SourceChoice)?.Source;
        if (_remoteSource is { } initialSource) UpdateRemoteTypeFilter(initialSource);
        SubtitleText.Text = "浏览各来源的 mod，一键下载安装。";

        _ready = true;

        // 首屏也要显示署名：初始化时 SelectedIndex 的变化被 _ready 挡掉了，
        // 这里补一次（否则默认的 ADOFAI Tools 会没有署名行）。
        UpdateSourceCredit();

        if (AppPaths.DebugLogEnabled)
        {
            ModList.PreviewMouseLeftButtonDown += (_, _) => DebugLog("ListBox 收到 PreviewMouseLeftButtonDown");
            PreviewMouseLeftButtonDown += (_, e) =>
            {
                var p = e.GetPosition(this);
                var sp = PointToScreen(p);
                DebugLog($"Page 点击：页面逻辑=({p.X:0},{p.Y:0}) 屏幕=({sp.X:0},{sp.Y:0}) 源={e.OriginalSource?.GetType().Name}");
            };

            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    try
                    {
                        var tl = ModList.PointToScreen(new Point(0, 0));
                        DebugLog($"ListBox 屏幕范围 左上=({tl.X:0},{tl.Y:0}) 尺寸={ModList.ActualWidth:0}x{ModList.ActualHeight:0}");
                    }
                    catch
                    {
                        // 忽略
                    }
                }),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }

        Loaded += (_, _) =>
        {
            PageScrollFix.DisableOuterPageScrolling(this);
            HookListScroll();
            RefreshSourceChoices();
            if (_busy) return;

            if (_mods.Count == 0 || _catalogGeneration != ApiCache.Generation)
            {
                _ = SearchAsync(1);
            }
            else if (!_busy)
            {
                _ = RefreshCachedStateAsync();
            }
        };
    }

    /// <summary>
    /// 设置里改了「启用的来源」之后，重新填一次来源下拉框。
    /// 列表没变就直接返回，避免每次回到页面都触发一次重新加载。
    /// </summary>
    private void RefreshSourceChoices()
    {
        if (_installing) return;
        var current = SourceCombo.SelectedItem as SourceChoice;
        var choices = RemoteSources.Choices;

        var preference = AppServices.Settings.Settings.PreferredModSource;
        var changed = preference != _lastPreference;
        _lastPreference = preference;
        var siteUrl = AppServices.Settings.Settings.ApiBaseUrl;
        var same = !changed && _lastSiteUrl == siteUrl && _cacheScope == AppServices.Settings.Settings.SiteCacheScope
            && SourceCombo.Items.Count == choices.Count;
        _lastSiteUrl = siteUrl;
        for (var i = 0; same && i < choices.Count; i++)
        {
            same = SourceCombo.Items[i] is SourceChoice previous && previous.Id == choices[i].Id
                && previous.Title == choices[i].Title && (previous.Source as AdofaiToolsSource)?.CacheId
                    == (choices[i].Source as AdofaiToolsSource)?.CacheId;
        }

        if (same)
        {
            return;
        }

        _siteClient = AppServices.CreateApiClient();
        _cacheScope = AppServices.Settings.Settings.SiteCacheScope;
        SourceCombo.ItemsSource = choices;

        var keepCurrent = !changed && choices.Any(c => c.Id == current?.Id);
        SourceCombo.SelectedIndex = RemoteSources.PreferredIndex(choices, keepCurrent ? current?.Id : preference);
    }

    /// <summary>
    /// 给 mod 列表内部的滚动条挂上事件，滚到接近底部时自动加载下一页
    /// （取代原来的「上一页 / 下一页」分页按钮）。
    /// </summary>
    private void HookListScroll()
    {
        if (_scrollHooked)
        {
            return;
        }

        _listScroller ??= FindScrollViewer(ModList);
        if (_listScroller is null)
        {
            return;
        }

        _listScroller.ScrollChanged += OnListScrollChanged;
        _scrollHooked = true;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer viewer)
        {
            return viewer;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private void OnListScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_busy || _allLoaded || e.ExtentHeight <= 0)
        {
            return;
        }

        // 距离底部还剩不到一屏时，提前把下一页拉进来
        if (e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 300)
        {
            _ = LoadMoreAsync();
        }
    }

    /// <summary>
    /// 记录当前列表是基于哪一组筛选条件加载的。
    /// 作用：筛选条件改了但还没重新搜索时，禁止"继续加载下一页"——
    /// 否则会拿新筛选词 + 旧页码去请求，出现"共 1 个资源却已加载 30 个"这种自相矛盾的状态。
    /// </summary>
    private string _loadedFilter = string.Empty;

    /// <summary>远程列表的"请求代号"：切来源/重新搜索时自增，用来丢掉过期结果。</summary>
    private int _remoteRequestId;

    /// <summary>当前这次远程加载的取消令牌（切来源时把上一次取消掉）。</summary>
    private CancellationTokenSource? _remoteCts;

    /// <summary>资源站"后台补页"的代号：重新搜索/切来源时自增，旧的补页循环会自己退出。</summary>
    private int _siteFillId;

    private string CurrentFilterKey()
    {
        var sort = (SortCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;
        var type = (TypeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;
        var source = _remoteSource?.Id ?? "site";
        return $"{source}|{SearchBox.Text.Trim()}|{sort}|{type}";
    }

    /// <summary>加载下一页并追加到列表末尾（筛选条件必须和已加载的一致）。</summary>
    private Task LoadMoreAsync()
    {
        if (CurrentFilterKey() != _loadedFilter)
        {
            return Task.CompletedTask;
        }

        return FetchAsync(_page + 1, append: true);
    }

    private AdofaiToolsClient? BuildClient(out string error)
    {
        error = string.Empty;
        var client = _siteClient;

        if (client is null)
        {
            error = "请在「设置」里填写完整的 http 或 https 站点地址。";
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

        return new ModService(gamePath);
    }

    internal void RefreshAfterInstall()
    {
        if (!_installing) _ = RefreshCachedStateAsync();
    }

    private async Task RefreshCachedStateAsync()
    {
        var revision = ++_scanRevision;
        var path = AppServices.Settings.Settings.GamePath;
        try
        {
            var mods = await Task.Run(() => BuildModService()?.Scan());
            if (revision != _scanRevision || !IsLoaded || _installing || path != AppServices.Settings.Settings.GamePath) return;
            SetInstalled(mods);
            foreach (var mod in _mods) ApplyLocalState(mod);
            _ = HydrateHistoriesAsync(_mods);
            if (_detail == null || ModList.SelectedItem is not ModListItem) return;
            UpdateFavoriteButton(FavoriteKey(_detail.Id));
            RefreshInstallButton();
        }
        catch (Exception ex) { AppPaths.AppendDebugLog($"[online] 刷新本地状态失败：{ex.Message}"); }
    }

    private void SetInstalled(IReadOnlyList<InstalledMod>? mods)
    {
        ++_scanRevision;
        _installed = new(mods ?? []);
        _installedVersions.Clear();

        if (mods is null)
        {
            return;
        }

        AppServices.Updates.DiscardStaleResults(mods);
        foreach (var mod in mods)
        {
            if (!_installedVersions.TryAdd(mod.Id, mod.Version) &&
                !VersionScheme.SameLocalVersion(_installedVersions[mod.Id], mod.Version)) _installedVersions[mod.Id] = null;
        }
    }

    private string? InstalledKey(ModListItem item)
    {
        if (_remoteSource != null && !string.Equals(item.ResourceType, "mod", StringComparison.OrdinalIgnoreCase)) return null;
        var ummId = AppServices.InstallMap.GetUmmId(_remoteSource != null
            ? RemoteSources.InstallKey(_remoteSource, item.Slug) : _siteClient?.InstallKey(item.Id) ?? item.Id);

        return _installed.Resolve(item.DisplayName, ummId);
    }

    private void ApplyLocalState(ModListItem item, ModDetail? detail = null)
    {
        var matched = InstalledKey(item);
        if (matched is null)
        {
            item.LocalState = null;
            return;
        }

        var local = _installedVersions.TryGetValue(matched, out var version) ? version : null;
        var remote = item.LatestVersion?.VersionId;
        if (detail is null) _siteDetails.TryGetValue(DetailCacheKey(item), out detail);

        if (detail is not null && SiteVersionPolicy.IsLevelLibrary(item.Slug, item.ResourceType))
        {
            remote = SiteVersionPolicy.EffectiveLatestVersionId(detail);
            if (string.IsNullOrWhiteSpace(remote))
            {
                item.LocalState = "已安装";
                return;
            }
        }
        else if (SiteVersionPolicy.IsResourcePack(item, remote))
        {
            // 详情还没加载时，不能把 00 开头的最新版本当作 Mod 本体更新。
            item.LocalState = "已安装";
            return;
        }

        var history = item.History is { Count: > 0 } ? item.History : detail is null ? null : SiteVersionPolicy.History(detail);
        var hasFile = detail == null ? item.HasInstallFile : detail.FindVersion(remote)?.HasInstallFile == true;
        item.LocalState = VersionScheme.Badge(local, remote, history, hasFile);
    }

    private Task SearchAsync(int page)
    {
        _catalogGeneration = ApiCache.Generation;
        InvalidateSiteDetails();
        _remoteCts?.Cancel();
        _siteFillId++;
        if (!_busy) return FetchAsync(page, append: false);
        // 扫描、读取缓存期间也允许改筛选条件，只重放最后一次搜索。
        _searchPending = true;
        return Task.CompletedTask;
    }

    /// <param name="page">要请求的页码</param>
    /// <param name="append">true = 追加到列表末尾（滚动加载）；false = 重新搜索（清空重来）</param>
    private async Task FetchAsync(int page, bool append)
    {
        if (_busy || (append && _allLoaded))
        {
            return;
        }

        if (_remoteSource is { } remote)
        {
            await FetchRemoteAsync(remote, page, append);
            return;
        }

        var client = BuildClient(out var error);
        if (client is null)
        {
            Report(false, error);
            SubtitleText.Text = error;

            if (!append)
            {
                _mods.Clear();
                UpdateFooter();
            }

            return;
        }

        SetBusy(true);

        if (!append)
        {
            SubtitleText.Text = $"正在从 {AppServices.SiteDisplayName} 加载…";
        }

        try
        {
            // 这次请求用的筛选条件（请求过程中用户可能又改了输入框，所以先固定下来）
            var ct = _historyRequests.Token;
            var filterKey = CurrentFilterKey();

            var sort = (SortCombo.SelectedItem as ComboBoxItem)?.Tag as string;
            var type = (TypeCombo.SelectedItem as ComboBoxItem)?.Tag as string;
            var search = SearchBox.Text;

            if (!append)
            {
                var path = AppServices.Settings.Settings.GamePath;
                var revision = _scanRevision;
                var installed = await Task.Run(() => BuildModService()?.Scan());
                await WaitForInstallAsync();
                if (path != AppServices.Settings.Settings.GamePath) return;
                if (revision == _scanRevision) SetInstalled(installed);
            }
            var result = await Task.Run(() => client.GetModsAsync(page, _pageSize, search, type, null, sort, ct: ct), ct);
            await WaitForInstallAsync();
            if (ct.IsCancellationRequested || _searchPending || _remoteSource != null) return;

            ApplySitePage(result, append, filterKey);

            SubtitleText.Text = _mods.Count == 0
                ? "没有找到匹配的 mod。"
                : $"{AppServices.SiteDisplayName} 共 {result.Total} 个资源，已加载 {_mods.Count} 个。";

            // 首屏出来以后，后台把剩下的页也补齐（往下滚就不会"划到底就没了"）
            if (!append && !_allLoaded)
            {
                var fillId = ++_siteFillId;
                _ = FillRemainingSitePagesAsync(client, filterKey, search, type, sort, fillId);
            }
        }
        catch (OperationCanceledException) when (_searchPending) { }
        catch (AdofaiToolsException ex)
        {
            Report(false, ex.Message);
            SubtitleText.Text = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report(false, $"读取 Mod 列表失败：{ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>把资源站的一页结果铺到列表上（首次加载 / 滚动加载 / 后台补页共用）。</summary>
    private void ApplySitePage(ModListPage result, bool append, string filterKey)
    {
        var selected = ModList.SelectedItem as ModListItem;
        if (!append)
        {
            _mods.Clear();
            _page = 1;
            _allLoaded = false;
        }

        _loadedFilter = filterKey;
        _page = result.Page <= 0 ? Math.Max(1, _page) : result.Page;
        _total = result.Total;

        var known = new HashSet<string>(_mods.Select(m => m.Id), StringComparer.OrdinalIgnoreCase);

        // 先算好每个条目的本地状态，再排序。
        // （原来是在 OrderBy 里顺手调用 ApplyLocalState，排序时状态还是上一轮的，
        //   "可更新置顶"其实一直没生效）
        foreach (var item in result.Items)
        {
            ApplyLocalState(item);
        }

        // 可更新的置顶（保持接口原始顺序，每页内部这样排）
        var added = new List<ModListItem>();
        foreach (var item in result.Items.OrderByDescending(i => i.LocalState == "可更新" ? 1 : 0))
        {
            if (known.Add(item.Id))
            {
                _mods.Add(item);
                added.Add(item);
            }
        }

        _allLoaded = result.Items.Count == 0 || (_total > 0 && _mods.Count >= _total);

        if (!append)
        {
            UpdateTypeFilter(result.Items);
        }

        UpdateFooter();

        // 只给这一页新加的条目拉图标（原来每补一页都把整个列表重新跑一遍，后台补 60 页就是平方级）
        _ = LoadIconsAsync(added);

        if (!append && _mods.Count > 0)
        {
            RestoreSelection(selected);
        }
        _ = HydrateHistoriesAsync(added);
    }

    /// <summary>只补已装且版本不同、列表未带历史的条目。选中项由右侧详情负责。</summary>
    private async Task HydrateHistoriesAsync(IEnumerable<ModListItem> items)
    {
        var ct = _historyRequests.Token;
        var source = _remoteSource;
        var client = source is null ? BuildClient(out _) : null;
        if (source is null && client is null) return;
        var targets = items.Where(i => i != ModList.SelectedItem && !_siteDetails.ContainsKey(DetailCacheKey(i)) &&
            (SiteVersionPolicy.IsResourcePack(i, i.LatestVersion?.VersionId) ||
             (i.History is not { Count: > 0 } && InstalledKey(i) is { } key && _installedVersions.TryGetValue(key, out var local) &&
              VersionScheme.NeedsHistory(local, i.LatestVersion?.VersionId)))).ToList();
        foreach (var item in targets)
        {
            if (ct.IsCancellationRequested || !_mods.Contains(item)) return;
            try
            {
                await _historyGate.WaitAsync(ct);
                ModDetail? detail;
                try
                {
                    detail = await Task.Run(async () => source is null
                        ? await client!.GetModDetailAsync(item.ResourceType ?? "MOD", item.Slug, ct)
                        : await source.GetResourceAsync(item.Slug, item.ResourceType, ct) is { } full
                            ? RemoteCatalog.ToDetail(full, item.LatestVersion?.VersionId) : null, ct);
                }
                finally { _historyGate.Release(); }
                if (ct.IsCancellationRequested || !_mods.Contains(item)) return;
                if (detail is null || item == ModList.SelectedItem) continue;
                _siteDetails[DetailCacheKey(item)] = detail;
                SyncEffectiveLatestVersion(item, detail);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                AppPaths.AppendDebugLog($"[online] 版本历史不可用：{ex.Message}");
            }
        }
    }

    /// <summary>资源站：后台把剩余页补齐（会被新的搜索/切源打断）。</summary>
    private async Task FillRemainingSitePagesAsync(
        AdofaiToolsClient client,
        string filterKey,
        string? search,
        string? type,
        string? sort,
        int fillId)
    {
        var ct = _historyRequests.Token;
        try
        {
            var rounds = 0;

            while (fillId == _siteFillId && !_allLoaded && rounds++ < 60)
            {
                if (_remoteSource is not null || CurrentFilterKey() != filterKey || _loadedFilter != filterKey)
                {
                    return;
                }

                var next = _page + 1;
                var result = await Task.Run(() => client.GetModsAsync(next, _pageSize, search, type, null, sort, ct: ct), ct);

                await WaitForInstallAsync();
                if (fillId != _siteFillId)
                {
                    return;
                }

                var before = _mods.Count;
                ApplySitePage(result, append: true, filterKey);

                if (result.Items.Count == 0 || _mods.Count == before)
                {
                    _allLoaded = true;
                    break;
                }

                SubtitleText.Text =
                    $"{AppServices.SiteDisplayName} 共 {_total} 个资源，已加载 {_mods.Count} / {_total}（后台补全中…）";
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) AppPaths.AppendDebugLog($"[site] 后台补页失败：{ex.Message}");
        }
        finally
        {
            if (fillId == _siteFillId && _mods.Count > 0)
            {
                UpdateFooter();
                SubtitleText.Text = $"{AppServices.SiteDisplayName} 共 {_total} 个资源，已加载 {_mods.Count} 个。";
            }
        }
    }

    private static async Task LoadIconsAsync(IReadOnlyCollection<ModListItem> items)
    {
        var tasks = items.Select(async item =>
        {
            var source = await ImageLoader.LoadAsync(item.IconUrl);
            if (source is not null)
            {
                item.IconSource = source;
            }
        });

        await Task.WhenAll(tasks);
    }

    private bool _populatingTypes;

    /// <summary>
    /// 类型筛选是"自适应"的：默认不显示。
    /// 只有当资源站真的返回了多种类型时才出现（对第三方站友好）；
    /// 因为 adofaitools 目前所有资源都是 MOD，这里通常就是隐藏的。
    /// </summary>
    private void UpdateTypeFilter(IReadOnlyList<ModListItem> items)
    {
        var selectedType = (TypeCombo.SelectedItem as ComboBoxItem)?.Tag as string;

        // 已经在按类型筛选：保持显示，避免把用户"困"在筛选里
        if (!string.IsNullOrWhiteSpace(selectedType))
        {
            TypeCombo.Visibility = Visibility.Visible;
            return;
        }

        var types = items
            .Select(i => i.ResourceType)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (types.Count <= 1)
        {
            TypeCombo.Visibility = Visibility.Collapsed;
            return;
        }

        if (TypeCombo.Items.Count == 0)
        {
            _populatingTypes = true;
            TypeCombo.Items.Add(new ComboBoxItem { Content = "全部类型", Tag = string.Empty });
            foreach (var type in types)
            {
                TypeCombo.Items.Add(new ComboBoxItem { Content = TypeLabel(type), Tag = type });
            }

            TypeCombo.SelectedIndex = 0;
            _populatingTypes = false;
        }

        TypeCombo.Visibility = Visibility.Visible;
    }

    private static string TypeLabel(string type) => type.ToUpperInvariant() switch
    {
        "MOD" => "Mod",
        "RESOURCEPACK" => "资源包",
        "SHADER" => "着色器",
        "PLUGIN" => "插件",
        "LIBRARY" => "库",
        "TOOL" => "工具",
        _ => "其它",
    };

    private void TypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _populatingTypes)
        {
            return;
        }

        _ = SearchAsync(1);
    }

    private void SetBusy(bool busy)
    {
        _fetching = busy;
        UpdateBusyState();
    }

    private void UpdateBusyState()
    {
        LoadingRing.Visibility = _busy && Aurora.Motion.SpringMotion.Enabled ? Visibility.Visible : Visibility.Collapsed;
        UpdateFooter();
        if (!_busy && _searchPending)
        {
            _searchPending = false;
            _ = SearchAsync(1);
        }
    }

    private void Retry_Click(object sender, RoutedEventArgs e) => _ = SearchAsync(1);

    private void UpdateFooter()
    {
        LoadMoreButton.IsEnabled = !_busy;

        if (_total <= 0)
        {
            PageText.Text = string.Empty;
            LoadMoreButton.Visibility = Visibility.Collapsed;
            return;
        }

        if (_allLoaded)
        {
            PageText.Text = $"已全部加载（共 {_total} 个）";
            LoadMoreButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            PageText.Text = $"已加载 {_mods.Count} / {_total}　（继续向下滚动会自动加载）";
            LoadMoreButton.Visibility = Visibility.Visible;
        }
    }

    // ---------------- 第三方来源（TUF / modlist）----------------

    /// <summary>
    /// 链接一律交给系统浏览器打开。
    /// 注意：WPF 的 Hyperlink 放在 Page/Frame 里时，默认会让**本窗口的 Frame 跳转**（把网页渲染进应用里）。
    /// 所以这里拆成两步：RequestNavigate 一律标记 Handled（阻止跳转），真正打开浏览器放在 Click 里。
    /// </summary>
    private void WebLink_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e) =>
        e.Handled = true;

    private void WebLink_Click(object sender, RoutedEventArgs e)
    {
        var url = sender switch
        {
            System.Windows.Documents.Hyperlink { NavigateUri: { } uri } => uri.AbsoluteUri,
            System.Windows.Documents.Hyperlink { Tag: string tag } => tag,
            _ => null,
        };

        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            ExternalLinks.Open(url);
        }
        catch
        {
            // 打不开就算了
        }
    }

    /// <summary>
    /// 更新列表上方的“数据来自谁”署名 + 回链。只对第三方来源显示
    /// （TUF 站长要求：使用 TUF 的数据必须 properly credited and linked）。
    /// </summary>
    private void UpdateSourceCredit()
    {
        var remote = (SourceCombo.SelectedItem as SourceChoice)?.Source;

        // ADOFAI Tools 这一项走的是"站点通道"（Source 为 null），
        // 但它是默认来源、用得最多，同样要署名 —— 不能只有第三方有、它没有。
        if (remote is null)
        {
            var siteUrl = AppServices.Settings.Settings.ApiBaseUrl?.Trim();

            if (string.IsNullOrWhiteSpace(siteUrl))
            {
                SourceCreditText.Inlines.Clear();
                SourceCreditText.Visibility = Visibility.Collapsed;
                return;
            }

            ShowSourceCredit($"Mod 数据由 {AppServices.SiteDisplayName} 提供", siteUrl);
            return;
        }

        var remoteSiteUrl = remote.SiteUrl;
        if (string.IsNullOrWhiteSpace(remoteSiteUrl))
        {
            SourceCreditText.Inlines.Clear();
            SourceCreditText.Visibility = Visibility.Collapsed;
            return;
        }

        var label = remote.Id switch
        {
            "tuf" => "Mod 数据与推荐由 TUF（The Universal Forums）提供",
            "modlist" => "Mod 数据由 modlist.org 提供",
            "modrift" => "Mod 数据由 modrift 提供",
            _ => $"Mod 数据由 {remote.DisplayName} 提供",
        };

        ShowSourceCredit(label, remoteSiteUrl);
    }

    /// <summary>把"谁提供的数据 + 站点链接"写进署名行。</summary>
    private void ShowSourceCredit(string label, string siteUrl)
    {
        SourceCreditText.Inlines.Clear();
        SourceCreditText.Inlines.Add(new System.Windows.Documents.Run(label));
        SourceCreditText.Visibility = Visibility.Visible;
        if (!Uri.TryCreate(siteUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return;
        SourceCreditText.Inlines.Add(new System.Windows.Documents.Run("　·　"));

        var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(siteUrl))
        {
            NavigateUri = uri,
        };

        SourceCreditText.Inlines.Add(link);
    }

    /// <summary>详情面板里的「在源站查看」链接（第三方源用于署名/回链；没有就隐藏）。</summary>
    private void SetModPageLink(string? url)
    {
        ModPageHyperlink.Inlines.Clear();

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            ModPageLink.Visibility = Visibility.Collapsed;
            return;
        }

        ModPageHyperlink.NavigateUri = uri;
        ModPageHyperlink.Inlines.Add(new System.Windows.Documents.Run(url));
        ModPageLink.Visibility = Visibility.Visible;
    }

    /// <summary>把界面上的排序选项翻成与站点无关的排序方式（各适配器再翻成自己的参数）。</summary>
    private RemoteSort SelectedSort() => ((SortCombo.SelectedItem as ComboBoxItem)?.Tag as string) switch
    {
        "downloads" => RemoteSort.Downloads,
        "favorites" => RemoteSort.Favorites,
        _ => RemoteSort.Updated,
    };

    /// <summary>用来源自己的分类/标签填充「类型」筛选（第三方源用；没有分类就隐藏）。</summary>
    private void UpdateRemoteTypeFilter(IRemoteSource source)
    {
        _populatingTypes = true;
        TypeCombo.Items.Clear();

        if (source.Categories.Count == 0)
        {
            TypeCombo.Visibility = Visibility.Collapsed;
            _populatingTypes = false;
            return;
        }

        TypeCombo.Items.Add(new ComboBoxItem { Content = "全部分类", Tag = string.Empty });
        foreach (var category in source.Categories)
        {
            TypeCombo.Items.Add(new ComboBoxItem { Content = category, Tag = category });
        }

        TypeCombo.SelectedIndex = 0;
        TypeCombo.Visibility = Visibility.Visible;
        _populatingTypes = false;
    }

    /// <summary>来源切换：清空重来（资源站与第三方来源互不干扰）。</summary>
    private void Source_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || SourceCombo.SelectedItem is not SourceChoice)
        {
            return;
        }

        _remoteSource = (SourceCombo.SelectedItem as SourceChoice)?.Source;
        UpdateSourceCredit();
        _remoteDetail = null;
        _detail = null;

        _siteFillId++;      // 停掉上一次的后台补页
        _mods.Clear();
        _page = 1;
        _total = 0;
        _allLoaded = false;
        _loadedFilter = string.Empty;

        _detailRequestId++;
        DetailPanel.DataContext = null;
        _history.Clear();
        _historyId = null;
        DetailScroll.Visibility = Visibility.Collapsed;
        DetailEmpty.Text = "从左侧选择一个 mod 查看详情";
        DetailEmpty.Visibility = Visibility.Visible;
        SetModPageLink(null);

        // 收藏对所有来源都生效，切回来时恢复默认状态
        FavoriteButton.IsEnabled = true;
        FavoriteButton.Content = "收藏";
        InstallButton.IsEnabled = true;
        InstallStatusText.Text = string.Empty;

        // 「类型」筛选：先清空，再按新来源重建（资源站那套是"有多个类型才显示"，这里只管第三方）
        _populatingTypes = true;
        TypeCombo.Items.Clear();
        TypeCombo.Visibility = Visibility.Collapsed;
        _populatingTypes = false;

        if (_remoteSource is { } selectedSource)
        {
            UpdateRemoteTypeFilter(selectedSource);
        }

        UpdateFooter();
        _ = SearchAsync(1);
    }

    private void RestoreSelection(ModListItem? selected)
    {
        // 切换来源时原列表已清空。只有同一来源、类型和 slug 才能复用选择。
        ModList.SelectedItem = selected == null ? _mods[0] :
            _mods.FirstOrDefault(m => DetailCacheKey(m) == DetailCacheKey(selected)) ?? _mods[0];
    }

    /// <summary>把一页结果铺到界面上（"缓存里的旧结果"和"刚拉到的新结果"共用）。</summary>
    private void ShowRemotePage(RemoteModPage result, bool append, bool stale = false)
    {
        var selected = ModList.SelectedItem as ModListItem;
        if (!append)
        {
            _mods.Clear();
            _page = 1;
            _allLoaded = false;
        }

        _page = Math.Max(1, result.Page);
        _total = result.Total;

        var known = new HashSet<string>(_mods.Select(m => m.Id), StringComparer.OrdinalIgnoreCase);
        var added = new List<ModListItem>();

        foreach (var remote in result.Items)
        {
            var item = RemoteCatalog.ToListItem(remote);
            ApplyLocalState(item);

            if (known.Add(item.Id))
            {
                _mods.Add(item);
                added.Add(item);
            }
        }

        _allLoaded = result.Items.Count == 0 || (_total > 0 && _mods.Count >= _total);

        UpdateFooter();
        _ = LoadIconsAsync(added);

        if (!append && _mods.Count > 0)
        {
            RestoreSelection(selected);
        }
        if (!stale) _ = HydrateHistoriesAsync(added);
    }

    private async Task FetchRemoteAsync(IRemoteSource source, int page, bool append)
    {
        var generation = ApiCache.Generation;
        // 每次加载给一个自增号：切换来源 / 重新搜索时，旧的请求作废（否则旧结果会盖回界面上）
        var requestId = ++_remoteRequestId;

        _remoteCts?.Cancel();
        _remoteCts?.Dispose();
        var cts = new CancellationTokenSource();
        _remoteCts = cts;

        var filterKey = CurrentFilterKey();
        var search = string.IsNullOrWhiteSpace(SearchBox.Text) ? null : SearchBox.Text.Trim();
        var category = (TypeCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        var sort = SelectedSort();

        var query = new RemoteModQuery(
            Page: Math.Max(1, page),
            PageSize: _pageSize,
            Search: search,
            Category: category,
            Sort: sort);

        // 缓存键：来源 + 查询条件。用来"先显示上次的结果，再后台刷新"，
        // 这样切来源 / 刷新时不会白屏干等（第三方站有时要好几秒）。
        var cacheKey = RemotePageCacheKey(source, query, filterKey);

        SetBusy(true);
        RetryButton.Visibility = Visibility.Collapsed;
        SubtitleText.Text = $"正在从 {source.DisplayName} 加载…";

        try
        {
            var ct = cts.Token;
            if (!append)
            {
                var path = AppServices.Settings.Settings.GamePath;
                var revision = _scanRevision;
                var (installed, cached) = await Task.Run(() => (BuildModService()?.Scan(),
                    ApiCache.TryGetStale<RemoteModPage>(cacheKey, out var hit) ? hit : null), ct);
                await WaitForInstallAsync();
                ct.ThrowIfCancellationRequested();
                if (path != AppServices.Settings.Settings.GamePath)
                {
                    _searchPending = true;
                    return;
                }
                if (revision == _scanRevision) SetInstalled(installed);
                if (cached is { Items.Count: > 0 })
                {
                    _loadedFilter = filterKey;
                    ShowRemotePage(cached, append: false, stale: true);
                    SubtitleText.Text = $"{source.DisplayName}：已显示上次的结果，正在刷新…";
                }
            }
            AppPaths.AppendDebugLog(
                $"[remote] {source.Id} page={page} search={search ?? "-"} sort={sort} category={category ?? "-"}");

            var result = await Task.Run(async () =>
            {
                var fresh = await source.GetModsAsync(query, ct);
                ct.ThrowIfCancellationRequested();
                ApiCache.Set(cacheKey, fresh, generation);
                return fresh;
            }, ct);

            await WaitForInstallAsync();
            if (ct.IsCancellationRequested || requestId != _remoteRequestId || _searchPending || _remoteSource != source)
            {
                // 这次的结果已经过期（用户又换了来源/条件），直接丢掉
                return;
            }

            _loadedFilter = filterKey;
            ShowRemotePage(result, append);

            SubtitleText.Text = _mods.Count == 0
                ? $"{source.DisplayName}：没有找到匹配的 mod。"
                : $"{source.DisplayName} 共 {result.Total} 个资源，已加载 {_mods.Count} 个。";

            // 首屏出来以后，后台把剩下的页也补齐：
            // 这样往下滚只会"顿一下"，不会"划到底就没了"。
            if (!append && !_allLoaded)
            {
                _ = FillRemainingPagesAsync(source, filterKey, search, category, sort, requestId, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // 被更新的一次加载取代了：什么都不做（界面已经由新请求负责）
        }
        catch (Exception ex)
        {
            if (requestId != _remoteRequestId || cts.IsCancellationRequested)
            {
                return;
            }

            // 失败时**保留已经显示的内容**（缓存里那份或上一页），只提示 + 给个「重试」
            RetryButton.Visibility = Visibility.Visible;
            AppPaths.AppendDebugLog($"[remote] {source.Id} 加载失败：{ex.GetType().Name} {ex.Message}");
            Report(false, $"从 {source.DisplayName} 获取失败：{ex.Message}");

            SubtitleText.Text = _mods.Count > 0
                ? $"{source.DisplayName}：刷新失败（{ex.Message}）。当前显示的是上次的结果，可点「重试」。"
                : $"{source.DisplayName}：加载失败（{ex.Message}）。可点「重试」。";
        }
        finally
        {
            if (requestId == _remoteRequestId)
            {
                SetBusy(false);
            }
        }
    }

    /// <summary>缓存键里的来源标识（自定义站点要带上站点地址，见 AdofaiToolsSource.CacheId）。</summary>
    private static string CacheIdOf(IRemoteSource source) =>
        source is AdofaiToolsSource site ? site.CacheId : source.Id;

    /// <summary>远程列表某一页的缓存键（来源 + 查询条件 + 页码）。</summary>
    private static string RemotePageCacheKey(IRemoteSource source, RemoteModQuery query, string filterKey) =>
        ApiCache.Key(
            "remotepage",
            CacheIdOf(source),
            query.Page.ToString(),
            query.PageSize.ToString(),
            query.Search,
            query.Category,
            query.Sort.ToString(),
            filterKey);

    /// <summary>
    /// 后台把剩余页补齐（首屏已经显示出来了，这里只是"悄悄补全"）。
    /// - 每补一页就追加进列表、更新"已加载 N / 总数"，用户可以直接滚着看；
    /// - 会被新的加载取消 / 作废（切来源、改搜索条件时）；
    /// - 每页也写进缓存，下次打开能更快铺满。
    /// </summary>
    private async Task FillRemainingPagesAsync(
        IRemoteSource source,
        string filterKey,
        string? search,
        string? category,
        RemoteSort sort,
        int requestId,
        CancellationToken ct)
    {
        try
        {
            var rounds = 0;

            while (!ct.IsCancellationRequested && requestId == _remoteRequestId && !_allLoaded && rounds++ < 60)
            {
                if (CurrentFilterKey() != filterKey || _loadedFilter != filterKey)
                {
                    return;     // 用户改了筛选条件：交给新的那一次加载
                }

                var next = _page + 1;
                var query = new RemoteModQuery(next, _pageSize, search, category, sort);

                AppPaths.AppendDebugLog($"[remote] {source.Id} 后台补页 page={next}");

                var page = await Task.Run(() => source.GetModsAsync(query, ct), ct);
                await WaitForInstallAsync();

                if (ct.IsCancellationRequested || requestId != _remoteRequestId || CurrentFilterKey() != filterKey)
                {
                    return;
                }

                var before = _mods.Count;
                ShowRemotePage(page, append: true);

                if (page.Items.Count == 0 || _mods.Count == before)
                {
                    // 后面没有了（或服务器把末尾页又返回了一遍）：收工
                    _allLoaded = true;
                    break;
                }

                SubtitleText.Text =
                    $"{source.DisplayName} 共 {_total} 个资源，已加载 {_mods.Count} / {_total}（后台补全中…）";
            }
        }
        catch (OperationCanceledException)
        {
            // 被新的加载取代：交给新请求
        }
        catch (Exception ex)
        {
            // 后台补页失败不打扰用户：已经看到的内容还在，滚到底还能手动重试
            AppPaths.AppendDebugLog($"[remote] 后台补页失败：{ex.Message}");
        }
        finally
        {
            if (!ct.IsCancellationRequested && requestId == _remoteRequestId && _mods.Count > 0)
            {
                UpdateFooter();
                SubtitleText.Text = $"{source.DisplayName} 共 {_total} 个资源，已加载 {_mods.Count} 个。";
            }
        }
    }

    private async Task LoadRemoteDetailAsync(IRemoteSource source, ModListItem item, int requestId)
    {
        var ct = _historyRequests.Token;
        var generation = ApiCache.Generation;
        var cacheKey = ApiCache.Key("remotedetail", CacheIdOf(source), DetailCacheKey(item));
        var cachedDetail = await Task.Run(() => ApiCache.TryGetStale<RemoteModDetail>(cacheKey, out var hit) ? hit : null);
        if (requestId != _detailRequestId) return;
        var fromCache = cachedDetail is not null;
        AppPaths.AppendDebugLog($"[remote] {source.Id} 详情 {item.Slug} 缓存={(fromCache ? "命中" : "未命中")}");

        try
        {
            // ① 先把上次缓存的详情显示出来（点一下就有内容），再后台刷新
            if (fromCache && cachedDetail is not null)
            {
                RenderRemoteDetail(source, item, cachedDetail);
            }
            else
            {
                // 没有缓存：先说清楚"正在加载"，别让右侧空着不动
                DetailEmpty.Text = "正在加载 mod 详情…";
                DetailEmpty.Visibility = Visibility.Visible;
                DetailScroll.Visibility = Visibility.Collapsed;
            }

            var detail = await Task.Run(() => source.GetResourceAsync(item.Slug, item.ResourceType, ct), ct);

            if (requestId != _detailRequestId)
            {
                return;
            }

            if (detail is null || !string.Equals(detail.Mod.Slug, item.Slug, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(detail.Mod.ResourceType, item.ResourceType, StringComparison.OrdinalIgnoreCase))
            {
                _detail = null;
                _remoteDetail = null;
                DetailScroll.Visibility = Visibility.Collapsed;
                ResetDetailPlaceholder();
                Report(false, $"{source.DisplayName} 上没有找到这个 mod 的详情。");
                return;
            }

            await Task.Run(() => ApiCache.Set(cacheKey, detail, generation));
            if (requestId != _detailRequestId) return;
            RenderRemoteDetail(source, item, detail);
        }
        catch (Exception ex)
        {
            if (requestId != _detailRequestId)
            {
                return;
            }

            ResetDetailPlaceholder();
            Report(false, $"加载 {source.DisplayName} 详情失败：{ex.Message}");
        }
    }

    /// <summary>详情还没出来时，右侧恢复成"请选择"的提示。</summary>
    private void ResetDetailPlaceholder()
    {
        if (DetailScroll.Visibility == Visibility.Visible)
        {
            return;     // 已经有内容了（例如缓存那份），保持不动
        }

        DetailEmpty.Text = "从左侧选择一个 mod 查看详情";
        DetailEmpty.Visibility = Visibility.Visible;
    }

    private async void RenderRemoteDetail(IRemoteSource source, ModListItem item, RemoteModDetail detail)
    {
        _remoteDetail = detail;
        _detail = RemoteCatalog.ToDetail(detail, item.LatestVersion?.VersionId);
        _siteDetails[DetailCacheKey(item)] = _detail;

        var rendered = _detail;
        DetailPanel.DataContext = _detail;
        DetailEmpty.Visibility = Visibility.Collapsed;
        DetailScroll.Visibility = Visibility.Visible;
        DetailIcon.Source = item.IconSource;

        // 回链：第三方源优先用它自己的详情页（modlist 的作者希望这样署名），否则用 mod 的主页
        SetModPageLink(source.ModPageUrl(item.Slug) ?? detail.Mod.HomepageUrl);

        SyncEffectiveLatestVersion(item, _detail);
        PopulateVersions(_detail);

        // 收藏对所有来源都生效
        FavoriteButton.IsEnabled = true;
        UpdateFavoriteButton(FavoriteKey(_detail.Id));

        // 图标放在最后异步补：原来先 await 图标再填版本列表，
        // 等图标的这段时间用户切到别的 mod，旧 mod 的版本列表会盖到新 mod 上（安装时就装错了文件）
        await LoadDetailIconAsync(item, detail.Mod.IconUrl, rendered);
    }

    /// <summary>详情图标：列表里已有就直接用，否则下载；期间换了详情就丢弃结果。</summary>
    private async Task LoadDetailIconAsync(ModListItem item, string? iconUrl, ModDetail rendered)
    {
        if (item.IconSource is not null)
        {
            return;
        }

        try
        {
            var icon = await ImageLoader.LoadAsync(iconUrl);
            if (ReferenceEquals(_detail, rendered))
            {
                DetailIcon.Source = icon;
            }
        }
        catch
        {
            // 图标加载失败不影响详情
        }
    }

    /// <summary>把 modrift 的 resourceType 翻成用户看得懂的字（其它来源只有 mod，用不到）。</summary>
    private static string ResourceTypeLabel(string kind) => kind.Trim().ToLowerInvariant() switch
    {
        "resourcepack" => "资源包 / 预设",
        "shader" => "着色器",
        "plugin" => "插件",
        "library" => "运行库",
        "tool" => "工具",
        "other" => "其它资源",
        _ => "非 Mod 资源",
    };

    private async Task InstallRemoteAsync(IRemoteSource source)
    {
        if (_remoteDetail is null)
        {
            return;
        }

        var service = BuildModService();
        if (service is null)
        {
            Report(false, "请先在「设置」里指定游戏目录。");
            return;
        }

        var selected = VersionCombo.SelectedItem as ModVersion;
        var version = selected is null ? null : _remoteDetail.FindVersion(selected.VersionId);

        if (version is null)
        {
            Report(false, "这个 mod 没有可安装的版本。");
            return;
        }

        try
        {
            var progress = ProgressDisplay.Start(InstallProgress, text => InstallStatusText.Text = text, "正在获取下载地址…");

            var installer = new RemoteInstaller(source, service);
            var result = await installer.InstallAsync(_remoteDetail.Mod, version, progress);

            await FinishInstallAsync(service, result);
        }
        catch (Exception ex)
        {
            Report(false, $"安装失败：{ex.Message}");
            InstallStatusText.Text = ex.Message;
        }
        finally
        {
            ProgressDisplay.Finish(InstallProgress);
        }
    }

    private async Task FinishInstallAsync(ModService service, InstallResult result)
    {
        Report(result.Success, result.Message);
        InstallStatusText.Text = result.Message;
        if (!result.Success) return;
        AppServices.Updates.Installed(result.ModId);
        SetInstalled(await Task.Run(service.Scan));
        foreach (var item in _mods) ApplyLocalState(item);
    }

    private void Report(bool success, string message)
    {
        StatusBar.Severity = success ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        StatusBar.Title = success ? "提示" : "出错了";
        StatusBar.Message = message;
        StatusBar.IsOpen = true;
    }

    private int _detailRequestId;
    // ItemsSource 重绑也会触发 SelectionChanged，只记录用户明确选过的版本和文件。
    private bool _populatingSelection;
    private (string? Source, string? Scope, string Key)? _selectionOwner;
    private string? _chosenVersion;
    private string? _chosenFile;

    private static void DebugLog(string message) => AppPaths.AppendDebugLog("[detail] " + message);

    private async void ModList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModList.SelectedItem is not ModListItem item)
        {
            _detailRequestId++;
            _detail = null;
            _remoteDetail = null;
            DetailScroll.Visibility = Visibility.Collapsed;
            ResetDetailPlaceholder();
            DebugLog("SelectionChanged: 选中项不是 ModListItem");
            return;
        }

        var requestId = ++_detailRequestId;
        // 在等待读盘时禁止操作上一项的安装按钮。
        _detail = null;
        _remoteDetail = null;
        DetailScroll.Visibility = Visibility.Collapsed;
        DetailEmpty.Text = "正在加载 Mod 详情…";
        DetailEmpty.Visibility = Visibility.Visible;
        DebugLog($"SelectionChanged -> {item.DisplayName} (req={requestId}, type={item.ResourceType}, slug={item.Slug})");

        // 第三方来源：走自己的详情加载
        if (_remoteSource is { } remote)
        {
            await LoadRemoteDetailAsync(remote, item, requestId);
            return;
        }

        var client = BuildClient(out var error);
        if (client is null)
        {
            Report(false, error);
            return;
        }

        try
        {
            var type = item.ResourceType ?? "MOD";
            var fresh = await Task.Run(() => client.ReadFreshDetail(type, item.Slug));
            if (requestId != _detailRequestId) return;
            if (fresh is not null)
            {
                RenderSiteDetail(item, fresh);
                return;
            }

            // 与客户端共用详情缓存，兼容旧版单独保存的页面快照。
            var cachedDetail = await Task.Run(() =>
                ApiCache.TryGetStale<ModDetail>(client.DetailCacheKey(type, item.Slug), out var cached) ? cached :
                ApiCache.TryGetStale<ModDetail>(ApiCache.Key("sitedetail", client.CatalogCacheId, type, item.Slug), out var legacy) ? legacy : null);
            if (requestId != _detailRequestId) return;

            // ① 有缓存就直接铺出来（点一下马上有内容），再后台刷新
            if (cachedDetail is not null)
            {
                RenderSiteDetail(item, cachedDetail);
            }

            var ct = _historyRequests.Token;
            var detail = await Task.Run(() => client.GetModDetailAsync(item.ResourceType ?? "MOD", item.Slug, ct), ct);

            if (requestId != _detailRequestId)
            {
                DebugLog($"忽略过期请求 req={requestId}（当前 {_detailRequestId}）");
                return;
            }

            RenderSiteDetail(item, detail);
            DebugLog($"详情已加载 -> {detail.DisplayName}");
        }
        catch (AdofaiToolsException ex)
        {
            if (requestId != _detailRequestId) return;
            DebugLog("AdofaiToolsException: " + ex.Message);
            ResetDetailPlaceholder();
            Report(false, ex.Message);
        }
        catch (Exception ex)
        {
            if (requestId != _detailRequestId) return;
            DebugLog("Exception: " + ex);
            ResetDetailPlaceholder();
            Report(false, $"加载详情失败：{ex.Message}");
        }
    }

    /// <summary>把资源站的一条详情铺到右侧（缓存里的旧详情 / 刚拉到的新详情共用）。</summary>
    private async void RenderSiteDetail(ModListItem item, ModDetail detail)
    {
        _siteDetails[DetailCacheKey(detail)] = detail;
        _detail = detail;
        DetailPanel.DataContext = detail;
        DetailEmpty.Visibility = Visibility.Collapsed;
        DetailScroll.Visibility = Visibility.Visible;
        DetailIcon.Source = item.IconSource;

        SetModPageLink(detail.HomepageUrl ?? detail.SourceUrl);

        SyncEffectiveLatestVersion(item, detail);
        PopulateVersions(detail);

        UpdateFavoriteButton(FavoriteKey(detail.Id));

        // 图标最后补（见 RenderRemoteDetail 的说明）
        await LoadDetailIconAsync(item, detail.IconUrl, detail);
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_installing || _detail is null || !InstallButton.IsEnabled) return;
        using var lease = AppServices.TryBeginModOperation();
        if (lease is null) { Report(false, AppServices.ModBusyMessage); return; }
        // 从缓存详情开始安装时，后台刷新的详情不能在下载中更换版本或覆盖进度。
        _detailRequestId++;
        var finished = _installFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        UpdateBusyState();
        InstallButton.IsEnabled = ModList.IsEnabled = Filters.IsEnabled = VersionCombo.IsEnabled = FileRow.IsEnabled = false;
        try
        {
            await InstallSelectedAsync();
        }
        finally
        {
            _installFinished = null;
            finished.SetResult();
            ModList.IsEnabled = Filters.IsEnabled = VersionCombo.IsEnabled = FileRow.IsEnabled = true;
            if (IsLoaded) RefreshSourceChoices();
            RefreshInstallButton();
            UpdateBusyState();
        }
    }

    private async Task InstallSelectedAsync()
    {
        if (_detail is null) return;

        if (_remoteSource is { } remote)
        {
            await InstallRemoteAsync(remote);
            return;
        }

        var client = BuildClient(out var error);
        if (client is null)
        {
            Report(false, error);
            return;
        }

        var service = BuildModService();
        if (service is null)
        {
            Report(false, "请先在「设置」里指定游戏目录。");
            return;
        }

        if (VersionCombo.SelectedItem is not ModVersion selected || FileCombo.SelectedItem is not ModVersionFile file)
        {
            Report(false, "该版本没有可用的 UMM 安装包，请选择其他版本。");
            return;
        }

        try
        {
            var progress = ProgressDisplay.Start(InstallProgress, text => InstallStatusText.Text = text, "正在获取下载地址…");

            var installer = new SiteInstaller(client, service);
            var selectedVersion = selected.VersionId;
            var result = await installer.InstallAsync(_detail, file, selectedVersion, progress);

            await FinishInstallAsync(service, result);
        }
        catch (AdofaiToolsException ex)
        {
            Report(false, ex.Message);
            InstallStatusText.Text = ex.Message;
        }
        catch (Exception ex)
        {
            // 下载意图之外的意外（磁盘 / 网络读流中断等）：别让 async void 把程序带崩
            AppPaths.AppendDebugLog($"[install] 安装失败：{ex}");
            Report(false, $"安装失败：{ex.Message}");
            InstallStatusText.Text = ex.Message;
        }
        finally
        {
            ProgressDisplay.Finish(InstallProgress);
        }
    }

    private void UpdateFavoriteButton(string siteId)
    {
        FavoriteButton.Content = AppServices.Favorites.Contains(siteId) ? "已收藏" : "收藏";
    }

    /// <summary>
    /// 官方站沿用原条目 ID；自定义站点按接口身份隔离同名收藏和安装映射。
    /// </summary>
    private string FavoriteKey(string fallbackId) =>
        _remoteSource is { } source
            ? RemoteSources.FavoriteKey(source, _detail?.Slug ?? fallbackId, _detail?.ResourceType)
            : _siteClient?.InstallKey(fallbackId) ?? fallbackId;

    private void Favorite_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null)
        {
            return;
        }

        var key = FavoriteKey(_detail.Id);

        if (AppServices.Favorites.Contains(key))
        {
            AppServices.Favorites.Remove(key);
            Report(true, $"已取消收藏「{_detail.DisplayName}」。");
        }
        else
        {
            if (_chosenVersion != null && (VersionCombo.SelectedItem == null || _chosenFile != null && FileCombo.SelectedItem == null))
            {
                Report(false, "原选版本或文件已不可用，请重新选择后再收藏。");
                return;
            }
            AppServices.Favorites.Add(new FavoriteMod
            {
                SiteId = key,
                SourceId = _remoteSource?.Id ?? "adofaitools",
                SiteIdentity = _remoteSource == null ? _siteClient?.SiteIdentity : (_remoteSource as AdofaiToolsSource)?.SiteIdentity,
                ResourceType = _detail.ResourceType,
                Slug = _detail.Slug,
                DisplayName = _detail.DisplayName,
                Summary = _detail.Summary,
                IconUrl = _detail.IconUrl,
                AuthorsLabel = _detail.AuthorsLabel,
                VersionLabel = (VersionCombo.SelectedItem as ModVersion)?.VersionId ?? SiteVersionPolicy.EffectiveLatestVersionId(_detail),
                FileId = _chosenFile,
                HomepageUrl = _detail.HomepageUrl,
                SourceUrl = _detail.SourceUrl,
                AddedAt = DateTime.Now,
            });

            Report(true, $"已收藏「{_detail.DisplayName}」，可在左侧「收藏」页查看。");
        }

        UpdateFavoriteButton(key);
    }

    private void PopulateVersions(ModDetail detail)
    {
        // 历史记录按需展开，安装下拉框始终保留所有版本。
        if (_historyId != detail.Id)
        {
            DetailScroll.ScrollToTop();
            _historyId = detail.Id;
            _history.Clear();
        }
        // 缓存和联网结果常常相同，保留已有的富文本控件，只替换显示内容有变化的项。
        while (_history.Count > detail.Versions.Count) _history.RemoveAt(_history.Count - 1);
        for (var i = 0; i < _history.Count; i++)
        {
            var old = _history[i];
            var next = detail.Versions[i];
            if (old.VersionId != next.VersionId || old.VersionDate != next.VersionDate || old.Changelog != next.Changelog ||
                !old.Files.Select(f => (f.Name, f.Size)).SequenceEqual(next.Files.Select(f => (f.Name, f.Size))))
                _history[i] = next;
        }
        AppendHistory(detail, 0);

        var ordered = SiteVersionPolicy.OrderForDisplay(detail);

        var owner = (_remoteSource is { } source ? CacheIdOf(source) : _siteClient?.CatalogCacheId, _cacheScope, DetailCacheKey(detail));
        if (_selectionOwner != owner)
        {
            _selectionOwner = owner;
            _chosenVersion = _chosenFile = null;
        }
        _populatingSelection = true;
        try
        {
            VersionCombo.ItemsSource = ordered;
            VersionCombo.SelectedItem = detail.FindVersion(_chosenVersion);
            PopulateFiles(VersionCombo.SelectedItem as ModVersion);
        }
        finally { _populatingSelection = false; }
        RefreshInstallButton(resetStatus: true);
    }

    /// <summary>卡片和安装选择共用列表的推荐目标，详情提供历史及可选文件。</summary>
    private void SyncEffectiveLatestVersion(ModListItem item, ModDetail detail)
    {
        SiteVersionPolicy.UseListRecommendation(item, detail);
        var effective = SiteVersionPolicy.EffectiveLatestVersionId(detail);
        if (string.IsNullOrWhiteSpace(effective))
        {
            if (!detail.AllowDefaultVersion || SiteVersionPolicy.IsLevelLibrary(detail.Slug, detail.ResourceType)) item.LatestVersion = null;
            ApplyLocalState(item, detail);
            return;
        }

        if (!string.Equals(effective, item.LatestVersion?.VersionId, StringComparison.OrdinalIgnoreCase))
        {
            var version = detail.FindVersion(effective);
            item.LatestVersion = new ModLatestVersion
            {
                VersionId = effective,
                PublishedAt = version?.PublishedAt ?? item.LatestVersion?.PublishedAt,
            };
        }

        ApplyLocalState(item, detail);
    }

    private void MoreHistory_Click(object sender, RoutedEventArgs e)
    {
        if (_detail != null) AppendHistory(_detail, 3);
    }

    private void AppendHistory(ModDetail detail, int count)
    {
        foreach (var version in detail.Versions.Skip(_history.Count).Take(count)) _history.Add(version);
        var remaining = detail.Versions.Count - _history.Count;
        MoreHistory.Visibility = remaining > 0 ? Visibility.Visible : Visibility.Collapsed;
        MoreHistory.Content = _history.Count == 0
            ? $"查看更新日志与文件（共 {remaining} 个版本）"
            : $"显示更多版本（剩余 {remaining} 个）";
    }

    private void VersionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_populatingSelection) return;
        var selected = VersionCombo.SelectedItem as ModVersion;
        _chosenVersion = selected?.VersionId;
        // 只记住用户手选的文件。同版本重新上传时，自动选择应跟随新的首选包。
        _chosenFile = null;
        _populatingSelection = true;
        try { PopulateFiles(selected); }
        finally { _populatingSelection = false; }
        RefreshInstallButton(resetStatus: true);
    }

    private void FileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_populatingSelection || VersionCombo.SelectedItem is not ModVersion selected) return;
        _chosenVersion = selected.VersionId;
        _chosenFile = (FileCombo.SelectedItem as ModVersionFile)?.Id;
        RefreshInstallButton(resetStatus: true);
    }

    private void RefreshInstallButton(bool resetStatus = false)
    {
        if (_installing || _detail is null || ModList.SelectedItem is not ModListItem item) return;
        var mod = _remoteDetail?.Mod;
        var selected = VersionCombo.SelectedItem as ModVersion;
        var (label, reason) = mod switch
        {
            { } m when !m.ResourceType.Equals("mod", StringComparison.OrdinalIgnoreCase) =>
                ("不是 Mod", $"这是 {_remoteSource?.DisplayName} 上的「{ResourceTypeLabel(m.ResourceType)}」，请打开原站页面手动下载。"),
            { Loader: ModLoader.MelonLoader } => ("需要 MelonLoader", "这个 Mod 需要 MelonLoader，Aurora 目前只支持 UMM。请到发布页确认加载器和版本。"),
            _ when selected == null && _chosenVersion != null => ("请重选版本", "原选版本已不可用，请重新选择版本。"),
            _ when selected == null => ("请选择版本", "没有可默认安装的版本，请手动选择或刷新列表。"),
            _ when !selected.HasInstallFile => ("暂无安装包", "该版本暂无可用的 UMM 安装包，请选择其他版本或到原站查看。"),
            _ when mod == null && FileCombo.SelectedItem == null => ("请重选文件", "原选文件已不可用，请重新选择文件。"),
            _ when item.LocalState == "可更新" && selected == _detail.FindVersion() => ("更新", ""),
            _ => (item.LocalState == null ? "安装" : "重新安装", ""),
        };
        InstallButton.Content = label;
        InstallButton.IsEnabled = reason.Length == 0;
        if (resetStatus || reason.Length > 0) InstallStatusText.Text = reason;
    }

    /// <summary>
    /// 同一版本可能提供多个文件（例如 x64 / x86、不同加载器或不同游戏版本）。
    /// 仅显示可供 UMM 安装的文件，保留同一版本的不同变体。
    /// </summary>
    private void PopulateFiles(ModVersion? version)
    {
        var files = version?.Files.Where(f => f.CanInstall).ToList() ?? [];
        FileCombo.ItemsSource = files;
        FileCombo.SelectedItem = version?.FindFile(_chosenFile);
        FileCombo.IsEnabled = files.Count > 1 || FileCombo.SelectedItem == null;
        FileRow.Visibility = files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Search_Click(object sender, RoutedEventArgs e) => _ = SearchAsync(1);

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        AppServices.Updates.RefreshCatalog();
        _ = SearchAsync(1);
    }

    private void LoadMore_Click(object sender, RoutedEventArgs e) => _ = LoadMoreAsync();

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        _ = SearchAsync(1);
    }

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = SearchAsync(1);
        }
    }
}
