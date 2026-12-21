using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;
using Avalonia.Controls;

namespace AdofaiModManager.Linux;

internal sealed partial class MainWindow
{
    private void InstalledPage()
    {
        if (NeedsGame()) return;
        var service = new ModService(Game!.Path);
        var recover = !GameLaunch.IsPending(false);
        Actions.Children.Add(ActionButton("刷新", () => Navigate(Tab.Installed)));
        const string scanning = "正在读取已安装的 Mod…";
        _ = GuardAsync(() => FetchAsync(scanning, async token =>
        {
            // 恢复中断的安装也可能涉及磁盘写入。保持目录有效，切页后不再使用这次扫描的结果。
            using var lease = recover ? AppServices.HoldInstance() : null;
            var installed = await Task.Run(() => service.Scan(recover), token);
            token.ThrowIfCancellationRequested();
            AppServices.Updates.ReconcileInstalled(installed);
            RenderInstalled(service, installed);
            // 安装或检查成功时，保留调用方刚刚写入的结果提示。
            if (Status.Text == scanning) Report($"已安装 {installed.Count} 个 Mod。");
        }));
    }

    private void RenderInstalled(ModService service, IReadOnlyList<InstalledMod> installed)
    {
        var updates = AppServices.Updates;
        var version = AppServices.GameVersion;
        Actions.Children.Add(AsyncButton("检查更新", () => CheckModsAsync(true)));
        Actions.Children.Add(AsyncButton("安装本地 ZIP", async () =>
        {
            if (await PickFileAsync("安装本地 Mod", "*.zip", "*.ZIP") is { } file)
                await WriteAsync("安装本地 Mod", () => Task.Run(() => service.InstallFromZip(file)));
        }, true));

        var search = Input("按名称、ID 或作者搜索");
        var filter = Choices(["全部", "已启用", "已禁用", "可更新"]);
        Body.Children.Add(Pair(search, filter));
        foreach (var note in ModService.TakeRecoveryNotes()) Body.Children.Add(Signal(note));
        if (installed.Count == 0)
        {
            Body.Children.Add(Card(TitleText("还没有安装 Mod"), Muted("支持 UMM 格式的本地 ZIP，也可以从在线来源安装。"),
                ActionButton("浏览在线 Mod", () => Navigate(Tab.Online))));
            return;
        }

        var items = new List<(InstalledMod Mod, Border Card)>();
        var duplicates = installed.GroupBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var github = new GitHubUpdateService(AppServices.UpdateSources);
        foreach (var mod in installed.OrderByDescending(m => updates.Get(m)?.UpdateAvailable == true))
        {
            var update = updates.Get(mod);
            var toggle = AsyncButton(mod.IsEnabled ? "禁用" : "启用", () =>
                WriteAsync("更改启用状态", () => Task.Run(() => service.SetEnabled(mod, !mod.IsEnabled)), keepUpdates: true));
            var buttons = Row(toggle, ActionButton("目录", () => OpenDirectory(mod.FolderPath)),
                AsyncButton("绑定更新源", () => BindSourceAsync(mod)),
                AsyncButton("检查", () => CheckModsAsync(true, mod)),
                AsyncButton("卸载", async () =>
                {
                    if (await ConfirmAsync("卸载 " + mod.DisplayName, $"将移除此目录中的 Mod 及其配置文件。\n{mod.FolderPath}", "卸载"))
                        await WriteAsync("卸载 Mod", () => Task.Run(() => service.Uninstall(mod)));
                }));
            if (ExternalLinks.IsAllowed(mod.HomePage))
                buttons.Children.Add(ActionButton("主页", () => ExternalLinks.Open(mod.HomePage)));
            var details = Column(Pair(ModTitle(mod.DisplayName, updates.FindSiteMod(mod)?.IconUrl),
                Signal(mod.IsEnabled ? "已启用" : "已禁用")), Muted(mod.Subtitle));
            if (mod.ExtraInfo.Length > 0) details.Children.Add(Muted(mod.ExtraInfo));
            if (mod.Requirements is { Length: > 0 }) details.Children.Add(Muted(mod.RequirementsLabel));
            if (duplicates.Contains(mod.Id)) details.Children.Add(Signal("检测到相同 ID 的多个副本。当前目录为 " + mod.FolderName));
            if (!string.IsNullOrEmpty(version) && !string.IsNullOrEmpty(mod.GameVersion) &&
                KernelService.CompareVersions(version, mod.GameVersion) != 0)
                details.Children.Add(Signal($"此 Mod 声明支持游戏 {mod.GameVersion}，当前版本为 {version}。"));
            var source = github.ResolveSource(mod);
            if (source.Kind != UpdateSourceKind.None) details.Children.Add(Muted(source.Description));
            if (update != null)
            {
                var status = Text($"{update.Message}  {update.SecondaryNote}");
                details.Children.Add(update.UpdateAvailable
                    ? Pair(status, AsyncButton("更新 " + update.RemoteVersion, () => UpdateModAsync(mod, update), true))
                    : status);
            }
            details.Children.Add(buttons);
            var card = Card(details);
            items.Add((mod, card));
            Body.Children.Add(card);
        }

        void FilterList()
        {
            var query = search.Text?.Trim() ?? "";
            foreach (var (mod, card) in items)
                card.IsVisible = $"{mod.DisplayName} {mod.Id} {mod.Author}".Contains(query, StringComparison.OrdinalIgnoreCase)
                    && filter.SelectedIndex switch
                    {
                        1 => mod.IsEnabled,
                        2 => !mod.IsEnabled,
                        3 => updates.Get(mod)?.UpdateAvailable == true,
                        _ => true
                    };
            Report($"显示 {items.Count(i => i.Card.IsVisible)} / {installed.Count} 个 Mod");
        }
        search.TextChanged += (_, _) => FilterList();
        filter.SelectionChanged += (_, _) => FilterList();
    }

