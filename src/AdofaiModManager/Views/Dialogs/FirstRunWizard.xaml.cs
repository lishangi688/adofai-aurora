using System.IO;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Text;
using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;
using Microsoft.UI.Xaml.Controls;

namespace AdofaiModManager.Views.Dialogs;

/// <summary>
/// 首次使用向导：① 游戏目录 → ② UMM 加载器 → ③ 资源站（可选）。
/// 每一步都可以跳过；完成后设置 HasCompletedSetup，之后可在「设置」里重新打开。
/// </summary>
public sealed partial class FirstRunWizard : ContentDialog
{
    private int _step = 1;
    private int _kernelQuery;

    /// <summary>第一次使用：资源站默认只勾 ADOFAITools（用户动过就不再套默认值）。</summary>
    private readonly bool _applyDefaultSources;

    private bool _sourcesTouched;

    private bool _syncingSources;

    public FirstRunWizard()
    {
        InitializeComponent();
        KeyDown += NavigationKeys.SuppressAltFocusCue;

        var settings = AppServices.Settings.Settings;

        // 启动时 AppServices 已尝试自动检测，初始化文本时不重复写配置。
        GamePathBox.Text = settings.GamePath ?? string.Empty;
        GamePathBox.TextChanged += GamePathBox_TextChanged;
        _applyDefaultSources = !settings.HasCompletedSetup;

        Closed += (_, _) => ++_kernelQuery;
        SetStep(1);
    }

    private LoaderService? CreateLoader()
    {
        var gamePath = AppServices.Settings.Settings.GamePath;
        if (string.IsNullOrWhiteSpace(gamePath) || !InstanceCatalog.Valid(gamePath) ||
            AppServices.Instances.Find(GamePathBox.Text) != AppServices.Instances.Active)
        {
            return null;
        }

        return new LoaderService(gamePath!);
    }

    private void SetStep(int step)
    {
        _step = step;
        ++_kernelQuery;
        Progress.Value = step;
        StepScroll.ChangeView(null, 0, null, true);

        Step1Panel.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        Step2Panel.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        Step3Panel.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;

        Step1Label.FontWeight = step == 1 ? FontWeights.SemiBold : FontWeights.Normal;
        Step2Label.FontWeight = step == 2 ? FontWeights.SemiBold : FontWeights.Normal;
        Step3Label.FontWeight = step == 3 ? FontWeights.SemiBold : FontWeights.Normal;

        BackButton.IsEnabled = step > 1;
        NextButton.Visibility = step < 3 ? Visibility.Visible : Visibility.Collapsed;
        FinishButton.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
        SkipStepButton.Visibility = step < 3 ? Visibility.Visible : Visibility.Collapsed;

        StatusBar.IsOpen = false;

        if (step == 1)
        {
            UpdateGameStatus();
        }
        else if (step == 2)
        {
            // 加载器：进这一步时检测状态，并查一下资源站最新版本
            RefreshLoaderStatus();
        }
        else if (step == 3)
        {
            RefreshSourceStep();
        }
    }

    private void Report(bool success, string message)
    {
        StatusBar.Severity = success ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        StatusBar.Title = success ? "提示" : "出错了";
        StatusBar.Message = message;
        StatusBar.IsOpen = true;
    }

    // ---------------- 第 1 步：游戏目录 ----------------

