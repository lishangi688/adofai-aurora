using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AdofaiModManager.Services.Sources;

/// <summary>
/// TUF（The Universal Forums，api.tuforums.com）适配器。
///
/// 特点：官方 REST v2 + Swagger 文档，读接口免 key，ADOFAI mod 160 个左右（内容大头）。
/// 注意：详情是 <c>{ "mod": { ... } }</c> 包了一层；版本里直接带 downloadUrl。
/// </summary>
public sealed class TufSource : IRemoteSource
{
    private const string BaseUrl = "https://api.tuforums.com";

    private readonly HttpClient _http;

    public TufSource(HttpClient? http = null) => _http = http ?? SourceHttp.CreateClient();

    public string Id => "tuf";

    public string DisplayName => "TUF";

    public bool RequiresKey => false;

    /// <summary>TUF 目前没有可用的 mod 详情页地址。</summary>
    public string? ModPageUrl(string slug) => null;

    /// <summary>TUF 站点（署名 + 回链用；TUF 站长要求必须标注来源并附链接）。</summary>
    public string? SiteUrl => "https://tuforums.com/mods";

    /// <summary>TUF 的标签（用来填界面上的「类型」筛选）。</summary>
    public IReadOnlyList<string> Categories { get; } =
        ["Gameplay", "Quality Of Life", "Editor", "Jokes", "Overlay", "Dependency"];

    public async Task<RemoteModPage> GetModsAsync(RemoteModQuery query, CancellationToken ct = default)
    {
        // 实测：TUF 的列表接口只认 q（搜索）和 limit/offset；
        // sort / sortBy / orderBy / tag / tags / category 这些参数一律被忽略。
        // 所以一次把全部拉下来（当前 160 个左右），在本地排序 + 按标签筛选，
        // 然后整页返回 —— 界面会显示「已全部加载」，也不会反复请求。
        var all = await GetAllAsync(query.Search, ct);

        var filtered = string.IsNullOrWhiteSpace(query.Category)
            ? all
            : all.Where(m => m.Categories.Any(c => c.Equals(query.Category, StringComparison.OrdinalIgnoreCase)))
                 .ToList();

        var sorted = query.Sort switch
        {
            RemoteSort.Downloads => filtered.OrderByDescending(m => m.Downloads),
            RemoteSort.Favorites => filtered.OrderByDescending(m => m.Likes),
            RemoteSort.Name => filtered.OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => filtered.OrderByDescending(m => m.UpdatedAt ?? DateTime.MinValue),
        };

        var list = sorted.ToList();

        // 像 adofaitools 那样分页滚动：这里只返回请求的那一页。
        // 全量数据已经过 HTTP 缓存（SourceCache），所以翻页不会再打网络。
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 200);
        var slice = list.Skip((page - 1) * size).Take(size).ToList();

