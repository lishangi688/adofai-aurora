using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AdofaiModManager.Linux;

internal sealed partial class MainWindow
{
    private string? _lastSource;

    private static AdofaiToolsClient SiteClient() => AppServices.CreateApiClient()
        ?? throw new InvalidOperationException("请在设置中填写资源站地址。");

    private static IRemoteSource FindSource(string id) => id is "adofaitools" or "site"
        ? new AdofaiToolsSource(SiteClient(), displayName: AppServices.SiteDisplayName)
        : RemoteSources.ById(id) ?? throw new InvalidOperationException("此来源已不可用，请检查来源设置。");

    private void OnlinePage()
    {
        var sources = RemoteSources.Choices.Select(c => c.Source ?? FindSource("adofaitools")).ToList();
        if (sources.Count == 0)
        {
            Body.Children.Add(Card(TitleText("尚未启用来源"), ActionButton("选择来源", () => Navigate(Tab.Settings))));
            return;
        }

        var sourceBox = Choices(sources.Select(s => s.DisplayName), Math.Max(0, sources.FindIndex(s => s.Id == _lastSource)));
        var source = sources[sourceBox.SelectedIndex];
        var query = Input("搜索名称、作者或关键词");
        var category = Choices(["全部分类"]);
        var sort = Choices(["最近更新", "下载量", "收藏数", "名称"]);
        var results = Column();
        var credit = ActionButton("来源", () => ExternalLinks.Open(source.SiteUrl));
        Actions.Children.Add(sourceBox);
        Body.Children.Add(Pair(query, AsyncButton("搜索", () => LoadAsync(1), true)));
        Body.Children.Add(Pair(Row(category, sort), credit));
        Body.Children.Add(results);

        void UpdateSource()
        {
            source = sources[sourceBox.SelectedIndex];
            _lastSource = source.Id;
            category.ItemsSource = new[] { "全部分类" }.Concat(source.Categories).ToArray();
            category.SelectedIndex = 0;
            credit.Content = "数据来自 " + source.DisplayName + " ↗";
            credit.IsEnabled = ExternalLinks.IsAllowed(source.SiteUrl);
            sort.ItemsSource = source switch
            {
                AdofaiToolsSource => new[] { "最近更新", "下载量", "收藏数" },
                ModlistSource => new[] { "最近更新", "下载量", "名称" },
                _ => new[] { "最近更新", "下载量", "收藏数", "名称" }
            };
            sort.SelectedIndex = 0;
        }

        Task LoadAsync(int page) => FetchAsync("正在读取 " + source.DisplayName + "…", async token =>
        {
            results.Children.Clear();
            var from = source;
            var request = new RemoteModQuery(page, 20, query.Text?.Trim(),
                category.SelectedIndex > 0 ? category.SelectedItem as string : null,
                sort.SelectedItem switch
                {
                    "下载量" => RemoteSort.Downloads,
                    "收藏数" => RemoteSort.Favorites,
                    "名称" => RemoteSort.Name,
                    _ => RemoteSort.Updated
                });
            var data = await from.GetModsAsync(request, token);
            token.ThrowIfCancellationRequested();
            var installed = Game is { } game
                ? await Task.Run(() => new ModService(game.Path).Scan(false), token) : [];
            token.ThrowIfCancellationRequested();
            var index = new FavoriteInstallIndex(installed);
            foreach (var item in data.Items)
            {
                var key = from.Id == "adofaitools" ? item.Id : $"{from.Id}:{item.Slug}";
                var favorite = new FavoriteMod { Slug = item.Slug, DisplayName = item.Name };
                var mapped = AppServices.InstallMap.GetUmmId(key);
                var state = index.Contains(favorite, mapped) ? "已安装" : "";
                var local = installed.FirstOrDefault(m => string.Equals(m.Id, mapped ?? item.Slug, StringComparison.OrdinalIgnoreCase));
                if (local?.Version != null && VersionScheme.IsRemoteNewer(local.Version, item.LatestVersion))
                    state = "可更新";
                var badge = Signal(state);
                var open = AsyncButton("查看详情", async () =>
                {
                    if (!await ShowDetailAsync(from, item.Slug, item.ResourceType)) return;
                    if (Game is not { } active || AppServices.InstallMap.GetUmmId(key) is not { } id) return;
                    var current = await Task.Run(() => new ModService(active.Path).Scan(false).FirstOrDefault(m =>
                        string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)));
                    if (_tab == Tab.Online && Game == active && current != null)
                        badge.Text = VersionScheme.IsRemoteNewer(current.Version, item.LatestVersion) ? "可更新" : "已安装";
                });
                var date = RemoteCatalog.ToListItem(item).ListDate?.Label;
                var header = Pair(ModTitle(item.Name, item.IconUrl), Row(badge, open));
                var summary = Muted(item.Summary);
                summary.MaxLines = 2;
                summary.TextTrimming = TextTrimming.CharacterEllipsis;
                var meta = new[] { item.LatestVersion, item.Authors, date, $"{item.Downloads:N0} 次下载",
                    item.Loader == ModLoader.MelonLoader ? "MelonLoader" : null };
                results.Children.Add(Card(header, summary, Muted(string.Join("    ·    ", meta.Where(s => !string.IsNullOrWhiteSpace(s))))));
            }
            if (data.Items.Count == 0) results.Children.Add(Card(Text("没有找到匹配的 Mod。")));
            var previous = AsyncButton("上一页", () => LoadAsync(page - 1));
            var next = AsyncButton("下一页", () => LoadAsync(page + 1));
            previous.IsEnabled = page > 1;
            next.IsEnabled = data.Items.Count > 0 && page * data.PageSize < data.Total;
            results.Children.Add(Pair(Muted($"第 {page} 页    ·    共 {data.Total} 个条目"), Row(previous, next)));
            Viewport.Offset = default;
            Report($"已从 {from.DisplayName} 获取 {data.Items.Count} 个条目。");
        });

