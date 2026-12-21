using AdofaiModManager.Models;
using AdofaiModManager.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace AdofaiModManager.Linux;

internal sealed partial class MainWindow
{
    private readonly StackPanel _versionHints = Column();

    private void ShowVersionHints()
    {
        _versionHints.Children.Clear();
        if (_release is { } update && update.Version != Config.SkippedAppVersion)
            _versionHints.Children.Add(Card(Pair(Signal("Aurora " + update.Version + " 可用"),
                Row(AsyncButton("下载并校验", () => DownloadAuroraAsync(update)),
                    ActionButton("忽略此版本", () =>
                    {
                        Config.SkippedAppVersion = update.Version;
                        AppServices.Settings.Save();
                        ShowVersionHints();
                    })))));
        if (_recommendedKernel is { } version && version != Config.SkippedKernelVersion &&
            Game is { } game && new LoaderService(game.Path).Detect() is { IsInstalled: true } status &&
            KernelService.CompareVersions(version, status.LoaderVersion) > 0)
            _versionHints.Children.Add(Card(Pair(Signal("UMM 内核 " + version + " 可用"),
                Row(ActionButton("查看内核", () => Navigate(Tab.Loader)),
                    ActionButton("忽略此版本", () =>
                    {
                        Config.SkippedKernelVersion = version;
                        AppServices.Settings.Save();
                        ShowVersionHints();
                    })))));
        _versionHints.IsVisible = _versionHints.Children.Count > 0;
    }