    private void GamePathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateGameStatus();
    }

    private void AutoDetect_Click(object sender, RoutedEventArgs e)
    {
        var best = AppServices.GameLocator.FindBest();
        if (best is null)
        {
            Report(false, "未能在 Steam 库中找到《冰与火之舞》，请手动选择游戏目录。");
            return;
        }

        GamePathBox.Text = best;
        Report(true, "已自动检测到游戏目录。");
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        if (await FilePicker.FolderAsync() is { } path) GamePathBox.Text = path;
    }

    private void UpdateGameStatus()
    {
        var path = SteamGameLocator.NormalizePath(GamePathBox.Text);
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
            ? $"✓ 已找到游戏主程序。Mods 目录：{(hasMods ? "存在" : "不存在（装过 mod 后会出现）")}"
            : "⚠ 该目录里没找到游戏主程序，请确认路径是否正确。";
    }

    // ---------------- 第 2 步：加载器 ----------------

    private void RefreshLoaderStatus()
    {
        ++_kernelQuery;
        SiteKernelText.Text = string.Empty;
        KernelAdviceBox.Visibility = Visibility.Collapsed;
        InstallFromSiteButton.Style = InstallBundledButton.Style = (Style)Application.Current.Resources["DefaultButtonStyle"];
        InstallFromSiteButton.Content = "从 ADOFAITools 获取";
        InstallBundledButton.Content = "使用内置内核";
        var loader = CreateLoader();
        if (loader is null)
        {
            LoaderStatusText.Text = "⚠ 尚未设置游戏目录，请回到第 1 步。";
            SetKernelButtonsEnabled(false);
            return;
        }

        var status = loader.Detect();
        if (!status.GameExists)
        {
            LoaderStatusText.Text = "⚠ 找不到游戏主程序，请回到第 1 步检查目录。";
            SetKernelButtonsEnabled(false);
            return;
        }

        SetKernelButtonsEnabled(true);

        if (status.IsInstalled)
        {
            LoaderStatusText.Text =
                "✓ 加载器已就绪，可以直接下一步。\n"
                + $"已部署版本：{status.LoaderVersion ?? "未知"}\n"
                + "注入方式：UnityDoorstop / DoorstopProxy";
        }
        else if (status.IsPartial)
        {
            LoaderStatusText.Text = "⚠ 检测到加载器不完整，建议重新安装一次。";
        }
        else
        {
            LoaderStatusText.Text = "○ 尚未安装加载器。从下面三种方式里选一个安装即可。";
        }

        _ = UpdateSiteKernelInfoAsync();
    }

    private void SetKernelButtonsEnabled(bool enabled)
    {
        InstallFromSiteButton.IsEnabled = enabled;
        InstallBundledButton.IsEnabled = enabled;
        ImportKernelButton.IsEnabled = enabled;
    }

    private enum KernelChoice
    {
        None,
        Bundled,
        Site,
    }

    /// <summary>查一下资源站上的最新内核版本，并给出"用哪个"的推荐。</summary>
    private async Task UpdateSiteKernelInfoAsync()
    {
        var query = _kernelQuery;
        var loader = CreateLoader();
        var bundled = loader is null ? null : new KernelService(loader).GetBundled();
        var bundledText = bundled?.Version ?? "缺失";

        var client = AppServices.CreateApiClient();
        if (client is null || !client.HasKey)
        {
            SiteKernelText.Text = $"（没有可用的 API key，不查询站点）　Aurora 内置内核：{bundledText}";

            if (bundled is null)
            {
                Recommend(KernelChoice.None, "内置内核缺失，请重新安装 Aurora，或先在「设置」里填写 ADOFAITools 的 key。");
            }
            else
            {
                Recommend(KernelChoice.Bundled,
                    $"没有可用的 ADOFAITools key，推荐直接用内置内核（{bundledText}）——不用联网。");
            }

            return;
        }

        SiteKernelText.Text = "ADOFAITools 最新内核：查询中…";

        try
        {
            var site = await KernelBootstrapper.FindLatestSiteKernelAsync(client);
            if (query != _kernelQuery) return;

            if (site is null)
            {
                SiteKernelText.Text = $"ADOFAITools 上没有找到 UnityModManager　·　Aurora 内置内核：{bundledText}";
                Recommend(KernelChoice.Bundled, $"站点上没有内核，推荐使用内置内核（{bundledText}）。");
                return;
            }

            var siteVersion = site.Value.VersionId;
            SiteKernelText.Text = $"ADOFAITools 最新内核：{siteVersion}　·　Aurora 内置内核：{bundledText}";

            if (bundled is null)
            {
                Recommend(KernelChoice.Site, $"内置内核缺失，推荐从 ADOFAITools 获取 {siteVersion}。");
                return;
            }

            var diff = KernelService.CompareVersions(siteVersion, bundled.Version);

            if (diff == 0)
            {
                Recommend(KernelChoice.Bundled,
                    $"两边都是 {siteVersion}，推荐用内置内核——不用下载，也不受网络影响。");
            }
            else if (diff > 0)
            {
                Recommend(KernelChoice.Site,
                    $"站点上的 {siteVersion} 比内置的 {bundledText} 新，推荐从 ADOFAITools 获取。");
            }
            else
            {
                // 工具库的版本由站长维护：站点标注的最新版本就是推荐版本，
                // 即使版本号比内置的旧（例如新版本有问题时，站长会把稳定版标为最新）
                Recommend(KernelChoice.Site,
                    $"站点标注的最新版本是 {siteVersion}（内置为 {bundledText}），推荐按站点标注获取。");
            }
        }
        catch (AdofaiToolsException ex)
        {
            if (query != _kernelQuery) return;
            SiteKernelText.Text = $"ADOFAITools 暂时不可用（{ex.Message}）　·　可用内置内核：{bundledText}";
            Recommend(KernelChoice.Bundled, $"站点连不上，推荐使用内置内核（{bundledText}）。");
        }
    }

    /// <summary>
    /// 把"推荐哪一个"落到界面上：推荐的那个用主按钮样式 + 文案带「推荐」，
    /// 再用一句话说明为什么（版本对比 / 没填 key / 站点连不上）。
    /// </summary>
    private void Recommend(KernelChoice choice, string reason)
    {
        var bundledRecommended = choice == KernelChoice.Bundled;
        var siteRecommended = choice == KernelChoice.Site;

        InstallBundledButton.Style = (Style)Application.Current.Resources[bundledRecommended ? "AccentButtonStyle" : "DefaultButtonStyle"];
        InstallFromSiteButton.Style = (Style)Application.Current.Resources[siteRecommended ? "AccentButtonStyle" : "DefaultButtonStyle"];

        InstallBundledButton.Content = bundledRecommended ? "使用内置内核（推荐）" : "使用内置内核";
        // 不写「最新」：站点版本可能比内置还旧（点下去等于降级），上面那行已经列出两边版本
        InstallFromSiteButton.Content = siteRecommended ? "从 ADOFAITools 获取（推荐）" : "从 ADOFAITools 获取";

        KernelAdviceText.Text = reason;
        KernelAdviceBox.Visibility = Visibility.Visible;
    }

    private async void InstallFromSite_Click(object sender, RoutedEventArgs e)
    {
        var loader = CreateLoader();
        if (loader is null)
        {
            Report(false, "请先在第 1 步设置游戏目录。");
            return;
        }

        var client = AppServices.CreateApiClient();
        if (client is null)
        {
            Report(false, "尚未配置 ADOFAITools 地址，可改用内置内核。");
            return;
        }

        using var operation = AppServices.HoldInstance();
        BeginInstall();
        try
        {
            var progress = new InlineProgress<string>(message => Report(true, message), DispatcherQueue);
            var result = await new KernelBootstrapper(loader).InstallFromSiteAsync(client, progress);
            Report(result.Success, result.Message);
        }
        catch (AdofaiToolsException ex)
        {
            Report(false, ex.Message + "　（可改用内置内核）");
        }
        finally
        {
            EndInstall();
        }
    }

    private async void InstallBundled_Click(object sender, RoutedEventArgs e)
    {
        var loader = CreateLoader();
        if (loader is null)
        {
            Report(false, "请先在第 1 步设置游戏目录。");
            return;
        }

        using var operation = AppServices.HoldInstance();
        BeginInstall();
        try
        {
            var result = await Task.Run(() => new KernelBootstrapper(loader).InstallBundled());
            Report(result.Success, result.Message);
        }
        finally { EndInstall(); }
    }

    private async void ImportKernel_Click(object sender, RoutedEventArgs e)
    {
        var loader = CreateLoader();
        if (loader is null)
        {
            Report(false, "请先在第 1 步设置游戏目录。");
            return;
        }

        var zip = await FilePicker.OpenAsync("导入内核", ".zip");
        if (zip == null || !IsLoaded) return;

        using var operation = AppServices.HoldInstance();
        BeginInstall();
        try
        {
            var kernel = new KernelService(loader);
            var (imported, message) = await kernel.ImportAsync(zip, allowLocalFile: true);

            if (imported is null)
            {
                Report(false, message);
                return;
            }

            var result = await Task.Run(() => kernel.Deploy(imported));
            Report(result.Success, result.Message);
        }
        finally
        {
            EndInstall();
        }
    }

    // ---------------- 第 3 步：资源站 ----------------

    private void RefreshSourceStep()
    {
        var custom = AdofaiToolsSource.CreateCustomSite();

        _syncingSources = true;
        try
        {
            WizardSiteCheck.Content = AppServices.SiteDisplayName;
            WizardCustomCheck.Visibility = custom is null ? Visibility.Collapsed : Visibility.Visible;

            if (_applyDefaultSources && !_sourcesTouched)
            {
                WizardSiteCheck.IsChecked = true;
                WizardModriftCheck.IsChecked = false;
                WizardTufCheck.IsChecked = false;
                WizardModlistCheck.IsChecked = false;
                WizardCustomCheck.IsChecked = false;
                WizardSourceHint.Text = "默认只启用 ADOFAITools；需要其它来源时直接勾上即可。";
            }
            else
            {
                WizardSiteCheck.IsChecked = RemoteSources.IsSiteEnabled();
                WizardModriftCheck.IsChecked = RemoteSources.IsEnabled("modrift");
                WizardTufCheck.IsChecked = RemoteSources.IsEnabled("tuf");
                WizardModlistCheck.IsChecked = RemoteSources.IsEnabled("modlist");
                WizardCustomCheck.IsChecked = custom is not null && RemoteSources.IsEnabled(custom.Id);
                WizardSourceHint.Text = string.Empty;
            }
        }
        finally
        {
            _syncingSources = false;
        }
    }

    private (CheckBox Box, string Id)[] SourceCheckboxes()
    {
        var custom = AdofaiToolsSource.CreateCustomSite();
        return
        [
            (WizardSiteCheck, RemoteSources.SiteId),
            (WizardModriftCheck, "modrift"),
            (WizardTufCheck, "tuf"),
            (WizardModlistCheck, "modlist"),
            (WizardCustomCheck, custom?.Id ?? "custom"),
        ];
    }

    private void WizardSource_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingSources)
        {
            return;
        }

        var visible = SourceCheckboxes().Where(m => m.Box.Visibility == Visibility.Visible).ToList();

        if (visible.All(m => m.Box.IsChecked != true))
        {
            if (sender is CheckBox clicked)
            {
                _syncingSources = true;
                clicked.IsChecked = true;
                _syncingSources = false;
            }

            WizardSourceHint.Text = "至少要保留一个来源。";
            return;
        }

        SaveSourceSelection(visible);
        _sourcesTouched = true;
        WizardSourceHint.Text = "已保存。可在「设置 → Mod 来源」中修改。";
    }

    private static void SaveSourceSelection(IEnumerable<(CheckBox Box, string Id)> items)
    {
        var disabled = AppServices.Settings.Settings.DisabledSources;
        disabled.Clear();
        foreach (var (box, id) in items)
        {
            if (box.IsChecked != true)
            {
                disabled.Add(id);
            }
        }

        AppServices.Settings.Save();
    }

    /// <summary>第一次使用且没动过第 3 步时：默认只留 ADOFAITools。</summary>
    private static void ApplyDefaultSources()
    {
        var disabled = AppServices.Settings.Settings.DisabledSources;
        disabled.Clear();
        disabled.Add("modrift");
        disabled.Add("tuf");
        disabled.Add("modlist");
        if (AdofaiToolsSource.CreateCustomSite() is { } custom)
        {
            disabled.Add(custom.Id);
        }
    }

    private async void TestWizardApi_Click(object sender, RoutedEventArgs e)
    {
        var client = AppServices.CreateApiClient();
        if (client is null)
        {
            WizardApiStatusText.Text = "✗ 尚未配置 ADOFAITools 地址。";
            return;
        }

        WizardApiStatusText.Text = "正在测试连接…";

        try
        {
            var page = await client.GetModsAsync(1, 1);
            WizardApiStatusText.Text = $"✓ 连接成功，ADOFAITools 共有 {page.Total} 个资源。";
        }
        catch (AdofaiToolsException ex)
        {
            WizardApiStatusText.Text = "✗ " + ex.Message;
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
        catch (Exception ex) { Report(false, $"无法打开站点：{ex.Message}"); }
    }

    // ---------------- 导航 ----------------

    private void Back_Click(object sender, RoutedEventArgs e) => SetStep(Math.Max(1, _step - 1));

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_step == 1 && !AppServices.SelectDirectory(GamePathBox.Text, out var error))
        {
            GameStatusText.Text = error + " 也可以跳过此步。";
            return;
        }
        SetStep(Math.Min(3, _step + 1));
    }

    private void SkipStep_Click(object sender, RoutedEventArgs e)
    {
        if (_installing)
        {
            if (LeaveNotice.IsOpen) LeaveNotice.IsOpen = false;
            else Hide();
            return;
        }
        if (_step < 3)
        {
            SetStep(_step + 1);
        }
    }

    private void Finish_Click(object sender, RoutedEventArgs e) => Hide();

    // 首次启动允许关闭向导直接进入主窗口，和点「完成」使用同一套来源规则。
    internal void CompleteInitialSetup()
    {
        // 第一次使用、且用户没在第 3 步改过：默认只启用 ADOFAITools
        if (_applyDefaultSources && !_sourcesTouched)
        {
            ApplyDefaultSources();
        }

        AppServices.Settings.Settings.HasCompletedSetup = true;
        AppServices.Settings.Save();
    }

    private bool _installing;
    private bool _leaveConfirmed;

    private void BeginInstall()
    {
        ++_kernelQuery;
        _installing = true;
        // 安装期间保留一个可以获得键盘焦点的入口，让 Esc 仍然作用于向导。
        SkipStepButton.Content = "关闭向导…";
        SkipStepButton.Focus(FocusState.Programmatic);
        SetKernelButtonsEnabled(false);
        BackButton.IsEnabled = NextButton.IsEnabled = false;
    }

    private void EndInstall()
    {
        _installing = false;
        LeaveNotice.IsOpen = false;
        SkipStepButton.Content = "跳过这步";
        BackButton.IsEnabled = NextButton.IsEnabled = true;
        if (IsLoaded) RefreshLoaderStatus();
        else App.Shell.RefreshLaunchPage();
    }

    private void Wizard_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        // 同一个 XamlRoot 无法再弹出第二个 ContentDialog。就地确认离开，
        // 不取消正在执行的安装；独立的写入保护仍会拦截主窗口退出。
        if (!_installing || _leaveConfirmed) return;
        args.Cancel = true;
        StatusBar.Visibility = Visibility.Collapsed;
        SkipStepButton.Content = "继续等待";
        LeaveNotice.IsOpen = true;
    }

    private void LeaveNotice_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        StatusBar.Visibility = Visibility.Visible;
        if (_installing) SkipStepButton.Content = "关闭向导…";
    }

    private void LeaveWizard_Click(object sender, RoutedEventArgs e)
    {
        _leaveConfirmed = true;
        Hide();
    }
}
