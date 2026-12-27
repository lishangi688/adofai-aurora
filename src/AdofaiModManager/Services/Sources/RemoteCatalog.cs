using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AdofaiModManager.Models;

namespace AdofaiModManager.Services.Sources;

/// <summary>下拉框里的一个来源选项（Source 为 null 表示走原有资源站通道）。</summary>
public sealed record SourceChoice(string Title, IRemoteSource? Source)
{
    public string Id => Source?.Id ?? RemoteSources.SiteId;
    public override string ToString() => Title;
}

/// <summary>可用的 mod 来源清单。</summary>
public static class RemoteSources
{
    /// <summary>默认资源站（走原有代码通道，Source 为 null）在设置里用的标识。</summary>
    public const string SiteId = "site";
    public const string RepositoryId = "repository";

    internal static string InstallKey(IRemoteSource source, string slug) => source is AdofaiToolsSource custom
        ? $"{source.Id}:{custom.SiteIdentity}:{slug}" : $"{source.Id}:{slug}";

    internal static string FavoriteKey(IRemoteSource source, string slug, string? type) =>
        source is ModriftSource && !string.IsNullOrWhiteSpace(type) && !type.Equals("mod", StringComparison.OrdinalIgnoreCase)
            ? $"{source.Id}:{type}:{slug}" : InstallKey(source, slug);

    internal static int PreferredIndex(IReadOnlyList<SourceChoice> choices, string? preference)
    {
        for (var i = 0; i < choices.Count; i++)
            if (choices[i].Id == preference) return i;
        return choices.Count == 0 ? -1 : 0;
    }

    // 单例：以前每次读 Choices / All 都 new 一套源，而每个源又会各自 new 一个 HttpClient，
    // 反复切来源、检查更新时就是一堆新的连接池和 TLS 握手。
    private static readonly ModriftSource Modrift = new();
    private static readonly TufSource Tuf = new();
    private static readonly ModlistSource Modlist = new();

    /// <summary>默认站点（ADOFAI Tools 那条通道）是不是启用着。</summary>
    public static bool IsSiteEnabled() => IsEnabled(SiteId);