    private void HomePage()
    {
        Body.Children.Add(_versionHints);
        ShowVersionHints();
        var game = Game;
        var image = new Image { Stretch = Stretch.UniformToFill };
        _art = new LaunchArt(image);
        var hero = new Grid { Height = 294, ClipToBounds = true };
        hero.Children.Add(image);
        hero.Children.Add(new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#DF07142D"), 0), new GradientStop(Color.Parse("#0007142D"), .87) }
            }
        });
        var platform = game == null ? "A DANCE OF FIRE AND ICE" : SteamGameLocator.IsProton(game.Path) ? "STEAM  /  PROTON" : "LINUX  /  NATIVE";
        var heading = Column(
            new TextBlock { Text = platform, Foreground = Brush.Parse("#B3E9E0"), FontSize = 13, LetterSpacing = 1.8 },
            new TextBlock { Text = "冰与火之舞", FontSize = 38, FontWeight = FontWeight.Bold, Foreground = Brushes.White },
            new TextBlock
            {
                Text = game == null ? "选择游戏目录，开始管理 Mod" : $"{game.Name}    ·    游戏版本 {AppServices.GameVersion ?? "未知"}",
                Foreground = Brush.Parse("#DAE7FF"), TextTrimming = TextTrimming.CharacterEllipsis
            });
        heading.VerticalAlignment = VerticalAlignment.Center;
        heading.Margin = new Thickness(34, 0);
        hero.Children.Add(heading);
        Body.Children.Add(new Border { CornerRadius = new CornerRadius(16), ClipToBounds = true, Child = hero });

        if (Catalog.Items.Count > 0)
        {
            var choices = Choices(Catalog.Items.Select(x => x.Name), Config.GameInstances.IndexOf(Catalog.Active!));
            choices.SelectionChanged += async (_, _) => await GuardAsync(() =>
            {
                if (choices.SelectedIndex >= 0 && choices.SelectedIndex < Catalog.Items.Count)
                    SelectGame(Catalog.Items[choices.SelectedIndex]);
                return Task.CompletedTask;
            });
            Actions.Children.Add(choices);
        }
        if (game == null)
        {
            var start = AsyncButton("选择游戏目录", () => AddInstanceAsync(), true);
            start.Margin = new Thickness(0, 22, 0, 0);
            heading.Children.Add(start);
            Body.Children.Add(Card(TitleText("首次设置"),
                Text("1    在版本管理中选择 Steam 安装目录，也可以粘贴绝对路径。"),
                Text("2    在 UMM 环境中安装加载器，按提示设置 Steam 启动选项。"),
                Text("3    在设置中选择 Mod 来源，或从本地 ZIP 安装。"),
                Row(ActionButton("版本管理", () => Navigate(Tab.Instances)), ActionButton("浏览在线 Mod", () => Navigate(Tab.Online)))));
            if (Catalog.Active != null) Report("当前实例的目录已失效，请在版本管理中重新定位。");
            RefreshLaunchState();
            return;
        }

        Actions.Children.Add(ActionButton("打开游戏目录", () => OpenDirectory(game.Path)));
        var loader = new LoaderService(game.Path);
        var steam = GameLaunch.IsSteamInstall(game.Path);
        var proton = SteamGameLocator.IsProton(game.Path);
        var useSteam = proton || steam && game.PreferSteam;
        _canLaunch = !proton || steam;
        _launch = AsyncButton("启动游戏", async () =>
        {
            var started = await GameLaunch.StartAsync(loader, useSteam);
            Report(started ? "已发出启动请求。" : "游戏已经在运行。");
            RefreshLaunchState();
        }, true);
        _launch.FontSize = 17;
        _launch.IsEnabled = false;
        _launch.MinWidth = 148;
        _launch.Height = 48;
        var buttons = Row(_launch);
        buttons.Margin = new Thickness(0, 20, 0, 0);
        if (steam && !proton)
        {
            var mode = Choices(["Steam 启动", "直接启动"], useSteam ? 0 : 1);
            mode.SelectionChanged += async (_, _) => await GuardAsync(() =>
            {
                useSteam = game.PreferSteam = mode.SelectedIndex == 0;
                AppServices.SaveInstance(false);
                return Task.CompletedTask;
            });
            buttons.Children.Add(mode);
        }
        heading.Children.Add(buttons);
        RefreshLaunchState();

        var state = loader.Detect();
        // 首页计数和启动时检查更新共用同一次只读扫描，避免在 UI 线程重复解析所有清单。
        var scan = _homeScan = Task.Run(() => new ModService(game.Path).Scan(false));
        var updates = AppServices.Updates;
        var cards = new UniformGrid { Columns = 3 };
        TextBlock Metric(string label, string value, Tab destination)
        {
            var button = ActionButton("", () => Navigate(destination));
            button.Classes.Add("metric");
            var text = TitleText(value);
            button.Content = Column(Muted(label), text);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.Margin = new Thickness(4, 0);
            button.Padding = new Thickness(16);
            cards.Children.Add(button);
            return text;
        }
        var count = _installedCount = Metric("已安装 Mod", "正在读取…", Tab.Installed);
        _ = GuardAsync(async () =>
        {
            try
            {
                var mods = await scan;
                if (scan != _homeScan || updates != AppServices.Updates) return;
                count.Text = $"{mods.Count} 个";
                updates.ReconcileInstalled(mods);
                if (_updateCount != null && updates.HasChecked) _updateCount.Text = $"{updates.UpdatableCount} 个";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppPaths.AppendDebugLog($"[scan] {ex.Message}");
                if (scan == _homeScan) count.Text = "读取失败";
            }
        });
        _updateCount = Metric("可更新 Mod", updates.HasChecked ? $"{updates.UpdatableCount} 个" : "尚未检查", Tab.Installed);
        Metric("UMM 内核", LoaderLabel(state), Tab.Loader);
        Body.Children.Add(Pair(TitleText("游戏环境"), AsyncButton("检查更新", () => CheckModsAsync(true))));
        Body.Children.Add(cards);
        if (!Config.HasCompletedSetup)
            Body.Children.Add(Card(TitleText("完成设置"), Muted("安装 UMM 后即可加载 Mod。你可以随时在设置中调整 Mod 来源。"),
                Row(ActionButton("UMM 环境", () => Navigate(Tab.Loader), true),
                    ActionButton("选择来源", () => Navigate(Tab.Settings)),
                    ActionButton("完成", () => { Config.HasCompletedSetup = true; AppServices.Settings.Save(); Navigate(Tab.Home); }))));
        if (proton && !steam) Report("此实例是 Windows 版。请将它放在可识别的 Steam 库中，再使用 Proton 启动。");
        else if (useSteam && state.IsInstalled) Report("使用 Steam 加载 UMM 时，请先在游戏属性中填写「UMM 环境」页的启动选项。");
    }

    private void RefreshLaunchState()
    {
        if (_polling || _art == null) return;
        _ = GuardAsync(async () =>
        {
            // /proc 下可能有数千个进程。一次只跑一个检查，完成后只更新当前页面。
            _polling = true;
            bool running;
            try { running = await Task.Run(SteamGameLocator.IsGameRunning); }
            finally { _polling = false; }
            if (_lifetime.IsCancellationRequested || _art == null) return;
            var pending = GameLaunch.IsPending(running);
            _art.SetPlaying((_tab == Tab.Home || _previewRequested) && !running && !pending && WindowState != WindowState.Minimized);
            if (_launch == null) return;
            _launch.IsEnabled = _canLaunch && !running && !pending;
            _launch.Content = running ? "游戏运行中" : pending ? "正在启动…" : "启动游戏";
        });
    }

    private void SelectGame(GameInstance item)
    {
        if (Catalog.Active == item) return;
        if (AppServices.InstanceBusy) throw new InvalidOperationException("请等待当前文件操作完成。");
        Catalog.Activate(item);
        AppServices.SaveInstance(true);
        Navigate(_tab);
    }

    private async Task AddInstanceAsync(GameInstance? relocate = null)
    {
        var path = Input("游戏安装目录的绝对路径", relocate?.Path);
        var browse = AsyncButton("浏览…", async () =>
        {
            var window = GetTopLevel(path)!;
            var selected = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择游戏目录" });
            if (selected.FirstOrDefault()?.TryGetLocalPath() is { } folder) path.Text = folder;
        });
        if (!await ConfirmAsync(relocate == null ? "添加实例" : "重新定位",
                "请选择包含 ADanceOfFireAndIce 或 A Dance of Fire and Ice.exe 的目录。", "保存", Pair(path, browse))) return;
        RegisterGame(path.Text ?? "", relocate);
    }

    private void RegisterGame(string path, GameInstance? relocate = null)
    {
        var item = Catalog.Register(path, relocate);
        AppServices.SaveInstance(item == Catalog.Active);
        Navigate(_tab);
        Report($"已保存「{item.Name}」。");
    }

    private void InstancesPage()
    {
        Actions.Children.Add(ActionButton("重新扫描", () => Navigate(Tab.Instances)));
        Actions.Children.Add(AsyncButton("添加实例", () => AddInstanceAsync(), true));
        Body.Children.Add(Muted("每个实例单独记忆启动方式和版本号。移除记录会保留游戏和 Mod 文件。"));
        foreach (var path in AppServices.GameLocator.FindCandidates().Where(p => Catalog.Find(p) == null))
            Body.Children.Add(Card(Signal("发现 Steam 安装"), Pair(Text(path), ActionButton("添加", () => RegisterGame(path)))));
        if (Catalog.Items.Count == 0) Body.Children.Add(Card(TitleText("尚未登记游戏目录"), Muted("可添加原生 Linux 版或 Steam 中使用 Proton 的 Windows 版。")));
        foreach (var item in Catalog.Items)
        {
            var valid = InstanceCatalog.Valid(item.Path);
            var select = ActionButton(item == Catalog.Active ? "当前实例" : "切换", () => SelectGame(item), true);
            select.IsEnabled = valid && item != Catalog.Active;
            var label = !valid ? "目录失效" : SteamGameLocator.IsProton(item.Path) ? "Proton" : "Linux 原生";
            var edit = AsyncButton("编辑", async () =>
            {
                var name = Input("实例名称", item.Name);
                var version = Input("游戏版本，留空自动读取", item.GameVersionOverride);
                if (!await ConfirmAsync("编辑实例", "名称最多 64 个字符。手动填写的游戏版本会用于匹配 Mod。", "保存",
                    Column(name, version))) return;
                if (name.Text?.Trim() is not { Length: > 0 and <= 64 } title) throw new InvalidOperationException("请输入有效的实例名称。");
                item.Name = title;
                item.GameVersionOverride = string.IsNullOrWhiteSpace(version.Text) ? null : version.Text.Trim();
                if (Catalog.Active == item) Catalog.Activate(item);
                AppServices.SaveInstance(item == Catalog.Active);
                Navigate(Tab.Instances);
            });
            var remove = AsyncButton("移除记录", async () =>
            {
                if (!await ConfirmAsync($"移除「{item.Name}」", "保留游戏、Mod 和配置文件。", "移除记录")) return;
                var active = item == Catalog.Active;
                Catalog.Remove(item);
                AppServices.SaveInstance(active);
                Navigate(Tab.Instances);
            });
            Body.Children.Add(Card(Pair(TitleText(item.Name), Signal(label)), Muted(item.Path),
                Row(select, edit, AsyncButton("重新定位", () => AddInstanceAsync(item)), remove)));
        }
    }

    private static string LoaderLabel(LoaderStatus status) => status.IsInstalled
        ? (string.IsNullOrWhiteSpace(status.LoaderVersion) ? "已安装" : KernelService.ToDisplayVersion(status.LoaderVersion))
        : status.IsPartial ? "需要修复" : "未安装";

    private void LoaderPage()
    {
        if (NeedsGame()) return;
        var loader = new LoaderService(Game!.Path);
        var bootstrap = new KernelBootstrapper(loader);
        var kernel = bootstrap.Kernel;
        var state = loader.Detect();
        Actions.Children.Add(ActionButton("重新检测", () => Navigate(Tab.Loader)));
        Body.Children.Add(Card(Pair(TitleText("UnityModManager"), Signal(LoaderLabel(state))), Muted(loader.LoaderPath),
            Row(AsyncButton("安装或修复内置版", () => WriteAsync("部署内置内核", () => Task.Run(bootstrap.InstallBundled)), true),
                AsyncButton("从资源站更新", () => WriteAsync("下载内核", () => bootstrap.InstallFromSiteAsync(SiteClient()))),
                AsyncButton("导入 ZIP", async () =>
                {
                    if (await PickFileAsync("选择 UMM 内核包", "*.zip", "*.ZIP") is not { } zip) return;
                    await WriteAsync("导入并部署内核", async () =>
                    {
                        var (imported, message) = await kernel.ImportAsync(zip, allowLocalFile: true);
                        return imported == null ? new InstallResult(false, message) : kernel.Deploy(imported);
                    });
                }))));
        var options = Input("", loader.SteamLaunchOptions);
        options.IsReadOnly = true;
        Body.Children.Add(Card(TitleText("Steam 启动选项"),
            Text("在 Steam 中打开游戏的「属性 → 通用」，将以下内容填入启动选项。卸载 UMM 后请移除这段内容。"),
            Pair(options, AsyncButton("复制", async () =>
            {
                if (Clipboard == null) throw new InvalidOperationException("系统剪贴板不可用，请手动复制。");
                await Clipboard.SetTextAsync(loader.SteamLaunchOptions);
                Report("已复制启动选项。");
            })), Muted(loader.IsNativeLinux ? "原生 Linux 版通过 Aurora 直接启动时会自动加载 UMM。" : "此实例需通过 Steam 和 Proton 启动。")));
        var versions = kernel.GetLocalKernels();
        var actions = Row();
        if (versions.Count > 0)
        {
            var choices = Choices(versions.Select(k => $"{k.Version}   ·   " + (k.Source switch
            {
                "bundled" => "内置", "snapshot" => "备份", _ => "本地"
            })));
            actions.Children.Add(choices);
            actions.Children.Add(AsyncButton("部署", () =>
            {
                var selected = versions[choices.SelectedIndex];
                return WriteAsync("部署内核", () => Task.Run(() => kernel.Deploy(selected)));
            }));
        }
        actions.Children.Add(AsyncButton("回滚", () => WriteAsync("回滚内核", () => Task.Run(kernel.Rollback))));
        actions.Children.Add(AsyncButton("卸载 UMM", async () =>
        {
            if (await ConfirmAsync("卸载 UMM", "保留已安装的 Mod 文件。卸载后请同时移除 Steam 中的 UMM 启动选项。", "卸载"))
                await WriteAsync("卸载加载器", () => Task.Run(loader.Uninstall));
        }));
        Body.Children.Add(Card(TitleText("本地内核"), actions));
    }
}