        UpdateSource();
        sourceBox.SelectionChanged += async (_, _) =>
        {
            if (sourceBox.SelectedIndex < 0) return;
            UpdateSource();
            await GuardAsync(() => LoadAsync(1));
        };
        query.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter) await GuardAsync(() => LoadAsync(1));
        };
        _ = GuardAsync(() => LoadAsync(1));
    }

    private void FavoritesPage()
    {
        var favorites = AppServices.Favorites;
        if (favorites.Items.Count == 0)
        {
            Body.Children.Add(Card(TitleText("尚未收藏 Mod"), Muted("打开在线 Mod 的详情页即可收藏。"),
                ActionButton("浏览在线 Mod", () => Navigate(Tab.Online), true)));
            return;
        }

        Actions.Children.Add(ActionButton("刷新", () => Navigate(Tab.Favorites)));
        const string scanning = "正在读取收藏的安装状态…";
        _ = GuardAsync(() => FetchAsync(scanning, async token =>
        {
            var index = Game is { } game
                ? await Task.Run(() => new FavoriteInstallIndex(new ModService(game.Path).Scan(false)), token) : null;
            token.ThrowIfCancellationRequested();
            RenderFavorites(index);
            if (Status.Text == scanning) Report("");
        }));
    }

    private void RenderFavorites(FavoriteInstallIndex? index)
    {
        var favorites = AppServices.Favorites;
        foreach (var item in favorites.Items.OrderByDescending(item => item.AddedAt))
        {
            var installed = index?.Contains(item, AppServices.InstallMap.GetUmmId(item.SiteId)) == true;
            var actions = Row(AsyncButton(installed ? "已安装 · 详情" : "查看版本", () =>
                ShowDetailAsync(FindSource(item.SourceId), item.Slug, item.ResourceType ?? "MOD", preferred: item.VersionLabel)),
                ActionButton("取消收藏", () => { favorites.Remove(item.SiteId); Navigate(Tab.Favorites); }));
            Body.Children.Add(Card(Pair(ModTitle(item.DisplayName, item.IconUrl), actions),
                Muted($"{item.SourceId}    ·    {item.Subtitle}"), Text(item.Summary)));
        }
    }

    // 默认站点和兼容站点提供文件变体与哈希，保留原始详情以便使用 SiteInstaller 完整校验。
    private async Task<bool> ShowDetailAsync(IRemoteSource source, string slug, string type, string? expectedId = null, string? preferred = null)
    {
        ModDetail? detail = null;
        RemoteModDetail? remote = null;
        var loaded = await FetchAsync("正在读取版本和文件…", async token =>
        {
            if (source is AdofaiToolsSource site)
                detail = await site.Client.GetModDetailAsync(type, slug, token);
            else
            {
                remote = await source.GetModDetailAsync(slug, token) ?? throw new InvalidOperationException("未找到 Mod 详情。");
                detail = RemoteCatalog.ToDetail(remote);
            }
            token.ThrowIfCancellationRequested();
            Report("");
        });
        if (!loaded || detail == null || _lifetime.IsCancellationRequested) return false;

        var key = source.Id == "adofaitools" ? detail.Id : $"{source.Id}:{slug}";
        var targetId = expectedId ?? AppServices.InstallMap.GetUmmId(key);
        var saved = AppServices.Favorites.Contains(key);
        var dialog = new Window
        {
            Title = detail.DisplayName, Width = 690, Height = 620, MinWidth = 520, MinHeight = 400,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        var versions = detail.Versions;
        var platform = Game == null ? "linux" : RemoteInstaller.Platform(Game.Path);
        var current = detail.FindVersion(preferred);
        var version = Choices(versions.Select(v => v.VersionId ?? v.Id), current == null ? -1 : versions.IndexOf(current));
        var files = Choices([], -1);
        files.MaxWidth = 335;
        var notes = Muted("");
        var warning = Signal("");
        var download = ActionButton("安装所选版本", () => dialog.Close(true), true);
        var favorite = ActionButton(saved ? "取消收藏" : "收藏", () =>
        {
            if (saved) AppServices.Favorites.Remove(key);
            else AppServices.Favorites.Add(new FavoriteMod
            {
                SiteId = key, SourceId = source.Id, Slug = slug, ResourceType = type,
                DisplayName = detail.DisplayName, AuthorsLabel = detail.AuthorsLabel,
                Summary = detail.Summary, IconUrl = detail.IconUrl, VersionLabel = detail.LatestVersion?.VersionId,
                HomepageUrl = detail.HomepageUrl, SourceUrl = detail.SourceUrl
            });
            saved = !saved;
            if (_tab == Tab.Favorites) Navigate(Tab.Favorites);
        });
        favorite.Click += (_, _) => favorite.Content = saved ? "取消收藏" : "收藏";
        var links = Row(favorite);
        if ((source.ModPageUrl(slug) ?? detail.HomepageUrl ?? detail.SourceUrl ?? source.SiteUrl) is { } page && ExternalLinks.IsAllowed(page))
            links.Children.Add(ActionButton(source.DisplayName + " ↗", () => ExternalLinks.Open(page)));

        void UpdateSelection()
        {
            var selected = version.SelectedIndex;
            var v = selected >= 0 ? versions[selected] : null;
            var variants = v?.Files ?? [];
            files.ItemsSource = variants.Select(f => $"{f.Name ?? f.Id}  {f.SizeLabel}").ToArray();
            files.IsVisible = remote == null && variants.Count > 0;
            var pref = Config.ModFileChoices?.GetValueOrDefault(targetId ?? key);
            // 同一用户可能在原生版和 Proton 之间切换。上次选中的变体只有在当前平台兼容时才能沿用。
            files.SelectedIndex = PreferredVariant(v, platform, pref);
            notes.Text = v == null ? "" : $"{v.VersionDate?.Label}   {v.Changelog}".Trim();
            CheckFile();
        }

        void CheckFile()
        {
            var i = version.SelectedIndex;
            var rv = i >= 0 ? remote?.Versions[i] : null;
            var file = i >= 0 && files.SelectedIndex >= 0 && files.SelectedIndex < versions[i].Files.Count
                ? versions[i].Files[files.SelectedIndex] : null;
            warning.Text = Game == null ? "请先在版本管理中添加游戏目录。"
                : i < 0 && versions.Count > 0 ? "目标版本已不可用，请重新选择版本。"
                : i < 0 || (remote == null && file == null) ? "没有可下载的文件。"
                : remote != null && !remote.Mod.ResourceType.Equals("mod", StringComparison.OrdinalIgnoreCase)
                    ? "这不是 UMM Mod，请前往来源站查看安装说明。"
                : remote?.Mod.Loader == ModLoader.MelonLoader || file != null && !SupportsUmm(file) ? "此文件不支持 UMM。"
                : file != null && !file.CanInstall ? "该文件没有下载标识，请刷新后重试。"
                : file != null && ModLoaderHeuristics.MatchPlatform(file.Name, platform) == PlatformMatch.Incompatible
                    ? $"此文件不适用于当前实例，请选择 {platform} 或通用安装包。"
                : rv?.Platforms.Count > 0 && !rv.Platforms.Contains(platform, StringComparer.OrdinalIgnoreCase)
                    ? $"此版本仅提供 {string.Join(", ", rv.Platforms)} 文件，当前实例需要 {platform}。"
                : "";
            download.IsEnabled = warning.Text.Length == 0;
        }

        version.SelectionChanged += (_, _) => UpdateSelection();
        files.SelectionChanged += (_, _) => CheckFile();
        UpdateSelection();
        var description = !string.IsNullOrWhiteSpace(detail.Description) ? detail.Description : detail.Readme ?? detail.Summary ?? "";
        var content = Column(ModTitle(detail.DisplayName, detail.IconUrl), Muted($"{source.DisplayName}   ·   {detail.AuthorsLabel}"),
            links, TitleText("选择版本"), Row(version, files), notes, warning, ModDescription.Render(description));
        content.Margin = new Thickness(24);
        var actions = Row(ActionButton("关闭", () => dialog.Close(false)), download);
        actions.Margin = new Thickness(18);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(actions, Dock.Bottom);
        dialog.Content = new DockPanel { Children = { actions, new ScrollViewer { Content = content } } };
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(false); };
        if (!await dialog.ShowDialog<bool>(this)) return false;

        var chosen = versions[version.SelectedIndex];
        var service = new ModService(Game!.Path);
        var install = await WriteAsync("下载并安装 Mod", async () =>
        {
            if (remote != null)
                return await new RemoteInstaller(source, service).InstallAsync(remote.Mod, remote.Versions[version.SelectedIndex],
                    DownloadProgress(), expectedId: expectedId);
            var file = chosen.Files[files.SelectedIndex];
            var result = await new SiteInstaller(((AdofaiToolsSource)source).Client, service, key)
                .InstallAsync(detail, file, chosen.VersionId, DownloadProgress(), expectedId: expectedId);
            if (result.Success && result.ModId is { } id)
            {
                Config.ModFileChoices ??= new(StringComparer.OrdinalIgnoreCase);
                Config.ModFileChoices[id] = VariantKey(file.Name, chosen.VersionId);
                AppServices.Settings.Save();
            }
            return result;
        });
        return install.Success;
    }

    internal static bool SupportsUmm(ModVersionFile file) => file.SupportsUmm;

    internal static int PreferredVariant(ModVersion? version, string platform, string? preferredKey)
    {
        if (version == null || version.Files.Count == 0) return -1;
        var remembered = version.Files.FindIndex(file => file.CanInstall &&
            ModLoaderHeuristics.MatchPlatform(file.Name, platform) != PlatformMatch.Incompatible &&
            string.Equals(VariantKey(file.Name, version.VersionId), preferredKey, StringComparison.OrdinalIgnoreCase));
        if (remembered >= 0) return remembered;
        // 无可安装文件时仍展示首项及不兼容的原因，安装按钮由 CheckFile 禁用。
        var file = SiteInstaller.PreferredFileFor(version, platform);
        return file == null ? 0 : version.Files.IndexOf(file);
    }

    internal static string VariantKey(string? name, string? version) =>
        string.IsNullOrWhiteSpace(version) ? (name ?? "").Trim() : (name ?? "").Trim().Replace(version.Trim(), "", StringComparison.OrdinalIgnoreCase);
}