    /// <summary>某个来源是否启用（id 见各来源的 Id，默认站点用 "site"）。</summary>
    public static bool IsEnabled(string id) =>
        !AppServices.Settings.Settings.DisabledSources
            .Any(s => string.Equals(s, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>开关某个来源。调用方负责保证"至少留一个"。</summary>
    public static void SetEnabled(string id, bool enabled)
    {
        var list = AppServices.Settings.Settings.DisabledSources;

        if (enabled)
        {
            list.RemoveAll(s => string.Equals(s, id, StringComparison.OrdinalIgnoreCase));
        }
        else if (!list.Any(s => string.Equals(s, id, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(id);
        }

        AppServices.Settings.Save();
    }

    /// <summary>
    /// 界面下拉框用：第一项是默认站点（走原有代码路径，Source 为 null），
    /// 之后是「自定义站点」（配置了才出现）和内置的第三方来源。
    /// 每次都重新构建，这样在设置里改完能立刻生效。
    /// </summary>
    public static IReadOnlyList<SourceChoice> Choices
    {
        get
        {
            var list = new List<SourceChoice>();

            if (IsSiteEnabled())
            {
                list.Add(new SourceChoice(AppServices.SiteDisplayName, null));
            }

            if (IsEnabled(Modrift.Id))
            {
                list.Add(new SourceChoice(Modrift.DisplayName, Modrift));
            }

            if (AdofaiToolsSource.CreateCustomSite() is { } custom && IsEnabled(custom.Id))
            {
                list.Add(new SourceChoice(custom.DisplayName, custom));
            }

            if (IsEnabled(Tuf.Id))
            {
                list.Add(new SourceChoice(Tuf.DisplayName, Tuf));
            }

            if (IsEnabled(Modlist.Id))
            {
                list.Add(new SourceChoice(Modlist.DisplayName, Modlist));
            }

            return list;
        }
    }

    /// <summary>
    /// 程序化使用的来源清单（更新检查等用；不含"默认站点原有通道"，只含启用的）。
    /// 自定义站点没配置就不会出现在这里。
    /// </summary>
    public static IReadOnlyList<IRemoteSource> All =>
        BuildAll()
            .Where(s => IsEnabled(s.Id))
            .ToList();

    /// <summary>按 ID 找收藏或更新的原来源。更新流程另外检查来源开关和站点身份。</summary>
    public static IRemoteSource? ById(string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : BuildAll().FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    private static List<IRemoteSource> BuildAll()
    {
        var list = new List<IRemoteSource> { Modrift };

        if (AdofaiToolsSource.CreateCustomSite() is { } custom)
        {
            list.Add(custom);
        }

        list.Add(Tuf);
        list.Add(Modlist);

        return list;
    }
}

/// <summary>
/// 把归一化模型映射成「在线 Mod」页现有的界面模型，
/// 这样新来源可以直接复用页面已有的列表 / 详情 / 版本模板（资源站那条路径不用动）。
/// </summary>
public static class RemoteCatalog
{
    internal static Task<RemoteModDetail?> GetResourceAsync(this IRemoteSource source, string slug,
        string? type, CancellationToken ct = default) => source is ModriftSource modrift
        ? modrift.GetDetailByTypeAsync(slug, type, ct) : source.GetModDetailAsync(slug, ct);

    public static ModListItem ToListItem(RemoteMod mod) => new()
    {
        Id = mod.Id,
        ResourceType = mod.ResourceType,
        Slug = mod.Slug,
        DisplayName = mod.Name,
        Summary = mod.Summary,
        Authors = ToAuthors(mod.Authors),
        IconUrl = mod.IconUrl,
        DownloadCount = Clamp(mod.Downloads),
        FavoriteCount = Clamp(mod.Likes),
        UpdatedAt = mod.UpdatedAt,
        IsUploadDate = mod.SourceId == "tuf",
        History = mod.History,
        HasInstallFile = mod.HasInstallFile,
        LatestVersion = new ModLatestVersion { VersionId = mod.LatestVersion },
    };

    public static ModDetail ToDetail(RemoteModDetail detail, string? listedVersion = null) => new()
    {
        Id = detail.Mod.Id,
        ResourceType = detail.Mod.ResourceType,
        Slug = detail.Mod.Slug,
        DisplayName = detail.Mod.Name,
        Summary = detail.Mod.Summary,
        Authors = ToAuthors(detail.Mod.Authors),
        IconUrl = detail.Mod.IconUrl,
        DownloadCount = Clamp(detail.Mod.Downloads),
        Description = detail.Description,
        SourceUrl = detail.Mod.HomepageUrl,
        HomepageUrl = detail.Mod.HomepageUrl,
        AllowDefaultVersion = detail.AllowDefaultVersion,
        LatestVersion = new ModLatestVersion { VersionId = !detail.AllowDefaultVersion ? null :
            string.IsNullOrWhiteSpace(listedVersion) ? detail.Mod.LatestVersion : listedVersion },
        Versions = detail.Versions.Select(v => new ModVersion
        {
            Id = v.VersionId,
            VersionId = v.VersionId,
            Changelog = BuildChangelog(v),
            PublishedAt = v.PublishedAt,
            CreatedAt = v.CreatedAt,
            RemoteHasInstallFile = v.HasInstallFile,
            // 远端源的下载地址要现场解析（而且要先校验），所以这里不填 Files，
            // 页面也不会去用 detail.PreferredFile —— 安装走 RemoteInstaller。
        }).ToList(),
    };

    /// <summary>「已安装 / 可更新」角标：远端源没有资源站那种 Id 映射，退化成按名字比对。</summary>
    public static string? LocalStateOf(RemoteMod mod, IReadOnlyDictionary<string, string> installedByKey)
    {
        foreach (var key in Keys(mod))
        {
            if (installedByKey.TryGetValue(key, out var localVersion) && !string.IsNullOrWhiteSpace(localVersion))
            {
                return VersionScheme.Badge(localVersion, mod.LatestVersion, mod.History, mod.HasInstallFile);
            }
        }

        return null;
    }

    /// <summary>用于"这个名字是不是已经装了"的若干写法。</summary>
    public static IEnumerable<string> Keys(RemoteMod mod)
    {
        yield return mod.Name;

        var normalized = UpdateCenter.NormalizeName(mod.Name);
        if (normalized.Length > 0)
        {
            yield return normalized;
        }
    }

    private static string BuildChangelog(RemoteVersion version)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(version.GameVersion))
        {
            parts.Add($"游戏版本 {version.GameVersion}");
        }

        if (version.IsBeta)
        {
            parts.Add("测试版");
        }

        if (!string.IsNullOrWhiteSpace(version.Changelog))
        {
            parts.Add(version.Changelog.Trim());
        }

        return string.Join("　·　", parts);
    }

    private static List<ModAuthor> ToAuthors(string? authors) =>
        string.IsNullOrWhiteSpace(authors)
            ? []
            : authors.Split('、', ',', ';')
                .Select(a => a.Trim())
                .Where(a => a.Length > 0)
                .Select(a => new ModAuthor { Name = a })
                .ToList();

    private static int Clamp(long value) => value > int.MaxValue ? int.MaxValue : (int)Math.Max(0, value);
}

/// <summary>
/// 从第三方源安装一个 mod：解析下载地址 → 校验是不是真的压缩包 → 交给 ModService 下载并安装。
/// </summary>
public sealed class RemoteInstaller(IRemoteSource source, ModService modService)
{
    /// <param name="expectedId">更新已安装 mod 时传入它的 Id：第三方源是按名字匹配的，包里的 Id 对不上就拒绝</param>
    public async Task<InstallResult> InstallAsync(
        RemoteMod mod,
        RemoteVersion version,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default,
        string? expectedId = null)
    {
        ct.ThrowIfCancellationRequested();
        if (mod.Loader == ModLoader.MelonLoader)
        {
            return new(false, "这个 mod 需要 MelonLoader 加载器，Aurora 目前只支持 UMM，无法自动安装。可到该 mod 的发布页（简介里有链接）手动下载。");
        }
        if (!version.HasInstallFile || !mod.ResourceType.Equals("mod", StringComparison.OrdinalIgnoreCase))
            return InstallResult.DownloadFailed("所选版本没有对应的 UMM 安装包。");

        RemoteDownload? download;
        progress?.Report(new("正在获取下载地址…"));
        try
        {
            download = await source.ResolveDownloadAsync(mod.Slug, version, "windows", ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            return InstallResult.DownloadFailed($"解析下载地址失败：{ex.Message}");
        }

        if (download is null || !ExternalLinks.IsHttpUrl(download.Url))
        {
            return InstallResult.DownloadFailed($"{source.DisplayName} 没有给出可下载的地址。");
        }

        // 只请求一次原站下载端点，跟随重定向后、读取响应体前校验，避免额外探测计数。
        var cacheName = source is AdofaiToolsSource custom
            ? SiteInstaller.CacheKey(custom.CacheId, $"{mod.Slug}-{version.VersionId}")
            : $"{source.Id}-{mod.Slug}-{version.VersionId}";
        var result = await modService.InstallFromUrlAsync(download.Url, progress, ct, cacheName, expectedId, download.Sha256,
            validateResponse: response => Validate(response, download.FileName, source.DisplayName));
        if (result.Success && result.ModId is { } id && !string.IsNullOrWhiteSpace(mod.Slug))
            AppServices.InstallMap.Set(RemoteSources.InstallKey(source, mod.Slug), id);
        return result;
    }

    internal static string? Validate(System.Net.Http.HttpResponseMessage response, string fallback, string sourceName)
    {
        var url = response.RequestMessage?.RequestUri?.AbsoluteUri ?? "";
        var name = SourceHttp.ExtractFileNameFromUrl(url);
        var headers = response.Content.Headers;
        var attachment = (headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName)?.Trim('"') ?? "";
        if (!SourceHttp.LooksLikeArchive(headers.ContentType?.MediaType, attachment.Length > 0 ? attachment : name))
            return $"{sourceName} 给出的不是压缩包（可能是项目主页），无法自动安装。";
        var needsFallback = attachment.Length == 0 && !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        if (ModLoaderHeuristics.LooksLikeMelonLoader(name) || ModLoaderHeuristics.LooksLikeMelonLoader(attachment) ||
            (needsFallback && ModLoaderHeuristics.LooksLikeMelonLoader(fallback)) || url.Contains("melonloader", StringComparison.OrdinalIgnoreCase))
            return "这个版本需要 MelonLoader，Aurora 目前只支持 UMM。请到发布页确认加载器和版本。";
        return null;
    }
}