        return new RemoteModPage(slice, list.Count, page, size);
    }

    private async Task<List<RemoteMod>> GetAllAsync(string? search, CancellationToken ct)
    {
        const int pageSize = 100;
        const int cap = 500;

        // 先拉第一页（顺便拿到 total）
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var firstDoc = await SourceHttp.GetJsonCachedAsync(_http, BuildListUrl(0, pageSize, search), SourceHttp.ListTtl, ct);
        var result = ParsePage(firstDoc.RootElement, out var total);
        AppPaths.AppendDebugLog($"[tuf] 列表第 1 页 {sw.ElapsedMilliseconds}ms（{result.Count}/{total}）");

        if (total <= result.Count)
        {
            return result;
        }

        // 剩下的页并行拉（当前 TUF 只有 160 个，也就是 2 个请求）
        var offsets = new List<int>();
        for (var offset = pageSize; offset < Math.Min(total, cap); offset += pageSize)
        {
            offsets.Add(offset);
        }

        if (offsets.Count == 0)
        {
            return result;
        }

        var docs = await Task.WhenAll(offsets.Select(offset =>
            SourceHttp.GetJsonCachedAsync(_http, BuildListUrl(offset, pageSize, search), SourceHttp.ListTtl, ct)));

        AppPaths.AppendDebugLog($"[tuf] 列表其余 {offsets.Count} 页 {sw.ElapsedMilliseconds}ms");

        try
        {
            foreach (var doc in docs)
            {
                result.AddRange(ParsePage(doc.RootElement, out _));
            }
        }
        finally
        {
            foreach (var doc in docs)
            {
                doc.Dispose();
            }
        }

        return result;
    }

    /// <summary>注意：搜索参数名是 q，不是 search（实测 search= 会被忽略）。</summary>
    private static string BuildListUrl(int offset, int limit, string? search)
    {
        var url = $"{BaseUrl}/v2/mods?limit={limit}&offset={offset}";
        if (!string.IsNullOrWhiteSpace(search))
        {
            url += "&q=" + Uri.EscapeDataString(search.Trim());
        }

        return url;
    }

    private List<RemoteMod> ParsePage(JsonElement root, out int total)
    {
        total = root.TryGetProperty("total", out var totalElement) && totalElement.TryGetInt32(out var totalValue)
            ? totalValue
            : 0;

        var items = new List<RemoteMod>();
        if (root.TryGetProperty("mods", out var mods) && mods.ValueKind == JsonValueKind.Array)
        {
            foreach (var mod in mods.EnumerateArray())
            {
                items.Add(MapMod(mod, Id));
            }
        }

        return items;
    }

    public async Task<RemoteModDetail?> GetModDetailAsync(string slug, CancellationToken ct = default)
    {
        using var doc = await SourceHttp.GetJsonCachedAsync(
            _http, $"{BaseUrl}/v2/mods/{Uri.EscapeDataString(slug)}", SourceHttp.DetailTtl, ct);

        if (!doc.RootElement.TryGetProperty("mod", out var mod) || mod.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var versions = new List<RemoteVersion>();
        if (mod.TryGetProperty("versions", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var version in list.EnumerateArray())
            {
                versions.Add(MapVersion(version));
            }
        }

        var mapped = MapMod(mod, Id);
        if (mod.TryGetProperty("latestVersion", out var latest) && latest.ValueKind == JsonValueKind.Object)
        {
            var info = MapVersion(latest);
            if (versions.Count == 0) versions.Add(info);
            else if (VersionScheme.FindUnique(versions, info.VersionId, v => v.VersionId) is { } same)
            {
                // 有些条目仅在 latestVersion 中列出平台链接。
                versions[versions.IndexOf(same)] = same with
                {
                    Platforms = same.Platforms.Union(info.Platforms, StringComparer.OrdinalIgnoreCase).ToArray(),
                    DirectUrl = IsDownloadUrl(same.DirectUrl) ? same.DirectUrl : info.DirectUrl,
                };
            }
        }

        var current = VersionScheme.FindUnique(versions, mapped.LatestVersion, v => v.VersionId);
        for (var i = 0; i < versions.Count; ++i)
        {
            var v = versions[i];
            var available = IsDownloadUrl(v.DirectUrl) || v.Platforms.Contains("windows", StringComparer.OrdinalIgnoreCase)
                || v == current && v.Platforms.Count == 0;
            versions[i] = v with { HasInstallFile = available };
        }
        var latestAvailable = VersionScheme.FindUnique(versions, mapped.LatestVersion, v => v.VersionId)?.HasInstallFile == true;
        return new RemoteModDetail(mapped with { HasInstallFile = latestAvailable }, Json.Text(mod, "description"), versions);
    }

    public async Task<RemoteDownload?> ResolveDownloadAsync(
        string slug,
        RemoteVersion version,
        string platform,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var isLatest = false;
        string? platformUrl = null;
        // 细节：platformDownloadUrls 里可能有按平台分的链接，优先用它
        try
        {
            using var doc = await SourceHttp.GetJsonCachedAsync(
                _http, $"{BaseUrl}/v2/mods/{Uri.EscapeDataString(slug)}", SourceHttp.DetailTtl, ct);
            if (doc.RootElement.TryGetProperty("mod", out var mod) && mod.ValueKind == JsonValueKind.Object)
            {
                var versions = mod.TryGetProperty("versions", out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Object)
                        .Select(v => new { Item = v, Label = Json.Text(v, "version") }).ToArray() : [];
                var selected = VersionScheme.FindUnique(versions, version.VersionId, v => v.Label);
                if (versions.Length > 0 && selected == null) return null;
                isLatest = versions.Length == 0 ? VersionScheme.Identical(LatestVersionOf(mod), version.VersionId)
                    : selected == VersionScheme.FindUnique(versions, LatestVersionOf(mod), v => v.Label);
                if (selected != null) platformUrl = PlatformUrl(selected.Item, platform);
                if (platformUrl == null && mod.TryGetProperty("latestVersion", out var latest) && latest.ValueKind == JsonValueKind.Object)
                {
                    var label = Json.Text(latest, "version");
                    if (selected == null ? VersionScheme.Identical(label, version.VersionId) :
                        selected == VersionScheme.FindUnique(versions, label, v => v.Label))
                        platformUrl = PlatformUrl(latest, platform);
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            AppPaths.AppendDebugLog($"[tuf] 无法读取平台下载地址：{ex.Message}");
        }

        var url = string.IsNullOrWhiteSpace(platformUrl) ? version.DirectUrl : platformUrl;
        if (IsDownloadUrl(url))
        {
            // 有的作者填写的是发布页（例如 TUFHelper），必须解析该标签的附件，不能改用 latest。
            if (GitHubReleaseAssets.TagPage(url!) is { } page)
            {
                using var release = await SourceHttp.GetJsonCachedAsync(_http, page.ApiUrl, SourceHttp.DetailTtl, ct);
                if (Json.Text(release.RootElement, "tag_name") != page.Tag ||
                    GitHubReleaseAssets.SelectZip(release.RootElement, slug, platform) is not { } file)
                    throw new InvalidDataException($"发布页没有唯一匹配当前平台的 UMM 压缩包，请手动选择：{url}");
                return RemoteDownload.Unverified(file.Url, file.Name);
            }
            return RemoteDownload.Unverified(url!, $"{slug}-{version.VersionId}.zip");
        }

        // 通用下载端点只有平台参数，旧版缺少直链时不能用最新版替代。
        if (!isLatest || version.Platforms.Count > 0) return null;
        return RemoteDownload.Unverified(
            $"{BaseUrl}/v2/mods/{Uri.EscapeDataString(slug)}/download?platform={Uri.EscapeDataString(platform)}",
            $"{slug}-{version.VersionId}.zip");
    }

    private static string? PlatformUrl(JsonElement item, string platform)
    {
        if (!item.TryGetProperty("platformDownloadUrls", out var platforms) || platforms.ValueKind != JsonValueKind.Object) return null;
        foreach (var entry in platforms.EnumerateObject())
            if (entry.Name.Equals(platform, StringComparison.OrdinalIgnoreCase) && entry.Value.ValueKind == JsonValueKind.String
                && IsDownloadUrl(entry.Value.GetString())) return entry.Value.GetString();
        return null;
    }

    private static bool IsDownloadUrl(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http";

    private static string LatestVersionOf(JsonElement mod)
    {
        var version = Json.Text(mod, "version");
        return version.Length == 0 && mod.TryGetProperty("latestVersion", out var latest) && latest.ValueKind == JsonValueKind.Object
            ? Json.Text(latest, "version") : version;
    }

    private static RemoteMod MapMod(JsonElement mod, string sourceId)
    {
        var name = Json.Text(mod, "name");
        var description = Json.Text(mod, "description");

        return new RemoteMod(
            SourceId: sourceId,
            Id: Json.Text(mod, "id"),
            Slug: Json.Text(mod, "slug"),
            Name: name,
            Authors: Json.Text(mod, "creatorUsername"),
            Summary: Json.FirstLine(description),
            IconUrl: Json.Text(mod, "imageUrl"),
            Categories: Json.Strings(mod, "tags", "name"),
            LatestVersion: LatestVersionOf(mod),
            GameVersion: null,
            Downloads: Json.Long(mod, "downloadCount"),
            Likes: Json.Long(mod, "likes"),
            HomepageUrl: Json.Text(mod, "projectUrl"),
            UpdatedAt: Json.DateTime(mod, "sourceUploadedAt"),
            Loader: ModLoaderHeuristics.Guess(name, null, description));
    }

    private static RemoteVersion MapVersion(JsonElement version)
    {
        var platforms = new List<string>();
        if (version.TryGetProperty("platformDownloadUrls", out var list) && list.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in list.EnumerateObject())
            {
                if (item.Value.ValueKind == JsonValueKind.String && IsDownloadUrl(item.Value.GetString()))
                {
                    platforms.Add(item.Name);
                }
            }
        }

        return new RemoteVersion(
            VersionId: Json.Text(version, "version"),
            Changelog: Json.Text(version, "notes"),
            GameVersion: null,
            IsBeta: false,
            Platforms: platforms,
            DirectUrl: Json.Text(version, "downloadUrl"),
            PublishedAt: Json.DateTime(version, "releasedAt"));
    }
}
