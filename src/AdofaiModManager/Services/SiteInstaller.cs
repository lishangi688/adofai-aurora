using System.IO;
using AdofaiModManager.Models;
using AdofaiModManager.Services.Sources;

namespace AdofaiModManager.Services;

/// <summary>
/// 从资源站安装一个 mod 的公共流程（供「在线 Mod」和「收藏」共用）。
///
/// 会优先用本地缓存的安装包（离线可重装），否则下载并顺手缓存。
/// </summary>
public sealed class SiteInstaller(AdofaiToolsClient client, ModService modService, string? mapKey = null)
{
    internal static string CacheKey(string apiRoot, string package) => ApiCache.Key("site", apiRoot, package);

    internal static (string Current, string? Legacy) CacheKeys(
        string apiRoot, string package, string platform, string? sha256)
    {
        // 原生游戏和 Proton 共用同一个用户缓存，下载链接又可能按平台重定向。
        // Windows 旧包缺站点，Linux 旧包缺平台。只有能用站点公布的哈希核实时才读取旧包。
        var siteKey = CacheKey(apiRoot, package);
        var linux = OperatingSystem.IsLinux();
        var current = linux ? ApiCache.Key("site", apiRoot, platform, package) : siteKey;
        var legacy = linux ? siteKey : package;
        return (current, string.IsNullOrWhiteSpace(sha256) ? null : legacy);
    }

    internal static ModVersionFile? PreferredFileFor(ModVersion? version, string platform) =>
        version?.Files.Where(file => file.CanInstall)
            .Select(file => (File: file, Match: ModLoaderHeuristics.MatchPlatform(file.Name, platform)))
            .Where(item => item.Match != PlatformMatch.Incompatible)
            .OrderByDescending(item => item.Match)
            .ThenByDescending(item => item.File.Loaders.Count > 0)
            .Select(item => item.File)
            .FirstOrDefault();

    public Task<InstallResult> InstallAsync(
        ModDetail detail,
        IProgress<int>? progress = null,
        CancellationToken ct = default,
        string? expectedId = null)
    {
        var version = detail.FindVersion();
        var file = PreferredFileFor(version, RemoteInstaller.Platform(modService.GamePath));
        return InstallAsync(detail, file, version?.VersionId, progress, ct, expectedId);
    }

    /// <param name="expectedId">更新已安装 mod 时传入它的 Id：包里的 Id 对不上就拒绝（见 ModService.InstallFromZip）</param>
    public async Task<InstallResult> InstallAsync(
        ModDetail detail,
        ModVersionFile? file,
        string? versionId,
        IProgress<int>? progress = null,
        CancellationToken ct = default,
        string? expectedId = null)
    {
        if (file is not { CanInstall: true } || detail.FindVersion(versionId)?.Files.Contains(file) != true)
        {
            return new InstallResult(false, "所选版本没有对应的 UMM 安装包，请刷新版本列表后重试。");
        }

        var platform = RemoteInstaller.Platform(modService.GamePath);
        if (ModLoaderHeuristics.MatchPlatform(file.Name, platform) == PlatformMatch.Incompatible)
            return new InstallResult(false, $"所选文件不适用于当前实例，请选择 {platform} 或通用安装包。");

        string? cacheName = null;
        string? legacyName = null;
        if (!string.IsNullOrWhiteSpace(versionId))
            (cacheName, legacyName) = CacheKeys(client.ApiRoot, $"{detail.Slug}-{versionId}-{file.Id}", platform, file.Sha256);
        var cachedZip = cacheName == null ? null : ModService.GetCachedZip(cacheName);
        var currentCache = cachedZip != null;
        if (cachedZip == null && legacyName != null)
            cachedZip = ModService.GetCachedZip(legacyName);

        // 1) 本地已有这一版的包 → 先核对站点哈希（旧缓存可能来自别的文件），再直接装
        if (cachedZip != null)
        {
            var cacheHashOk = string.IsNullOrWhiteSpace(file.Sha256)
                              || string.Equals(
                                  await Task.Run(() => ModService.ComputeSha256(cachedZip), ct),
                                  file.Sha256.Trim(),
                                  StringComparison.OrdinalIgnoreCase);

            if (cacheHashOk)
            {
                var fromCache = await Task.Run(() => modService.InstallFromZip(cachedZip, expectedId), ct);
                if (fromCache.Success)
                {
                    RememberSource(detail, fromCache);
                    return fromCache;
                }
            }
            else if (currentCache)
            {
                // 缓存不是当前文件，删掉重新下载，避免拿基础包去装完整包
                try { File.Delete(cachedZip); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppPaths.AppendDebugLog($"[install] 无法删除哈希不符的缓存：{ex.Message}");
                }
            }
        }

        // 2) 下载并安装（成功后会把包留在缓存里）
        var intent = await client.CreateDownloadIntentAsync(file.Id, ct);
        var result = await modService.InstallFromUrlAsync(
            intent.Url,
            progress,
            ct,
            cacheName,
            expectedId,
            file.Sha256,
            validateResponse: response => RemoteInstaller.Validate(response, file.Name ?? "", "资源站", platform));

        RememberSource(detail, result);
        return result;
    }

    /// <summary>记录"资源站 mod ↔ UMM Id"的对应，以及可从 GitHub 更新的线索。</summary>
    private void RememberSource(ModDetail detail, InstallResult result)
    {
        if (!result.Success || result.ModId is null)
        {
            return;
        }

        AppServices.InstallMap.Set(mapKey ?? detail.Id, result.ModId);

        var gitHub = detail.HomepageUrl ?? detail.SourceUrl;

        // 只在"还没有手动绑定"时才记：用户手填的更新源就是他的明确选择，
        // 不能每次从资源站重装都拿主页地址把它冲掉
        if (!string.IsNullOrWhiteSpace(gitHub) &&
            gitHub.Contains("github.com", StringComparison.OrdinalIgnoreCase) &&
            AppServices.UpdateSources.GetOverride(result.ModId) is null)
        {
            AppServices.UpdateSources.SetOverride(result.ModId, gitHub);
        }
    }
}
