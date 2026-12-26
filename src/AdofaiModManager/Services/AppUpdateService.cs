using System.IO;
using System.Net.Http;
using System.Text.Json;
using AdofaiModManager.Models;
using AdofaiModManager.Services.Sources;
using Microsoft.Win32;

namespace AdofaiModManager.Services;

/// <summary>Aurora 自身的分发形态：影响更新时推荐下载哪种文件。</summary>
public enum AppDistribution
{
    /// <summary>绿色版（解压即用）</summary>
    Portable,

    /// <summary>安装版（Inno Setup 装到 Program Files 或用户目录）</summary>
    Installed,
}

/// <summary>
/// Aurora 自身的新版本信息。
/// </summary>
/// <param name="Version">新版本号</param>
/// <param name="SourceLabel">来源（资源站 / GitHub）</param>
/// <param name="PageUrl">人看的页面（资源站首页 / GitHub 发布页）</param>
/// <param name="DownloadUrl">资源站的合并包直链（免鉴权签名直链）</param>
/// <param name="FileName">按当前安装形态选中的发布附件原名</param>
/// <param name="PortableUrl">GitHub：绿色版 zip</param>
/// <param name="InstallerUrl">GitHub：安装包 exe</param>
/// <param name="IsCombinedPackage">是否为"合并包"（里面同时含 portable/ 与安装包）</param>
/// <param name="IsLocalTestPackage">开发用的本地测试包（只有它的地址允许是本地文件路径）</param>
public sealed record AppUpdateInfo(
    string Version,
    string SourceLabel,
    string PageUrl,
    string? DownloadUrl = null,
    string? FileName = null,
    string? PortableUrl = null,
    string? InstallerUrl = null,
    bool IsCombinedPackage = false,
    bool IsLocalTestPackage = false,
    string? Sha256 = null)
{
    /// <summary>按当前形态（安装版 / 绿色版）挑一个合适的下载地址。</summary>
    public string? UrlFor(AppDistribution distribution)
    {
        if (IsCombinedPackage)
        {
            return DownloadUrl;
        }

        return distribution == AppDistribution.Installed
            ? InstallerUrl ?? DownloadUrl
            : PortableUrl ?? DownloadUrl;
    }
}

/// <summary>
/// Aurora 自身的更新检查（两条通道，思路和 mod 一致）：
///   ① **GitHub Releases** —— 作者首发，国内可能需要代理；
///   ② **资源站「工具库」** —— 站长会把 Aurora 也放到资源站上。
///
/// 并行检查已启用的来源，优先选较新版本；同版本按用户偏好选择可用的下载文件。
///
/// 这里只负责「检查」；下载、校验和替换在 <see cref="AppSelfUpdater"/> 里：
/// 安装版下载安装包后交给安装向导，绿色版解压后由外部脚本在 Aurora 退出后覆盖并重启。
/// </summary>
public static partial class AppUpdateService
{
    public const string GitHubOwner = "lishangi688";

    public const string GitHubRepo = "adofai-aurora";

    private static readonly HttpClient Http = CreateHttpClient();

    /// <summary>发布页（GitHub Releases）。</summary>
    public static string ReleasesPageUrl =>
        $"https://github.com/{GitHubOwner}/{GitHubRepo}/releases";

    /// <summary>仓库地址。</summary>
    public static string RepoUrl => $"https://github.com/{GitHubOwner}/{GitHubRepo}";

    internal static bool SiteEnabled => RemoteSources.IsSiteEnabled()
        && AppServices.IsAdofaiToolsHost(AppServices.Settings.Settings.ApiBaseUrl);

    /// <summary>检查新版本；没有新版本或检查失败都返回 null。</summary>
    public static async Task<AppUpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        // 开发用钩子：指定一个本地更新包，把"检查更新"直接当成发现新版本。
        // 仅当设置了环境变量 AMM_UPDATE_TEST_PACKAGE 时生效，正常使用不会触发。
        if (TestPackagePath is { } testPackage)
        {
            var test = BuildTestUpdate(testPackage);

            // 仍然按版本号判断，避免更新完之后反复提示
            var newer = KernelService.CompareVersions(test.Version, CurrentVersion) > 0;
            AppPaths.AppendDebugLog($"[appupdate] 测试包={testPackage} 包内版本={test.Version} 当前={CurrentVersion} 判定更新={newer}");

            return newer ? test : null;
        }

        AppPaths.AppendDebugLog($"[appupdate] 开始检查（当前 {CurrentVersion}）");

