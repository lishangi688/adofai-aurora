using System.Net.Http;
using System.Text.Json;

namespace AdofaiModManager.Services;

/// <summary>可信来源公布的 UMM 压缩包哈希。Version 为 null 表示来源没有标明版本，只用于匹配哈希。</summary>
/// <param name="FromAuthor">true = UMM 作者自己发布的文件；false = 资源站转存的副本</param>
internal sealed record KernelHash(string? Version, string Sha256, string Source, bool FromAuthor = true);

internal enum KernelTrust
{
    /// <summary>与可信来源公布的文件完全相同</summary>
    Official,

    /// <summary>与资源站收录的文件相同，但作者发布的同版本文件不同</summary>
    Conflict,

    /// <summary>可信来源有这个版本，但文件不同</summary>
    Mismatch,

    /// <summary>没有可供核对的记录（断网，或可信来源没有收录这个版本）</summary>
    Unknown,
}

internal sealed record KernelVerdict(KernelTrust Trust, string Sha256, KernelHash? Match = null, bool Online = true)
{
    /// <summary>核对通过时显示的一句话。资源站的副本不说成"官方原版"。</summary>
    internal string Confirmation => Match is not { } match ? ""
        : match.FromAuthor ? $"已确认是官方原版（{match.Source}）。" : $"与 {match.Source} 收录的文件一致。";
}

/// <summary>
/// 核对本地 UMM 压缩包是不是作者发布的原版。
///
/// UMM 的程序没有数字签名，结构和版本号都能照抄，只有压缩包哈希能说明"没有被改过"。
/// 包里的 winhttp.dll 会加载进游戏进程，所以部署前必须核对。Mod 没有统一的官方来源，不做这种检查。
/// </summary>
internal static class KernelVerifier
{
    internal const string DownloadPage = "https://github.com/newman55/unity-mod-manager/releases";
    private const string ReleasesApi = "https://api.github.com/repos/newman55/unity-mod-manager/releases?per_page=30";
    private const string Author = "newman55";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);
    private static readonly HttpClient Http = CreateClient();

    // 断网时也能核对。0.33.3～0.34.2 均来自作者在 Nexus Mods（site/mods/21）或 GitHub 发布的文件。
    internal static readonly KernelHash[] BuiltIn =
    [
        new("0.33.3", "0b73e7e4ea0232567fe9f886c638f634718d0d8e5b9da43cc1146f078f8da7ce", "UMM 官方发布"),
        new("0.34.0", "feab6c280f826beec67fe7cb9275476ef5575b89f85e9e8a55f637b2e30d445a", "UMM 官方发布"),
        new("0.34.1", "aa07b18f848f7745e95a06ee25f5e840874aaaa5ef278f297a9a70616f6fa58d", "UMM 官方发布"),
        new("0.34.2", "b3e2c50a4a5e242b00d34cbc447eb1a715a815cd015d7757e670c51e54aa0f15", "UMM 官方发布"),
    ];

    internal static async Task<KernelVerdict> VerifyAsync(LocalPackage package)
    {
        var sha256 = await Task.Run(() => ModService.ComputeSha256(package.Path));
        var local = Judge(package.Version, sha256, BuiltIn, true);
        if (local.Trust == KernelTrust.Official) return local;

        var results = await Task.WhenAll(ReadSiteAsync(), ReadGitHubAsync());
        return Judge(package.Version, sha256, BuiltIn.Concat(results.SelectMany(r => r ?? [])), results.Any(r => r != null));
    }

    /// <summary>
    /// 来源之间可能不一致（资源站还没收录新版、传错文件，或作者重新上传），以作者发布的文件为准：
    /// 作者的哈希对得上就通过，不管资源站怎么写；只有资源站对得上时，作者没有发布过同版本才通过。
    /// </summary>
    internal static KernelVerdict Judge(string? version, string sha256, IEnumerable<KernelHash> hashes, bool online)
    {
        var known = hashes.ToList();
        bool SameVersion(KernelHash h) => h.Version != null && KernelService.CompareVersions(h.Version, version) == 0;
        var match = known.Where(h => h.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(h => h.FromAuthor).FirstOrDefault();
        if (match != null)
            return new(match.FromAuthor || !known.Any(h => h.FromAuthor && SameVersion(h))
                ? KernelTrust.Official : KernelTrust.Conflict, sha256, match, online);
        return known.Any(SameVersion)
            ? new(KernelTrust.Mismatch, sha256, Online: online)
            : new(KernelTrust.Unknown, sha256, Online: online);
    }

    /// <summary>返回 null 表示来源不可用，空列表表示来源没有记录。</summary>
    private static async Task<IReadOnlyList<KernelHash>?> ReadSiteAsync()
    {
        try
        {
            var client = AppServices.CreateApiClient();
            if (client is null || !AppServices.IsAdofaiToolsHost(client.ApiRoot)) return null;
            using var timeout = new CancellationTokenSource(Timeout);
            var detail = await client.GetToolDetailAsync(KernelBootstrapper.SiteKernelSlug, timeout.Token);
            if (!string.Equals(detail.Slug, KernelBootstrapper.SiteKernelSlug, StringComparison.OrdinalIgnoreCase)) return null;
            return detail.Versions
                .SelectMany(v => (v.File is null ? v.Files : v.Files.Append(v.File))
                    .Where(f => !string.IsNullOrWhiteSpace(f.Sha256))
                    .Select(f => new KernelHash(v.VersionId, f.Sha256!.Trim(), "ADOFAI Tools", FromAuthor: false)))
                .ToList();
        }
        catch (Exception ex)
        {
            AppPaths.AppendDebugLog($"[kernel] 无法从资源站核对 UMM：{ex.Message}");
            return null;
        }
    }

    private static async Task<IReadOnlyList<KernelHash>?> ReadGitHubAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(Timeout);
            return ParseReleases(await Http.GetStringAsync(ReleasesApi, timeout.Token));
        }
        catch (Exception ex)
        {
            AppPaths.AppendDebugLog($"[kernel] 无法从 GitHub 核对 UMM：{ex.Message}");
            return null;
        }
    }

    internal static IReadOnlyList<KernelHash> ParseReleases(string json)
    {
        const string prefix = "sha256:";
        var result = new List<KernelHash>();
        using var document = JsonDocument.Parse(json);
        foreach (var release in document.RootElement.EnumerateArray())
        {
            var tag = release.GetProperty("tag_name").GetString()?.TrimStart('v', 'V');
            // 「latest」这类滚动标签没有版本号，只用来匹配哈希
            var version = System.Version.TryParse(tag, out _) ? tag : null;
            foreach (var asset in release.GetProperty("assets").EnumerateArray())
            {
                if (!asset.TryGetProperty("digest", out var digest) || digest.GetString() is not { } value ||
                    !value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    asset.GetProperty("uploader").GetProperty("login").GetString() != Author) continue;
                result.Add(new(version, value[prefix.Length..], "UMM 官方 GitHub"));
            }
        }
        return result;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = Timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Aurora/{AppUpdateService.CurrentVersion}");
        return client;
    }
}
