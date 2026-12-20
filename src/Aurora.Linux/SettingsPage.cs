using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace AdofaiModManager.Linux;

internal sealed partial class MainWindow
{
    private static bool HttpUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0;

    private async Task<string?> PickDirectoryAsync(string title)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    private void SettingsPage()
    {
        var theme = Choices(["跟随系统", "浅色", "深色"], Config.Theme switch { "Light" => 1, "Dark" => 2, _ => 0 });
        var startup = Check("启动时检查 Aurora、UMM 和已安装 Mod 的更新", Config.CheckUpdatesOnStartup);
        var github = Check("检查更新时同时查询 GitHub", Config.CheckGitHubUpdates);
        var logging = Check("记录诊断日志", Config.DiagnosticLogging);
        var image = new Image { Stretch = Stretch.UniformToFill, Height = 135 };
        _art = new LaunchArt(image);
        var play = ActionButton("播放预览", () => { _previewRequested = !_previewRequested; RefreshLaunchState(); });
        play.Click += (_, _) => play.Content = _previewRequested ? "停止预览" : "播放预览";
        Body.Children.Add(Card(Pair(TitleText("外观与启动"), theme), startup, github));
        Body.Children.Add(Card(TitleText("启动页背景"), image, Muted("支持 PNG、JPEG、BMP、GIF、APNG 和 WebP。建议使用 2:1 横图。"),
            Row(AsyncButton("选择图片", async () =>
            {
                var file = await PickFileAsync("选择启动页背景", "*.jpg", "*.jpeg", "*.png", "*.apng", "*.gif", "*.webp", "*.bmp");
                if (file == null) return;
                await LaunchArt.ImportAsync(file);
                Report("已保存启动页背景。");
            }), play, ActionButton("恢复默认", LaunchArt.Reset))));

        var siteName = Input("站点显示名", Config.SiteName);
        var siteUrl = Input("默认站点地址", Config.ApiBaseUrl);
        var siteKey = Input("API key，默认站点可留空", Config.ApiKey);
        var customName = Input("自定义站点名称", Config.CustomSiteName);
        var customUrl = Input("自定义站点地址，留空停用", Config.CustomSiteUrl);
        var customKey = Input("自定义 API key", Config.CustomSiteApiKey);
        siteKey.PasswordChar = customKey.PasswordChar = '●';
        var switches = new Dictionary<string, CheckBox>
        {
            ["site"] = Check("默认站点", RemoteSources.IsSiteEnabled()),
            ["modrift"] = Check("modrift", RemoteSources.IsEnabled("modrift")),
            ["tuf"] = Check("TUF", RemoteSources.IsEnabled("tuf")),
            ["modlist"] = Check("modlist", RemoteSources.IsEnabled("modlist")),
            ["custom"] = Check("自定义", RemoteSources.IsEnabled("custom"))
        };
        Body.Children.Add(Card(TitleText("Mod 来源"), Row(switches.Values.ToArray()),
            Muted("默认站点"), siteName, siteUrl, siteKey, Muted("兼容 ADOFAI Tools 接口的自定义站点"),
            customName, customUrl, customKey));

        Body.Children.Add(Card(TitleText("诊断与反馈"), logging, Muted(AppPaths.LogDirectory),
            Row(ActionButton("打开日志目录", () => { Directory.CreateDirectory(AppPaths.LogDirectory); OpenDirectory(AppPaths.LogDirectory); }),
                AsyncButton("导出诊断包", async () =>
                {
                    if (await PickDirectoryAsync("选择诊断包保存目录") is not { } path) return;
                    var zip = await Task.Run(() => Diagnostics.Export(path));
                    Report($"已导出到 {zip}。日志可能包含个人信息，分享前请检查。");
                }), ActionButton("清除接口缓存", () => { AppServices.Updates.InvalidateCaches(); Report("已清除接口缓存。"); }))));
        Body.Children.Add(Card(TitleText($"Aurora  {AppUpdateService.CurrentVersion}  /  Linux x64"),
            Muted("更新包从 GitHub 发布页下载并校验。请解压新版到独立目录，配置与收藏会自动沿用。"),
            Row(AsyncButton("检查 Aurora 更新", CheckAuroraAsync), ActionButton("项目主页 ↗", () => ExternalLinks.Open(AppUpdateService.RepoUrl)),
                ActionButton("配置目录", () => OpenDirectory(AppPaths.DataDirectory)))));

        Actions.Children.Add(ActionButton("保存设置", () =>
        {
            var main = siteUrl.Text?.Trim();
            var custom = customUrl.Text?.Trim();
            if (!HttpUrl(main) || !string.IsNullOrEmpty(custom) && !HttpUrl(custom))
                throw new InvalidOperationException("请填写完整的 HTTP 或 HTTPS 站点地址。");
            if (!switches.Any(kv => kv.Value.IsChecked == true && (kv.Key != "custom" || !string.IsNullOrEmpty(custom))))
                throw new InvalidOperationException("请至少启用一个已配置的来源。");
            if (KeyWouldMove(Config.ApiBaseUrl, main, Config.ApiKey, siteKey.Text) ||
                KeyWouldMove(Config.CustomSiteUrl, custom, Config.CustomSiteApiKey, customKey.Text))
                throw new InvalidOperationException("地址已更改，请先清空旧站点的 API key。");
            Config.Theme = theme.SelectedIndex switch { 1 => "Light", 2 => "Dark", _ => "System" };
            Config.CheckUpdatesOnStartup = startup.IsChecked == true;
            Config.CheckGitHubUpdates = github.IsChecked == true;
            AppPaths.DiagnosticLogEnabled = Config.DiagnosticLogging = logging.IsChecked == true;
            Config.DisabledSources = switches.Where(p => p.Value.IsChecked != true).Select(p => p.Key).ToList();
            Config.ApiBaseUrl = main!;
            Config.SiteName = siteName.Text?.Trim();
            Config.ApiKey = siteKey.Text?.Trim();
            Config.CustomSiteName = customName.Text?.Trim();
            Config.CustomSiteUrl = custom;
            Config.CustomSiteApiKey = customKey.Text?.Trim();
            AppServices.SaveInstance(true);
            AuroraApp.SetTheme(Config.Theme);
            Report("设置已保存。");
        }, true));
    }

    private static bool KeyWouldMove(string? oldUrl, string? newUrl, string? oldKey, string? newKey) =>
        !string.IsNullOrWhiteSpace(oldKey) && oldKey == newKey?.Trim() && oldUrl?.TrimEnd('/') != newUrl?.TrimEnd('/');

    private async Task CheckAuroraAsync()
    {
        AppUpdateInfo? update = null;
        var loaded = await FetchAsync("正在检查 Linux 发布包…", async ct =>
        {
            update = await LinuxUpdates.CheckAsync(ct);
            if (update == null) Report("未找到带校验文件的新版 Linux 发布包。");
        });
        if (loaded && update != null && await ConfirmAsync("发现新版 Aurora", update.FileName!, "下载并校验"))
            await DownloadAuroraAsync(update);
    }

    private async Task DownloadAuroraAsync(AppUpdateInfo update)
    {
        if (await PickDirectoryAsync("选择下载目录") is not { } directory) return;
        await FetchAsync("正在下载并校验更新包…", async ct =>
        {
            var path = await LinuxUpdates.DownloadAsync(update, directory, ct);
            Report($"校验通过。请解压到独立目录后运行新版。文件保存在 {path}");
        });
    }
}