    private async Task BindSourceAsync(InstalledMod mod)
    {
        var box = Input("https://github.com/owner/repo", AppServices.UpdateSources.GetOverride(mod.Id));
        if (!await ConfirmAsync("绑定更新源", "填写可信的 GitHub 仓库或 Repository.json 地址。清空可恢复自动识别。", "保存", box)) return;
        var url = box.Text?.Trim();
        if (!string.IsNullOrEmpty(url) && !HttpUrl(url))
            throw new InvalidOperationException("请输入完整的 HTTP 或 HTTPS 地址。");
        AppServices.UpdateSources.SetOverride(mod.Id, url);
        AppServices.Updates.ClearMod(mod.Id);
        Navigate(Tab.Installed);
    }

    private async Task CheckModsAsync(bool force, InstalledMod? single = null,
        Task<IReadOnlyList<InstalledMod>>? initialScan = null)
    {
        if (Game is not { } game) return;
        var updates = AppServices.Updates;
        var count = 0;
        var loaded = await FetchAsync("正在检查更新…", async token =>
        {
            if (single != null)
            {
                await updates.CheckOneAsync(single, token, force);
                return;
            }

            var scan = initialScan ?? Task.Run(() => new ModService(game.Path).Scan(false), token);
            if (_tab == Tab.Home) _homeScan = scan;
            var mods = await scan;
            token.ThrowIfCancellationRequested();
            count = mods.Count;
            if (_installedCount != null) _installedCount.Text = $"{count} 个";
            await updates.CheckAllAsync(mods, new Progress<string>(name =>
            {
                // 最后一条进度消息可能在完成提示之后才到达。
                if (_request?.Token == token && !token.IsCancellationRequested) Report($"正在检查 {name}…");
            }), token, force);
        });

        if (!loaded || updates != AppServices.Updates) return;
        // 首页只更新计数，不重建背景解码器或再次扫描游戏目录。
        if (_tab == Tab.Installed) Navigate(_tab);
        if (_updateCount != null) _updateCount.Text = $"{updates.UpdatableCount} 个";
        Report(single == null && count == 0 ? "当前实例没有需要检查的 Mod。" : single == null
            ? $"检查完成，{updates.UpdatableCount} 个 Mod 可更新。"
            : updates.Get(single)?.Message ?? "检查完成。");
    }

    private async Task UpdateModAsync(InstalledMod mod, UpdateCheckResult result)
    {
        if (result.DownloadUrl is { Length: > 0 } url)
        {
            if (!HttpUrl(url)) throw new InvalidOperationException("更新源返回了不支持的下载链接。");
            if (!await ConfirmAsync("更新 " + mod.DisplayName, $"{result.SourceLabel}  ·  {result.FileName ?? result.RemoteVersion}", "下载并安装")) return;
            var service = new ModService(Game!.Path);
            var platform = RemoteInstaller.Platform(service.GamePath);
            var attempt = await WriteAsync("下载并更新", () => service.InstallFromUrlAsync(
                url, DownloadProgress(), expectedId: mod.Id,
                validateResponse: response => RemoteInstaller.Validate(response, result.FileName ?? "",
                    result.SourceLabel ?? "更新源", platform)));
            if (attempt.Success || !result.HasSiteFallback) return;
            if (!await ConfirmAsync("从备用来源获取", attempt.Message, "查看资源站版本")) return;
        }
        if (result.RemoteSourceId != null && result.RemoteSlug != null)
            await ShowDetailAsync(FindSource(result.RemoteSourceId), result.RemoteSlug, "mod", mod.Id, result.RemoteVersion);
        else if (result.SiteSlug != null)
            await ShowDetailAsync(FindSource("adofaitools"), result.SiteSlug, result.SiteResourceType ?? "MOD", mod.Id,
                result.SiteVersion ?? result.RemoteVersion);
        else Report("此更新没有可下载的文件，请前往作者主页查看。");
    }

    private IProgress<int> DownloadProgress() => new Progress<int>(percent =>
    {
        if (_writing) Report($"正在下载  {percent}%");
    });
}
