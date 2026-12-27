using System.IO;
using AdofaiModManager.Models;

namespace AdofaiModManager.Services;

/// <summary>
/// 从资源站安装一个 mod 的公共流程（供「在线 Mod」和「收藏」共用）。
///
/// 会优先用本地缓存的安装包（离线可重装），否则下载并顺手缓存。
/// </summary>
public sealed class SiteInstaller(AdofaiToolsClient client, ModService modService)
{
    internal static string CacheKey(string cacheId, string package) => ApiCache.Key("site", cacheId, package);

    public Task<InstallResult> InstallAsync(
        ModDetail detail,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default,
        string? expectedId = null)
    {
        var version = detail.FindVersion();
        return InstallAsync(detail, version?.PreferredFile, version?.VersionId, progress, ct, expectedId);
    }

    /// <param name="expectedId">更新已安装 mod 时传入它的 Id：包里的 Id 对不上就拒绝（见 ModService.InstallFromZip）</param>
    public async Task<InstallResult> InstallAsync(
        ModDetail detail,
        ModVersionFile? file,
        string? versionId,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default,
        string? expectedId = null)
    {
        if (file is not { CanInstall: true } || detail.FindVersion(versionId)?.Files.Contains(file) != true)
        {
            return new InstallResult(false, "所选版本没有对应的 UMM 安装包，请刷新版本列表后重试。");
        }

        var legacyName = string.IsNullOrWhiteSpace(versionId)
            ? null
            : $"{detail.Slug}-{versionId}-{file.Id}";
        // 两个平台都按站点隔离下载。旧版 Windows 缓存没有来源，只有站点提供了哈希时才能复用。
        var cacheName = legacyName == null ? null : CacheKey(client.CatalogCacheId, legacyName);
        var cachedZip = cacheName == null ? null : ModService.GetCachedZip(cacheName);
        var fromCurrentSite = cachedZip != null;
        if (cachedZip == null && legacyName != null && OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(file.Sha256))
            cachedZip = ModService.GetCachedZip(legacyName);

        // 1) 本地已有这一版的包 → 先核对站点哈希（旧缓存可能来自别的文件），再直接装
        if (cachedZip != null)
        {
            progress?.Report(new("正在检查缓存…"));
            var cacheHashOk = string.IsNullOrWhiteSpace(file.Sha256)
                              || string.Equals(
                                  await Task.Run(() => ModService.ComputeSha256(cachedZip), ct),
                                  file.Sha256.Trim(),
                                  StringComparison.OrdinalIgnoreCase);

            if (cacheHashOk)
            {
                progress?.Report(new("正在从缓存安装…"));
                var fromCache = await Task.Run(() => modService.InstallFromZip(cachedZip, expectedId), ct);
                RememberSource(detail, fromCache);
                return fromCache;
            }
            else if (fromCurrentSite)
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
        progress?.Report(new("正在获取下载地址…"));
        var intent = await client.CreateDownloadIntentAsync(file.Id, ct);
        if (!ExternalLinks.IsHttpUrl(intent.Url)) return InstallResult.DownloadFailed("站点没有提供有效的下载地址。");
        var result = await modService.InstallFromUrlAsync(
            intent.Url,
            progress,
            ct,
            cacheName,
            expectedId,
            file.Sha256);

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

        AppServices.InstallMap.Set(client.InstallKey(detail.Id), result.ModId);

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
