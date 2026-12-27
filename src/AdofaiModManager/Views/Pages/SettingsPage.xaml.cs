using AdofaiModManager.Models;
using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;
using AdofaiModManager.Views.Dialogs;
using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace AdofaiModManager.Views.Pages;

public partial class SettingsPage : Page
{
    /// <summary>
    /// 是否在设置里显示「重新运行首次使用向导」。
    ///
    /// 公开发布版本**默认不显示**（普通用户不需要，向导只在首次启动出现）。
    /// 开发调试或录制素材时，设置环境变量 <c>AMM_SHOW_WIZARD_BUTTON=1</c> 启动即可打开，
    /// 这样就不需要改代码、也不会把调试开关误提交进仓库。
    /// </summary>
    private static readonly bool ShowRerunWizard =
        string.Equals(
            Environment.GetEnvironmentVariable("AMM_SHOW_WIZARD_BUTTON"),
            "1",
            StringComparison.Ordinal);

    private bool _ready;
    private readonly BackgroundPlayback _preview;
    private int _previewGeneration;

    private void SyncGame()
    {
        _ready = false;
        GamePathBox.Text = AppServices.Settings.Settings.GamePath ?? "";
        ApplyDirectory.Visibility = Visibility.Collapsed;
        GameVersionBox.Text = AppServices.Settings.Settings.GameVersionOverride ?? "";
        GameVersionBox.IsEnabled = AppServices.Instances.Active != null;
        _ready = true;
        UpdateGameStatus();
        UpdateGameVersionStatus();
    }

    public SettingsPage()
    {
        InitializeComponent();
        _preview = new BackgroundPlayback(BackgroundPreview);
        BackgroundPreview.IsVisibleChanged += (_, _) =>
        {
            if (!BackgroundPreview.IsVisible) StopPreview();
        };
        NavigationKeys.Attach(Tabs, Orientation.Horizontal, GeneralTab, SourcesTab, UpdatesTab, DiagnosticsTab);
        var current = GeneralGroup;
        var revision = 0;
        void RegisterGroup(RadioButton tab, ScrollViewer group)
        {
            tab.Checked += async (_, _) =>
            {
                var request = ++revision;
                var resume = current == group;
                if (!resume && IsVisible) await AuroraMotion.ExitGroupAsync(current);
                if (request != revision) return;
                if (!resume)
                {
                    current.Visibility = Visibility.Collapsed;
                    current = group;
                    current.Visibility = Visibility.Visible;
                }
                if (IsVisible) AuroraMotion.EnterGroup(current, resume);
            };
        }
        RegisterGroup(GeneralTab, GeneralGroup);
        RegisterGroup(SourcesTab, SourcesGroup);
        RegisterGroup(UpdatesTab, UpdatesGroup);
        RegisterGroup(DiagnosticsTab, DiagnosticsGroup);

        var settings = AppServices.Settings.Settings;

        GamePathBox.Text = settings.GamePath ?? string.Empty;
        GameVersionBox.Text = settings.GameVersionOverride ?? string.Empty;
        ApiBaseUrlBox.Text = settings.ApiBaseUrl;
        ApiKeyBox.Password = settings.ApiKey ?? string.Empty;
        ConfigPathText.Text = $"配置文件：{AppServices.Settings.ConfigFilePath}";

        // 站点名称 / 自定义站点
        SiteNameBox.Text = settings.SiteName ?? string.Empty;
        CustomSiteNameBox.Text = settings.CustomSiteName ?? string.Empty;
        CustomSiteUrlBox.Text = settings.CustomSiteUrl ?? string.Empty;
        CustomSiteKeyBox.Password = settings.CustomSiteApiKey ?? string.Empty;

        RefreshSourceOverview();

        switch ((settings.Theme ?? ThemeService.System).ToLowerInvariant())
        {
            case "light":
                ThemeLight.IsChecked = true;
                break;
            case "dark":
                ThemeDark.IsChecked = true;
                break;
            default:
                ThemeSystem.IsChecked = true;
                break;
        }

        RerunWizardPanel.Visibility = ShowRerunWizard ? Visibility.Visible : Visibility.Collapsed;

        AppVersionText.Text = $"Aurora 版本 v{AppUpdateService.CurrentVersion}";

        CheckOnStartupBox.IsChecked = settings.CheckUpdatesOnStartup;
        SourceGitHubCheck.IsChecked = settings.CheckGitHubUpdates;
        (settings.PreferGitHubForAppUpdates ? PreferAppGitHub : PreferAppSite).IsChecked = true;
        RefreshAppDownloadHint();
        DiagnosticLogBox.IsChecked = settings.DiagnosticLogging;
        SyncSourceChecks();

        UpdateGameStatus();
        UpdateGameVersionStatus();

        _ready = true;

        Loaded += (_, _) => PageScrollFix.DisableOuterPageScrolling(this);
        Loaded += (_, _) =>
        {
            SyncGame();
            LaunchBackground.Changed += ShowBackground;
            ShowBackground();
            _ = LaunchBackground.InitializeAsync();
        };
        Unloaded += (_, _) =>
        {
            LaunchBackground.Changed -= ShowBackground;
            StopPreview();
        };
    }

