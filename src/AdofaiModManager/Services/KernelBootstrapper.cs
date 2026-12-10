using AdofaiModManager.Models;

namespace AdofaiModManager.Services;

/// <summary>
/// 内核安装的"编排"层：把「本地内核管理」（KernelService）和「资源站查最新版」组合起来。
///
/// 单独拆出来的原因：KernelService 不应该依赖资源站客户端
/// （这样它保持独立、也能被隔离的测试项目单独编译）。
/// </summary>
public sealed class KernelBootstrapper(LoaderService loader)
{
    public KernelService Kernel { get; } = new(loader);

    /// <summary>
    /// 装/修加载器：能连上站点就用站长在 ATL 上标注的「最新版本」，否则用内置内核。
    /// （首次向导和「UMM 环境」页共用）
    /// </summary>
    public async Task<InstallResult> InstallBestAsync(
        AdofaiToolsClient? client,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var recommendation = await GetRecommendationAsync(client, ct);
        if (recommendation is null)
        {
            return new InstallResult(false, "内置内核缺失，请重新安装本软件。");
        }

        if (!recommendation.FromSite)
        {
            progress?.Report($"正在使用内置内核 {recommendation.Version}…");
            return Kernel.Deploy(Kernel.GetBundled()!);
        }

        try
        {
            progress?.Report($"正在下载 {AppServices.SiteDisplayName} 内核 {recommendation.Version}…");
            var intent = await client!.CreateToolDownloadIntentAsync(recommendation.FileId!, ct);
            var (imported, message) = await Kernel.ImportAsync(
                intent.Url,
                recommendation.Version,
                ct,
                sha256: recommendation.Sha256);

            return imported is not null
                ? Kernel.Deploy(imported)
                : new InstallResult(false, message);
        }
        catch (Exception ex)
        {
            // 站点推荐了版本但下载失败：明确报错，不偷偷换成内置内核
            // （内置内核可能正是站长没有标为最新的版本）
            return new InstallResult(false, $"下载内核失败：{ex.Message}");
        }
    }

    /// <summary>强制从资源站下载并部署最新内核（资源站没有则失败）。</summary>
    public async Task<InstallResult> InstallFromSiteAsync(
        AdofaiToolsClient client,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var site = await FindLatestSiteKernelAsync(client, ct);
        if (site is null)
        {
            return new InstallResult(false, "ADOFAITools 上没有找到 UnityModManager，可改用内置内核或导入本地 zip。");
        }

        progress?.Report($"正在下载 ADOFAITools 内核 {site.Value.VersionId}…");
        var intent = await client.CreateToolDownloadIntentAsync(site.Value.FileId, ct);
        var (imported, message) = await Kernel.ImportAsync(
            intent.Url,
            site.Value.VersionId,
            ct,
            sha256: site.Value.Sha256);

        return imported is not null ? Kernel.Deploy(imported) : new InstallResult(false, message);
    }

    /// <summary>只部署 Aurora 内置内核（离线可用）。</summary>
    public InstallResult InstallBundled()
    {
        var bundled = Kernel.GetBundled();
        return bundled is null
            ? new InstallResult(false, "内置内核缺失，请重新安装本软件。")
            : Kernel.Deploy(bundled);
    }

    /// <summary>
    /// 推荐的内核版本：能连上站点时用站长在 ATL 上标注的「最新版本」，
    /// 站点不可用时退回内置内核。
    ///
    /// 注意：不能"取站点和内置里版本号更高的那个"。工具库里的版本由站长维护，
    /// 例如 0.34.0 有问题时，站长会把 0.33.3 标为最新，内置内核可能已经跟到 0.34.0；
    /// 这时用户的推荐版本仍应是 0.33.3。
    /// </summary>
    public async Task<KernelRecommendation?> GetRecommendationAsync(
        AdofaiToolsClient? client,
        CancellationToken ct = default)
    {
        var bundled = Kernel.GetBundled();

        if (client is not null)
        {
            try
            {
                var site = await FindLatestSiteKernelAsync(client, ct);
                if (site is { } s)
                {
                    return new KernelRecommendation(s.VersionId, true, s.FileId, s.Sha256);
                }
            }
            catch (AdofaiToolsException)
            {
                // 站点不可用：退回内置内核
            }
            catch (Exception)
            {
                // 同上
            }
        }

        return bundled is null
            ? null
            : new KernelRecommendation(bundled.Version, false, null, null);
    }

    /// <summary>
    /// UnityModManager 在 ADOFAI Tools 工具库里的 slug（固定值，不按名字搜索）。
    ///
    /// 这里下到的内核会把 winhttp.dll 部署进游戏目录、注入游戏进程，
    /// 不能用"名字里包含 UnityModManager"这种谁都能满足的条件来认。
    /// 站点上的条目如果重建、slug 变了，认不出来只会退回内置内核，不会装错东西。
    /// </summary>
    public const string SiteKernelSlug = "tool-1717b65f";

    /// <summary>从资源站「工具库」取 UnityModManager 的最新版本与文件。</summary>
    public static async Task<(string VersionId, string FileId, string? Sha256)?> FindLatestSiteKernelAsync(
        AdofaiToolsClient client,
        CancellationToken ct = default)
    {
        // 只认 ADOFAI Tools：默认站点被换成别的地址时，不从那里取要注入游戏的内核
        if (!AppServices.IsAdofaiToolsHost(client.ApiRoot))
        {
            return null;
        }

        ToolDetail detail;
        try
        {
            detail = await client.GetToolDetailAsync(SiteKernelSlug, ct);
        }
        catch (AdofaiToolsException)
        {
            // 404（条目不存在 / 自定义站点上没有这个 slug）等：当作站点上没有内核
            return null;
        }

        if (!string.Equals(detail.Slug, SiteKernelSlug, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // 站长在站点上标注的「最新版本」优先；没有标注时才退回版本号最高的
        var version = PickRecommendedVersion(detail);

        var file = version?.PrimaryFile;
        return file is null || string.IsNullOrWhiteSpace(version!.VersionId)
            ? null
            : (version.VersionId, file.Id, file.Sha256);
    }

    /// <summary>
    /// 从工具详情里挑「推荐版本」：
    /// 1. 优先用站点标注的 latestVersion（站长手动维护，可能不是版本号最高的）；
    /// 2. 标注缺失、或标注的版本不在版本列表里时，退回版本号最高的那个。
    /// </summary>
    public static ToolVersion? PickRecommendedVersion(ToolDetail detail)
    {
        var declared = detail.LatestVersion?.VersionId;
        if (!string.IsNullOrWhiteSpace(declared))
        {
            var match = detail.Versions.FirstOrDefault(v =>
                string.Equals(v.VersionId, declared, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        // 注意：接口返回的 versions 不一定按新到旧排序
        return detail.Versions
            .Where(v => !string.IsNullOrWhiteSpace(v.VersionId))
            .OrderByDescending(v => v.VersionId!,
                Comparer<string>.Create((a, b) => KernelService.CompareVersions(a, b)))
            .FirstOrDefault();
    }
}

/// <summary>推荐给用户的内核版本（<see cref="FromSite"/> 表示来自 ATL 的「最新版本」标注）。</summary>
public sealed record KernelRecommendation(string Version, bool FromSite, string? FileId, string? Sha256);