        var settings = AppServices.Settings.Settings;
        var preferGitHub = settings.PreferGitHubForAppUpdates;
        var client = SiteEnabled ? AppServices.CreateApiClient() : null;
        var githubTask = settings.CheckGitHubUpdates ? CheckGitHubAsync(ct) : Task.FromResult<AppUpdateInfo?>(null);
        var site = client is null ? null : await CheckSiteAsync(client, ct);
        var github = await githubTask;
        ct.ThrowIfCancellationRequested();
        if (github is not null && KernelService.CompareVersions(github.Version, CurrentVersion) <= 0) github = null;
        if (site is null || client is null) return github;
        // 检查期间用户可能已切换来源。界面会丢弃旧结果，这里也跳过旧的下载请求。
        if (preferGitHub != settings.PreferGitHubForAppUpdates || !SiteEnabled) return null;

        return await SelectDownloadAsync(github, site, Distribution, preferGitHub,
            id => client.CreateToolDownloadIntentAsync(id, ct), ct);
    }

    internal sealed record SiteUpdate(AppUpdateInfo Info, ToolVersionFile? File);

    // 两边都已筛掉当前版和旧版。优先比较版本，仅为可能采用的 ATL 文件申请直链。
    internal static async Task<AppUpdateInfo> SelectDownloadAsync(AppUpdateInfo? github, SiteUpdate site,
        AppDistribution distribution, bool preferGitHub, Func<string, Task<DownloadIntent>> getIntent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (github is not null)
        {
            var order = KernelService.CompareVersions(github.Version, site.Info.Version);
            if (order > 0) return github;
            if (order < 0 || !ExternalLinks.IsHttpUrl(github.UrlFor(distribution))) github = null;
            else if (preferGitHub) return github;
        }

        if (site.File is { } file && !string.IsNullOrWhiteSpace(file.Id))
        {
            try
            {
                var intent = await getIntent(file.Id);
                ct.ThrowIfCancellationRequested();
                if (ExternalLinks.IsHttpUrl(intent.Url))
                {
                    return site.Info with
                    {
                        DownloadUrl = intent.Url,
                        FileName = file.Name,
                        IsCombinedPackage = file.Name?.Contains("-all", StringComparison.OrdinalIgnoreCase) == true,
                        Sha256 = file.Sha256,
                    };
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                AppPaths.AppendDebugLog("[appupdate] 未能获取 ADOFAITools 下载地址");
            }
        }

        // 仅可切到同版本的可用下载；否则保留新版发布页供用户手动下载。
        return github ?? site.Info;
    }

    /// <summary>
    /// 当前是「安装版」还是「绿色版」。
    /// 影响更新引导：安装版建议下载安装包；绿色版直接下载 zip 覆盖即可。
    /// </summary>
    public static AppDistribution Distribution => LazyDistribution.Value;

    // 判断要把注册表里所有卸载项扫一遍；进程运行期间不会变，算一次就够
    //（启动会话头、每条崩溃日志、更新提示都要用它）
    private static readonly Lazy<AppDistribution> LazyDistribution = new(DetectDistribution);

    /// <summary>开发用：本地更新包路径（环境变量 AMM_UPDATE_TEST_PACKAGE）</summary>
    private static string? TestPackagePath
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("AMM_UPDATE_TEST_PACKAGE");
            return !string.IsNullOrWhiteSpace(value) && File.Exists(value) ? value : null;
        }
    }

    /// <summary>
    /// 开发用：把本地更新包包装成"发现新版本"，用于验证自动更新流程。
    /// 版本号从包内 update.json 读取（读不到就用当前版本 +0.0.1 造一个）。
    /// </summary>
    private static AppUpdateInfo BuildTestUpdate(string packagePath)
    {
        var version = ReadVersionFromPackage(packagePath) ?? BumpPatch(CurrentVersion);

        return new AppUpdateInfo(
            version,
            "本地测试包",
            ReleasesPageUrl,
            DownloadUrl: packagePath,
            FileName: Path.GetFileName(packagePath),
            IsCombinedPackage: packagePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase),
            IsLocalTestPackage: true);
    }

    private static string? ReadVersionFromPackage(string packagePath)
    {
        try
        {
            if (!packagePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            using var archive = System.IO.Compression.ZipFile.OpenRead(packagePath);
            var entry = archive.Entries.FirstOrDefault(e =>
                e.FullName.Equals("update.json", StringComparison.OrdinalIgnoreCase));

            if (entry is null)
            {
                return null;
            }

            using var stream = entry.Open();
            using var document = JsonDocument.Parse(stream);

            return document.RootElement.TryGetProperty("version", out var versionElement)
                ? versionElement.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string BumpPatch(string version)
    {
        var parts = version.Split('.');
        if (parts.Length >= 2 && int.TryParse(parts[^1], out var patch))
        {
            parts[^1] = (patch + 1).ToString();
            return string.Join('.', parts);
        }

        return version + ".1";
    }

    /// <summary>给用户的更新建议（一句话）。</summary>
    public static string DistributionHint => Distribution == AppDistribution.Installed
        ? "你是「安装版」：会下载安装包并自动打开，按提示完成安装即可。"
        : "你是「绿色版」：会下载 zip 并自动解压覆盖，完成后自动重启。";

    /// <summary>GitHub：取最新 Release 的 tag，并尽量拿到绿色版 zip 与安装包 exe 的直链。</summary>
    private static async Task<AppUpdateInfo?> CheckGitHubAsync(CancellationToken ct)
    {
        try
        {
            var api = $"https://api.github.com/repos/{GitHubOwner}/{GitHubRepo}/releases/latest";

            using var request = new HttpRequestMessage(HttpMethod.Get, api);
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using var response = await Http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                // 404 通常表示还没发过 Release —— 属于正常情况
                return null;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = document.RootElement;

            var tag = root.TryGetProperty("tag_name", out var tagElement) ? tagElement.GetString() : null;
            var page = root.TryGetProperty("html_url", out var pageElement) ? pageElement.GetString() : null;

            var version = tag?.TrimStart('v', 'V');
            if (string.IsNullOrWhiteSpace(version))
            {
                return null;
            }

            // 从 Release 资产里挑出「绿色版 zip」和「安装包 exe」
            var files = new ToolVersion();

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nameElement) ? nameElement.GetString() ?? string.Empty : string.Empty;
                    var url = asset.TryGetProperty("browser_download_url", out var urlElement) ? urlElement.GetString() : null;

                    if (!ExternalLinks.IsHttpUrl(url))
                    {
                        continue;
                    }

                    files.Files.Add(new ToolVersionFile { Name = name, Id = url! });
                }
            }

            var portable = SelectSiteFile(files, AppDistribution.Portable);
            var installer = SelectSiteFile(files, AppDistribution.Installed);
            return new AppUpdateInfo(
                version,
                "GitHub",
                page ?? ReleasesPageUrl,
                FileName: Distribution == AppDistribution.Installed ? installer?.Name : portable?.Name,
                PortableUrl: portable?.Id,
                InstallerUrl: installer?.Id);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Aurora 在 ADOFAI Tools 工具库里的 slug（固定值，不按名字搜索）。
    ///
    /// 以前是"名字里包含 Aurora 就认成自己"，工具库里任何同名或名字相近的条目都能让所有用户
    /// 收到"发现新版本"，而「立即更新」会直接运行 / 解压它。站点上的条目如果重建、slug 变了，
    /// 这里认不出来只会让资源站通道失效（GitHub 通道照常），不会装错东西。
    /// </summary>
    public const string SiteToolSlug = "adofai-mod-manager";

    /// <summary>资源站：先检查版本及文件，不为未选中的来源申请下载。</summary>
    private static async Task<SiteUpdate?> CheckSiteAsync(AdofaiToolsClient client, CancellationToken ct)
    {
        // 只认 ADOFAI Tools：用户把「默认站点」换成别的地址时，那个站点不能给 Aurora 推送可执行的更新
        if (!AppServices.IsAdofaiToolsHost(client.ApiRoot))
        {
            AppPaths.AppendDebugLog("[appupdate] 默认站点不是 ADOFAI Tools，跳过资源站通道");
            return null;
        }

        try
        {
            var baseUrl = AppServices.Settings.Settings.ApiBaseUrl.TrimEnd('/');
            var detail = await client.GetToolDetailAsync(SiteToolSlug, ct);

            if (!string.Equals(detail.Slug, SiteToolSlug, StringComparison.OrdinalIgnoreCase))
            {
                AppPaths.AppendDebugLog($"[appupdate] 资源站返回的条目 slug={detail.Slug}，与预期不符，跳过");
                return null;
            }

            var newest = NewerSiteVersion(detail, CurrentVersion);
            var version = newest?.VersionId;

            AppPaths.AppendDebugLog(
                $"[appupdate] 资源站条目：{detail.DisplayName}（slug={detail.Slug}）可更新版本={version ?? "无"}");

            if (string.IsNullOrWhiteSpace(version))
            {
                return null;
            }

            return new SiteUpdate(new AppUpdateInfo(version, "ADOFAITools", baseUrl),
                SelectSiteFile(newest, Distribution));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 一行环境摘要：版本 / 系统 / 架构 / 安装形态。
    /// 会话头、崩溃日志、导出的诊断包都用它 —— 拿到日志一眼就能看出运行环境。
    /// </summary>
    public static string DescribeEnvironment()
    {
        string distribution;
        try
        {
            distribution = Distribution switch
            {
                AppDistribution.Installed => "安装版",
                AppDistribution.Portable => "绿色版",
                _ => "未知形态",
            };
        }
        catch
        {
            distribution = "未知形态";
        }

        return $"Aurora {CurrentVersion} / {System.Runtime.InteropServices.RuntimeInformation.OSDescription} / "
               + $"{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture} / {distribution}";
    }

    /// <summary>
    /// 判断当前跑的是安装版还是绿色版：
    /// Inno Setup 安装时会在注册表里写卸载项（含 InstallLocation），
    /// 如果该项指向的目录正好是当前程序所在目录，就说明是安装版。
    /// </summary>
    private static AppDistribution DetectDistribution()
    {
        try
        {
            var exeDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                using var uninstall = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null)
                {
                    continue;
                }

                foreach (var sub in uninstall.GetSubKeyNames())
                {
                    using var key = uninstall.OpenSubKey(sub);
                    if (key?.GetValue("DisplayName") is not string displayName)
                    {
                        continue;
                    }

                    if (!displayName.Contains("Aurora", StringComparison.OrdinalIgnoreCase)
                        && !displayName.Contains("ADOFAI Mod Manager", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var location = key.GetValue("InstallLocation") as string;
                    if (string.IsNullOrWhiteSpace(location))
                    {
                        // 退而求其次：从卸载命令里把目录抠出来
                        var command = key.GetValue("UninstallString") as string;
                        if (!string.IsNullOrWhiteSpace(command))
                        {
                            location = Path.GetDirectoryName(command.Trim().Trim('"'));
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(location) &&
                        string.Equals(
                            location!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                            exeDir,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return AppDistribution.Installed;
                    }
                }
            }
        }
        catch
        {
            // 读注册表失败就当绿色版（更保守：不会给出"覆盖安装"的错误建议）
        }

        return AppDistribution.Portable;
    }

    /// <summary>接口返回的 versions 不一定按新到旧排序，这里自己挑最新的。</summary>
    // 同版或旧版无需申请下载意图，版本号和文件始终来自同一条记录。
    internal static ToolVersion? NewerSiteVersion(ToolDetail detail, string current) =>
        detail.Versions
            .Where(v => !string.IsNullOrWhiteSpace(v.VersionId) && KernelService.CompareVersions(v.VersionId, current) > 0)
            .OrderByDescending(v => v.VersionId!, Comparer<string>.Create(KernelService.CompareVersions))
            .FirstOrDefault();

    internal static bool IsSetupExecutable(string fileName) =>
        fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
        (fileName.Equals("Setup.exe", StringComparison.OrdinalIgnoreCase) ||
         fileName.StartsWith("Aurora-Setup-", StringComparison.OrdinalIgnoreCase) ||
         fileName.StartsWith("Aurora-Installer-", StringComparison.OrdinalIgnoreCase) ||
         fileName.StartsWith("AdofaiModManager-Setup-", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 从工具版本的文件列表里，按当前安装形态选一个：
    /// 安装版优先 Setup.exe，绿色版优先普通 zip，合并包作为兼容回退。
    /// 资源站没有文件角色字段，只能按文件名判断；发布时文件名必须保持稳定。
    /// </summary>
    internal static ToolVersionFile? SelectSiteFile(ToolVersion? version, AppDistribution distribution)
    {
        if (version is null)
        {
            return null;
        }

        var files = version.Files.Count > 0
            ? version.Files
            : version.File is null ? [] : [version.File];

        if (files.Count == 0)
        {
            return null;
        }

        // GitHub 与资源站使用同一份分发规则。显式识别发布产物，避免把调试符号等附件当主程序。
        int Rank(ToolVersionFile file)
        {
            var name = file.Name?.ToLowerInvariant() ?? "";
            if (!name.StartsWith("aurora-") && !name.StartsWith("adofaimodmanager-")) return 0;
            if (name.Contains("setup") || name.Contains("installer"))
            {
                if (distribution != AppDistribution.Installed) return 0;
                if (IsSetupExecutable(name)) return 3;
                return name.EndsWith(".zip") && IsSetupExecutable(Path.ChangeExtension(name, ".exe")) ? 2 : 0;
            }
            if (name.EndsWith("-all.zip")) return 1;
            return distribution == AppDistribution.Portable &&
                (name.EndsWith("-win-x64.zip") || name.EndsWith("-portable.zip")) ? 2 : 0;
        }
        return files.Where(f => Rank(f) > 0).MaxBy(Rank);
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Aurora/{CurrentVersion}");
        return client;
    }
}