    private void ShowBackground()
    {
        StopPreview();
        PreviewBackground.Visibility = LaunchBackground.Asset?.MotionPath != null && !LaunchBackground.PlaybackFailed
            ? Visibility.Visible : Visibility.Collapsed;
        ResetBackground.IsEnabled = ChooseBackground.IsEnabled && (LaunchBackground.IsCustom || LaunchBackground.InvalidFile);
        BackgroundHint.Text = LaunchBackground.InvalidFile ? "自定义背景无法读取，已显示默认图片。"
            : LaunchBackground.PlaybackFailed ? "动态文件缺失或无法播放，已显示静态预览。"
            : LaunchBackground.Asset?.MotionPath != null ? "动图已保存。点击「播放预览」查看动画，启动页会自动循环播放。"
            : LaunchBackground.IsCustom ? "已保存本地副本，可移动原图。图片将居中裁切。"
            : "默认 · 极光与双星　支持 PNG、JPEG、BMP、GIF、APNG 和 WebP。建议使用 2:1 横图。";
    }

    private void StopPreview()
    {
        ++_previewGeneration;
        _preview.Enabled = false;
        PreviewBackground.Content = "播放预览";
        PreviewBackground.IsEnabled = ChooseBackground.IsEnabled;
    }

    private async void PreviewBackground_Click(object sender, RoutedEventArgs e)
    {
        if (_preview.Enabled) { StopPreview(); return; }
        var generation = ++_previewGeneration;
        PreviewBackground.IsEnabled = false;
        var running = await Task.Run(SteamGameLocator.IsGameRunning);
        if (generation != _previewGeneration) return;
        PreviewBackground.IsEnabled = true;
        if (!BackgroundPreview.IsVisible || !ChooseBackground.IsEnabled) return;
        if (running || GameLaunch.IsPending(running) || !Aurora.Motion.SpringMotion.Enabled)
        {
            BackgroundHint.Text = "游戏启动或运行期间、系统关闭动画或启用高对比度时，仅显示静态预览。";
            return;
        }
        PreviewBackground.Content = "停止预览";
        _preview.Enabled = true;
        while (generation == _previewGeneration)
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            if (generation != _previewGeneration) return;
            running = await Task.Run(SteamGameLocator.IsGameRunning);
            if (generation == _previewGeneration && (running || GameLaunch.IsPending(running))) StopPreview();
        }
    }

    private async void ChooseBackground_Click(object sender, RoutedEventArgs e)
    {
        const string images = "*.png;*.apng;*.jpg;*.jpeg;*.bmp;*.gif;*.webp";
        var dialog = new OpenFileDialog
        {
            Title = "选择启动页背景",
            Filter = $"图片|{images}"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await ChangeBackgroundAsync(dialog.FileName);
    }

    private async void ResetBackground_Click(object sender, RoutedEventArgs e) => await ChangeBackgroundAsync(null);

    private async Task ChangeBackgroundAsync(string? source)
    {
        StopPreview();
        ChooseBackground.IsEnabled = PreviewBackground.IsEnabled = ResetBackground.IsEnabled = false;
        BackgroundHint.Text = source == null ? "正在恢复默认背景…" : $"正在导入 {System.IO.Path.GetFileName(source)}…";
        string? error = null;
        try { await LaunchBackground.SetAsync(source); }
        catch (Exception ex) { error = $"背景未更改：{ex.Message}"; }
        finally
        {
            ChooseBackground.IsEnabled = PreviewBackground.IsEnabled = true;
            ShowBackground();
            if (error != null) BackgroundHint.Text = error;
            else if (source != null) BackgroundHint.Text = $"已导入 {System.IO.Path.GetFileName(source)}。{BackgroundHint.Text}";
        }
    }

    /// <summary>
    /// 「来源」里的网址一律交给系统浏览器打开。
    /// （WPF 的 Hyperlink 在 Page 里默认会让本窗口的 Frame 跳转，把网页渲染进应用里）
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

    /// <summary>刷新「来源」总览：默认站点的名字/网址，以及自定义站点那一行。</summary>
    private void RefreshSourceOverview()
    {
        var settings = AppServices.Settings.Settings;

        SourceSiteNameText.Text = AppServices.SiteDisplayName;
        SiteSectionTitle.Text = AppServices.SiteDisplayName;

        SourceSiteHyperlink.Inlines.Clear();
        var siteUrl = settings.ApiBaseUrl;
        SourceSiteHyperlink.NavigateUri = null;
        if (Uri.TryCreate(siteUrl, UriKind.Absolute, out var siteUri) && siteUri.Scheme is "http" or "https")
        {
            SourceSiteHyperlink.NavigateUri = siteUri;
            SourceSiteHyperlink.Inlines.Add(new System.Windows.Documents.Run(siteUrl.TrimEnd('/')));
        }
        else
        {
            SourceSiteHyperlink.Inlines.Add(new System.Windows.Documents.Run("（未配置）"));
        }

        var customUrl = settings.CustomSiteUrl;
        if (string.IsNullOrWhiteSpace(customUrl))
        {
            CustomSourceRow.Visibility = Visibility.Collapsed;
        }
        else
        {
            CustomSourceRow.Visibility = Visibility.Visible;
            CustomSourceNameText.Text = string.IsNullOrWhiteSpace(settings.CustomSiteName)
                ? "自定义站点"
                : settings.CustomSiteName.Trim();
            CustomSourceUrlText.Text = ExternalLinks.IsHttpUrl(customUrl) ? customUrl.Trim() : "请填写完整的 http 或 https 网址。";
        }
    }

    /// <summary>默认站点的显示名（留空 = 按地址自动判断）。</summary>
    private void SiteNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        AppServices.Settings.Settings.SiteName = SiteNameBox.Text.Trim();
        AppServices.Settings.Save();
        RefreshSourceOverview();
        SyncSourceChecks();
    }

    /// <summary>自定义站点：名称 / 地址（留空表示不启用）。</summary>
    private void CustomSite_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        var settings = AppServices.Settings.Settings;
        settings.CustomSiteName = CustomSiteNameBox.Text.Trim();
        settings.CustomSiteUrl = CustomSiteUrlBox.Text.Trim();
        if (RemoteSources.Choices.Count == 0)
        {
            settings.DisabledSources.RemoveAll(id => RemoteSources.SiteId.Equals(id, StringComparison.OrdinalIgnoreCase));
            SourceToggleHint.Text = "自定义来源不可用，已重新启用默认站点。";
            ResetAppUpdateSource();
        }
        AppServices.Settings.Save();
        RefreshSourceOverview();
        SyncSourceChecks();
        AppServices.Updates.SourcesChanged();
    }

    private void CustomSiteKey_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        AppServices.Settings.Settings.CustomSiteApiKey =
            string.IsNullOrWhiteSpace(CustomSiteKeyBox.Password) ? null : CustomSiteKeyBox.Password;
        AppServices.AccessChanged();
    }

    private void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not RadioButton radio || radio.Tag is not string tag)
        {
            return;
        }

        AppServices.Settings.Settings.Theme = tag;
        AppServices.Settings.Save();
        ThemeService.Apply(tag, Window.GetWindow(this));
    }

    // ---------------- 游戏目录 / 版本 ----------------

    private void GamePathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        var path = SteamGameLocator.NormalizePath(GamePathBox.Text);
        ApplyDirectory.Visibility = Visibility.Collapsed;
        GameVersionBox.IsEnabled = false;
        if (!InstanceCatalog.Valid(path))
        {
            GameStatusText.Text = "未找到游戏主程序，当前实例保持不变。";
            return;
        }
        var existing = AppServices.Instances.Find(path);
        if (existing == AppServices.Instances.Active && existing != null)
        {
            GameVersionBox.IsEnabled = true;
            UpdateGameStatus();
            return;
        }
        ApplyDirectory.Content = existing == null ? "添加并切换实例" : "切换到已有实例";
        ApplyDirectory.Visibility = Visibility.Visible;
        GameStatusText.Text = "确认后才会切换。要修改已有实例的路径，请到「版本管理」重新定位。";
    }

    private void ApplyDirectory_Click(object sender, RoutedEventArgs e)
    {
        if (!AppServices.SelectDirectory(GamePathBox.Text, out var error))
        {
            GameStatusText.Text = error;
            GameVersionBox.IsEnabled = false;
            return;
        }
        SyncGame();
    }

    private void GameVersionBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        AppServices.Settings.Settings.GameVersionOverride = GameVersionBox.Text.Trim();
        if (AppServices.Instances.Active is { } active) active.GameVersionOverride = GameVersionBox.Text.Trim();
        AppServices.Settings.Save();
        UpdateGameVersionStatus();
    }

    private void AutoDetectButton_Click(object sender, RoutedEventArgs e)
    {
        var best = AppServices.GameLocator.FindBest();
        if (best is null)
        {
            GameStatusText.Text = "未能在 Steam 库中找到《冰与火之舞》，请手动选择游戏目录。";
            return;
        }

        GamePathBox.Text = best;
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择《冰与火之舞》游戏目录" };
        if (dialog.ShowDialog() == true)
        {
            GamePathBox.Text = dialog.FolderName;
        }
    }

    private void UpdateGameStatus()
    {
        var path = AppServices.Settings.Settings.GamePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            GameStatusText.Text = "尚未设置游戏目录。";
            return;
        }

        if (!Directory.Exists(path))
        {
            GameStatusText.Text = "⚠ 该目录不存在。";
            return;
        }

        var hasExe = File.Exists(Path.Combine(path, SteamGameLocator.GameExeName));
        var hasMods = Directory.Exists(Path.Combine(path, "Mods"));

        GameStatusText.Text = hasExe
            ? $"✓ 已找到游戏主程序。Mods 目录：{(hasMods ? "存在" : "不存在（可能尚未安装过 mod）")}"
            : "⚠ 该目录里没找到游戏主程序，请确认路径是否正确。";
    }

    private void UpdateGameVersionStatus()
    {
        var path = AppServices.Settings.Settings.GamePath;
        var manual = AppServices.Settings.Settings.GameVersionOverride;

        var detected = string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)
            ? null
            : GameVersionReader.TryRead(path!);

        if (!string.IsNullOrWhiteSpace(manual))
        {
            GameVersionStatusText.Text = detected is null
                ? $"✓ 当前使用：{manual}（手动指定）"
                : $"✓ 当前使用：{manual}（手动指定）　·　自动检测为 {detected}";
            return;
        }

        GameVersionStatusText.Text = detected is null
            ? "未能自动识别游戏版本（不影响使用，也可以在上面手动填写）。"
            : $"✓ 已识别游戏版本：{detected}（自动检测）";
    }

    // ---------------- 资源站 ----------------

    private void ApiBaseUrlBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        AppServices.Settings.Settings.ApiBaseUrl = ApiBaseUrlBox.Text.Trim();
        AppServices.Settings.Save();
        RefreshSourceOverview();
        SyncSourceChecks();
        AppServices.Updates.SourcesChanged();
        ResetAppUpdateSource();
    }

    private void ApiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        AppServices.Settings.Settings.ApiKey = ApiKeyBox.Password.Trim();
        AppServices.AccessChanged();
        ResetAppUpdateSource();
    }

    private async void TestApi_Click(object sender, RoutedEventArgs e)
    {
        var client = AppServices.CreateApiClient();
        if (client is null)
        {
            ApiStatusText.Text = "✗ 请先填写完整的 http 或 https 站点地址。";
            return;
        }

        ApiStatusText.Text = "正在测试连接…";

        try
        {
            var page = await client.GetModsAsync(1, 1);
            ApiStatusText.Text = $"✓ 连接成功，ADOFAITools 共有 {page.Total} 个资源。";
        }
        catch (AdofaiToolsException ex)
        {
            ApiStatusText.Text = "✗ " + ex.Message;
        }
    }

    private void OpenSite_Click(object sender, RoutedEventArgs e)
    {
        var url = AppServices.Settings.Settings.ApiBaseUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            ExternalLinks.Open(url);
        }
        catch (Exception ex)
        {
            ApiStatusText.Text = "✗ 打开链接失败：" + ex.Message;
        }
    }

    // ---------------- 更新检查 ----------------

    private void CheckOnStartup_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        AppServices.Settings.Settings.CheckUpdatesOnStartup = CheckOnStartupBox.IsChecked == true;
        AppServices.Settings.Save();
    }

    private void CheckGitHub_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        AppServices.Settings.Settings.CheckGitHubUpdates = SourceGitHubCheck.IsChecked == true;
        AppServices.Settings.Save();
        AppServices.Updates.ClearAll();
        SyncModPreference();
        ResetAppUpdateSource();

        if (SourceGitHubCheck.IsChecked != true)
        {
            SourceToggleHint.Text = "已关闭 GitHub：检查 Mod 和 Aurora 版本时将跳过 GitHub。";
        }
        else SourceToggleHint.Text = "已启用 GitHub 更新检查。";
    }

    // ---------------- 诊断与反馈 ----------------

    private bool _syncingSourceChecks;

    private bool _syncingPreference;

    private void SyncModPreference()
    {
        var settings = AppServices.Settings.Settings;
        var options = new Dictionary<string, string> { [""] = "自动（默认）" };
        foreach (var source in RemoteSources.Choices) options[source.Id] = source.Title;
        if (settings.CheckGitHubUpdates) options[RemoteSources.RepositoryId] = "GitHub / Repository.json（仅更新）";
        _syncingPreference = true;
        try
        {
            ModDownloadSource.ItemsSource = options;
            ModDownloadSource.SelectedValue = settings.PreferredModSource is { } id && options.ContainsKey(id) ? id : "";
        }
        finally { _syncingPreference = false; }
    }

    private void ModDownloadSource_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _syncingPreference || ModDownloadSource.SelectedValue is not string id) return;
        AppServices.Settings.Settings.PreferredModSource = id.Length == 0 ? null : id;
        AppServices.Settings.Save();
        AppServices.Updates.ClearAll();
        SourceToggleHint.Text = "已保存下载偏好，请重新检查 Mod 更新。";
    }

    /// <summary>把「启用的来源」勾选状态刷成设置里的值。</summary>
    private void SyncSourceChecks()
    {
        _syncingSourceChecks = true;
        try
        {
            SourceSiteCheck.Content = AppServices.SiteDisplayName;
            SourceSiteCheck.IsChecked = RemoteSources.IsSiteEnabled();
            SourceModriftCheck.IsChecked = RemoteSources.IsEnabled("modrift");
            SourceTufCheck.IsChecked = RemoteSources.IsEnabled("tuf");
            SourceModlistCheck.IsChecked = RemoteSources.IsEnabled("modlist");

            var custom = AdofaiToolsSource.CreateCustomSite();
            SourceCustomCheck.Visibility = custom is null ? Visibility.Collapsed : Visibility.Visible;
            SourceCustomCheck.IsChecked = custom is not null && RemoteSources.IsEnabled(custom.Id);
            SyncModPreference();
        }
        finally
        {
            _syncingSourceChecks = false;
        }
    }

    private void SourceEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingSourceChecks || !_ready)
        {
            return;
        }

        var custom = AdofaiToolsSource.CreateCustomSite();

        var map = new (CheckBox Box, string Id)[]
        {
            (SourceSiteCheck, RemoteSources.SiteId),
            (SourceModriftCheck, "modrift"),
            (SourceTufCheck, "tuf"),
            (SourceModlistCheck, "modlist"),
            (SourceCustomCheck, custom?.Id ?? "custom"),
        };

        var visible = map.Where(m => m.Box.Visibility == Visibility.Visible).ToList();

        // 至少保留一个：如果这次操作把最后一个也关了，就把刚点的那个勾回来
        if (visible.All(m => m.Box.IsChecked != true))
        {
            if (sender is CheckBox clicked)
            {
                _syncingSourceChecks = true;
                clicked.IsChecked = true;
                _syncingSourceChecks = false;
            }

            SourceToggleHint.Text = "至少要保留一个来源。";
            return;
        }

        var disabled = AppServices.Settings.Settings.DisabledSources;
        disabled.Clear();
        foreach (var (box, id) in visible)
        {
            if (box.IsChecked != true)
            {
                disabled.Add(id);
            }
        }

        AppServices.Settings.Save();

        if (sender == SourceSiteCheck) ResetAppUpdateSource();
        SyncModPreference();
        AppServices.Updates.SourcesChanged();
        SourceToggleHint.Text = "已保存，下次检查更新时将使用已启用的来源。";
    }

    private void DiagnosticLog_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        var enabled = DiagnosticLogBox.IsChecked == true;

        AppServices.Settings.Settings.DiagnosticLogging = enabled;
        AppPaths.DiagnosticLogEnabled = enabled;
        AppServices.Settings.Save();

        DiagnosticsStatusText.Text = enabled
            ? "已开启：日志写在用户目录，反馈问题时可点「导出诊断包」发过来。"
            : "已关闭：只会记录崩溃日志（crash.log）。";
    }

    private void OpenLogFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDirectory);
            Process.Start(new ProcessStartInfo(AppPaths.LogDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            DiagnosticsStatusText.Text = "打不开日志文件夹：" + ex.Message;
        }
    }

    private void ReportIssue_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/lishangi688/adofai-aurora/issues/new")
            {
                UseShellExecute = true,
            });
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>
    /// 导出诊断包到桌面：日志（脱敏）+ 环境说明 + 设置文件（密钥字段打码）。
    /// 用户反馈问题时发这一个 zip 就够了。
    /// </summary>
    private void ExportDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDirectory);

            // 文件名精确到秒，重名再加序号：ZipArchiveMode.Create 用的是 CreateNew，
            // 以前精确到分钟，同一分钟内导出第二次必定报"文件已存在"
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var path = Path.Combine(desktop, $"Aurora-诊断-{stamp}.zip");
            for (var n = 2; File.Exists(path); n++)
            {
                path = Path.Combine(desktop, $"Aurora-诊断-{stamp}-{n}.zip");
            }

            var utf8 = new System.Text.UTF8Encoding(false);

            // 把游戏侧日志读进 zip；游戏运行中日志可能被占用，所以用 ReadWrite 共享方式打开
            void AddGameLog(ZipArchive archive, string sourcePath, string entryName)
            {
                if (!File.Exists(sourcePath))
                {
                    return;
                }

                try
                {
                    using var stream = new FileStream(
                        sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream, utf8, detectEncodingFromByteOrderMarks: true);
                    var text = reader.ReadToEnd();

                    var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                    using var writer = new StreamWriter(entry.Open(), utf8);
                    writer.Write(AppPaths.Redact(text));
                }
                catch (Exception ex)
                {
                    var entry = archive.CreateEntry(entryName + ".error.txt");
                    using var writer = new StreamWriter(entry.Open(), utf8);
                    writer.Write($"读取失败：{ex.Message}{Environment.NewLine}源文件：{sourcePath}");
                }
            }

            using (var zip = System.IO.Compression.ZipFile.Open(
                       path, System.IO.Compression.ZipArchiveMode.Create))
            {
                // ① 日志（读取时再脱敏一次，双保险）
                foreach (var log in Directory.GetFiles(AppPaths.LogDirectory, "*.log"))
                {
                    var entry = zip.CreateEntry("logs/" + Path.GetFileName(log));
                    using var writer = new StreamWriter(entry.Open(), utf8);
                    writer.Write(AppPaths.Redact(File.ReadAllText(log)));
                }

                // ② 环境说明
                var settings = AppServices.Settings.Settings;

                var gamePath = settings.GamePath ?? string.Empty;
                var ummLogPath = !string.IsNullOrWhiteSpace(gamePath) && Directory.Exists(gamePath)
                    ? Path.Combine(new LoaderService(gamePath).LoaderPath, "Log.txt")
                    : null;
                var unityLogDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "AppData", "LocalLow", "7th Beat Games", "A Dance of Fire and Ice");
                var playerLogPath = Path.Combine(unityLogDir, "Player.log");

                var sys = zip.CreateEntry("system.txt");
                using (var writer = new StreamWriter(sys.Open(), utf8))
                {
                    writer.WriteLine(AppUpdateService.DescribeEnvironment());
                    writer.WriteLine($"导出时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                    writer.WriteLine($"诊断日志：{(settings.DiagnosticLogging ? "开启" : "关闭")}");
                    writer.WriteLine(
                        $"游戏目录：{settings.GamePath ?? "(未设置)"}　存在="
                        + Directory.Exists(settings.GamePath ?? string.Empty));
                    writer.WriteLine($"当前来源：{AppServices.SiteDisplayName}");
                    writer.WriteLine($"UMM 日志：{ummLogPath ?? "(未找到)"}　存在={ummLogPath is not null && File.Exists(ummLogPath)}");
                    writer.WriteLine($"游戏日志：{playerLogPath}　存在={File.Exists(playerLogPath)}");
                }

                // ③ 设置文件（密钥字段打码）
                var configPath = AppServices.Settings.ConfigFilePath;
                if (File.Exists(configPath))
                {
                    var cfg = zip.CreateEntry("settings.json");
                    using var writer = new StreamWriter(cfg.Open(), utf8);
                    writer.Write(AppPaths.Redact(File.ReadAllText(configPath)));
                }

                // ④ 游戏侧日志：UMM 内核日志 + Unity 的 Player.log
                if (ummLogPath is not null)
                {
                    AddGameLog(zip, ummLogPath, "game/UMM-Log.txt");
                }

                AddGameLog(zip, playerLogPath, "game/Player.log");
                AddGameLog(zip, Path.Combine(unityLogDir, "Player-prev.log"), "game/Player-prev.log");
            }

            DiagnosticsStatusText.Text =
                $"已导出：{path}\n诊断包包含 Aurora 日志、UMM 日志和游戏日志（如果存在）；可能含有游戏路径、Mod 列表和 24 小时有效的下载直链，建议私聊发送，不要贴到公开的地方。";

            try
            {
                PathToExplorer.Select(path);
            }
            catch (InvalidPathException)
            {
                AppPaths.AppendDebugLog($"[open] 无效路径: {path}");
                DiagnosticsStatusText.Text += "\n（路径包含无效字符，没能自动打开所在文件夹，请手动前往桌面查看。）";
            }
            catch
            {
                // 打不开资源管理器也不影响导出
            }
        }
        catch (Exception ex)
        {
            DiagnosticsStatusText.Text = "导出失败：" + ex.Message;
        }
    }

    // ---------------- 关于 ----------------

    private AppUpdateInfo? _pendingUpdate;
    private int _appCheckRevision;

    private void AppDownloadSource_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        AppServices.Settings.Settings.PreferGitHubForAppUpdates = sender == PreferAppGitHub;
        AppServices.Settings.Save();
        ResetAppUpdateSource();
    }

    private void RefreshAppDownloadHint()
    {
        var github = AppServices.Settings.Settings.CheckGitHubUpdates;
        var site = AppUpdateService.SiteEnabled;
        AppDownloadHint.Text = (site, github) switch
        {
            (true, true) => "两个来源版本相同时优先从所选站点下载，版本不同时选择较新版。仅影响 Aurora 自身更新。",
            (false, false) => "当前没有可用的 Aurora 更新源，请在「Mod 来源」中启用 ADOFAITools 或 GitHub。",
            _ => $"当前仅使用 {(site ? "ADOFAITools" : "GitHub")}。在「Mod 来源」中启用两个站点后，下载偏好才会生效。",
        };
        CheckAppUpdateButton.IsEnabled = (site || github) && AppUpdateNowButton.IsEnabled;
    }

    private void ResetAppUpdateSource()
    {
        _appCheckRevision++;
        _pendingUpdate = null;
        AppUpdateNowButton.Visibility = Visibility.Collapsed;
        RefreshAppDownloadHint();
        if (AppUpdateNowButton.IsEnabled)
            AppUpdateStatusText.Text = CheckAppUpdateButton.IsEnabled ? "更新来源已更改，请重新检查更新。" : "";
        (Window.GetWindow(this) as MainWindow)?.ResetAppUpdateBar();
    }

    private async void CheckAppUpdate_Click(object sender, RoutedEventArgs e)
    {
        var revision = ++_appCheckRevision;
        _pendingUpdate = null;
        AppUpdateNowButton.Visibility = Visibility.Collapsed;
        AppUpdateStatusText.Text = "正在检查…";

        var info = await AppUpdateService.CheckAsync();
        if (revision != _appCheckRevision) return;

        if (info is null)
        {
            AppUpdateStatusText.Text = $"未发现新版本（当前 v{AppUpdateService.CurrentVersion}）。";
            return;
        }

        var canDownload = !string.IsNullOrWhiteSpace(info.UrlFor(AppUpdateService.Distribution));
        _pendingUpdate = canDownload ? info : null;
        AppUpdateNowButton.Visibility = canDownload ? Visibility.Visible : Visibility.Collapsed;
        AppUpdateStatusText.Text = $"发现新版本 v{info.Version}（来源：{info.SourceLabel}）。";

        var text =
            $"发现 Aurora 新版本 v{info.Version}（来源：{info.SourceLabel}）\n"
            + $"当前版本：v{AppUpdateService.CurrentVersion}\n\n"
            + AppUpdateService.DistributionHint + "\n\n";

        if (canDownload)
        {
            text += "选择「立即更新」后将开始下载。绿色版会自动替换并重启，安装版会打开安装程序。";
        }
        else
        {
            text += "是否打开下载页？\n"
                    + "（安装版直接运行安装包覆盖安装；绿色版解压替换即可。）";
        }

        var choice = ConfirmDialog.Ask(this, "发现新版本", text,
            canDownload ? "立即更新" : "打开下载页", canDownload ? "打开发布页" : null);

        if (choice == ConfirmDialog.Choice.Confirm && canDownload)
        {
            AppUpdateNow_Click(sender, e);
            return;
        }

        var target = choice == ConfirmDialog.Choice.Confirm
            ? info.PageUrl
            : choice == ConfirmDialog.Choice.Other && canDownload
                ? AppUpdateService.ReleasesPageUrl
                : null;

        if (string.IsNullOrWhiteSpace(target))
        {
            return;
        }

        try
        {
            ExternalLinks.Open(target);
            AppUpdateStatusText.Text = $"已打开下载页，请下载 v{info.Version}。";
        }
        catch (Exception ex)
        {
            AppUpdateStatusText.Text = "✗ 打开链接失败：" + ex.Message;
        }
    }

    /// <summary>下载新版本并自动替换（绿色版解压覆盖；安装版调用安装程序）。</summary>
    private async void AppUpdateNow_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is null)
        {
            AppUpdateStatusText.Text = "请先点「检查更新」。";
            return;
        }

        AppUpdateNowButton.IsEnabled = false;
        CheckAppUpdateButton.IsEnabled = false;

        try
        {
            var progress = ProgressDisplay.Start(AppUpdateProgress, text => AppUpdateStatusText.Text = text, "正在准备更新…");

            var result = await AppSelfUpdater.ApplyAsync(
                _pendingUpdate,
                AppUpdateService.Distribution,
                progress);

            ProgressDisplay.Finish(AppUpdateProgress);
            AppUpdateStatusText.Text = result.Message;

            if (result.ShouldExit)
            {
                Application.Current.Shutdown();
                return;
            }
        }
        finally
        {
            AppUpdateNowButton.IsEnabled = true;
            RefreshAppDownloadHint();
        }
    }

    // ---------------- 其它 ----------------

    private void RerunWizard_Click(object sender, RoutedEventArgs e)
    {
        var wizard = new Views.Dialogs.FirstRunWizard { Owner = Window.GetWindow(this) };
        wizard.ShowDialog();
        SyncSourceChecks();

        // 向导里可能改了游戏目录 / 资源站，刷新一下界面
        var settings = AppServices.Settings.Settings;
        SyncGame();
        ApiBaseUrlBox.Text = settings.ApiBaseUrl;
        ApiKeyBox.Password = settings.ApiKey ?? string.Empty;

        UpdateGameStatus();
        UpdateGameVersionStatus();
    }
}
