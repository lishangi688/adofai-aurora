using System.Net.Http;
using AdofaiModManager.Models;
using AdofaiModManager.Services.Sources;

namespace AdofaiModManager.Services;

/// <summary>只尝试检查时保留的来源。每次换源前重新确认检查结果和站点身份。</summary>
internal static class ModUpdateDownload
{
    internal static bool Matches(UpdateCheckResult candidate, AppSettings settings)
    {
        if (candidate.DownloadUrl != null)
            return settings.CheckGitHubUpdates && ExternalLinks.IsHttpUrl(candidate.DownloadUrl);
        var id = candidate.RemoteSourceId ?? RemoteSources.SiteId;
        if (settings.DisabledSources.Contains(id, StringComparer.OrdinalIgnoreCase)) return false;
        if (id is not (RemoteSources.SiteId or "custom")) return true;
        var url = id == RemoteSources.SiteId ? settings.ApiBaseUrl : settings.CustomSiteUrl;
        return ExternalLinks.IsHttpUrl(url) && new AdofaiToolsClient(url!, null).SiteIdentity == candidate.SiteIdentity;
    }

    internal static async Task<InstallResult> RunAsync(UpdateCheckResult result,
        Func<UpdateCheckResult, bool> valid, Func<UpdateCheckResult, Task<InstallResult>> attempt)
    {
        InstallResult? last = null;
        foreach (var candidate in result.Alternatives.Prepend(result))
        {
            if (!valid(candidate)) return new(false, "更新来源或本地 Mod 已改变，请重新检查更新。");
            try { last = await attempt(candidate); }
            catch (Exception ex) when (ex is AdofaiToolsException or HttpRequestException or HttpIOException)
            {
                last = InstallResult.DownloadFailed(ex.Message);
            }
            if (last.Success && candidate != result)
                return last with { Message = $"{last.Message}\n（已改用 {candidate.SourceLabel} 版本 {candidate.RemoteVersion}）" };
            if (!last.CanRetryDownload) return last;
        }
        return last!;
    }
}
