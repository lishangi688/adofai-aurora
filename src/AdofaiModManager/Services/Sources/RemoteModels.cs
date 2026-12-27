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

/// <summary>mod 需要哪种加载器（ADOFAI 现在不止 UMM 一种了）。</summary>
public enum ModLoader
{
    /// <summary>认不出来 —— 不猜，装包时再按内容确认。</summary>
    Unknown,

    Umm,

    MelonLoader,
}

/// <summary>排序方式（与具体站点无关，由各适配器翻译成自己的参数）。</summary>
public enum RemoteSort
{
    Updated,
    Downloads,
    Favorites,
    Name,
}

/// <summary>归一化后的版本（各站字段名不同，统一成这个）。</summary>
public sealed record RemoteVersion(
    string VersionId,
    string? Changelog,
    string? GameVersion,
    bool IsBeta,
    IReadOnlyList<string> Platforms,
    /// <summary>源直接给了链接时用它（TUF）；为 null 表示要再调接口拿（modlist）。</summary>
    string? DirectUrl,
    DateTime? PublishedAt = null,
    DateTime? CreatedAt = null,
    bool HasInstallFile = true);

/// <summary>保留来源返回的顺序和时间，不在列表缓存中复制更新日志和下载链接。</summary>
public sealed record VersionStamp(string Version, DateTime? Date);

/// <summary>归一化后的 mod（列表用）。</summary>
public sealed record RemoteMod(
    string SourceId,
    string Id,
    string Slug,
    string Name,
    string? Authors,
    string? Summary,
    string? IconUrl,
    IReadOnlyList<string> Categories,
    string? LatestVersion,
    string? GameVersion,
    long Downloads,
    long Likes,
    string? HomepageUrl,
    DateTime? UpdatedAt,
    ModLoader Loader,
    /// <summary>
    /// 站点上的资源类型。modrift 用这个区分 mod / resourcepack / shader / plugin / library / tool / other；
    /// 其它来源都只有 mod，保持默认值即可。
    /// </summary>
    string ResourceType = "mod",
    IReadOnlyList<VersionStamp>? History = null,
    bool HasInstallFile = true);

public sealed record RemoteModPage(IReadOnlyList<RemoteMod> Items, int Total, int Page, int PageSize);

public sealed record RemoteModDetail(
    RemoteMod Mod, string? Description, IReadOnlyList<RemoteVersion> Versions, bool AllowDefaultVersion = true)
{
    public RemoteVersion? FindVersion(string? versionId = null)
    {
        if (string.IsNullOrWhiteSpace(versionId))
        {
            if (!AllowDefaultVersion) return null;
            versionId = Mod.LatestVersion;
            if (string.IsNullOrWhiteSpace(versionId)) return Versions.FirstOrDefault();
        }

        return VersionScheme.FindUnique(Versions, versionId, v => v.VersionId);
    }
}

/// <summary>已解析出的下载文件。安装时直接校验下载响应，独立来源测试可用 ProbeAsync 探测。</summary>
public sealed record RemoteDownload(string Url, string FileName, long Size, string? ContentType, bool IsArchive, string? Sha256 = null)
{
    /// <summary>没有校验信息时就当"未知/可疑"，让调用方自己去判断。</summary>
    public static RemoteDownload Unverified(string url, string fileName) => new(url, fileName, 0, null, false);
}

public sealed record RemoteModQuery(
    int Page = 1,
    int PageSize = 30,
    string? Search = null,
    string? Category = null,
    RemoteSort Sort = RemoteSort.Updated);

/// <summary>
/// 统一的「远端 mod 源」。各站接口形状/鉴权/下载方式都不同，
/// 由各自的适配器归一化成上面的模型，上层（UI / 更新检查 / 安装）只认这个接口。
/// </summary>
public interface IRemoteSource
{
    /// <summary>短标识（tuf / modlist / adofaitools / github）。</summary>
    string Id { get; }

    string DisplayName { get; }

    /// <summary>是否需要 API key（免 key 的源开箱可用）。</summary>
    bool RequiresKey { get; }

    /// <summary>这个源自己能提供的分类 / 标签（用来填界面上的"类型"筛选；没有就返回空）。</summary>
    IReadOnlyList<string> Categories { get; }

    /// <summary>这个 mod 在源站上的页面地址（用于署名/回链；没有就返回 null）。</summary>
    string? ModPageUrl(string slug);

    /// <summary>
    /// 站点主页（用于界面上标注"数据来自谁"并回链）。
    /// TUF 的站长明确要求：使用 TUF 的数据必须 properly credited and linked。
    /// </summary>
    string? SiteUrl => null;

    Task<RemoteModPage> GetModsAsync(RemoteModQuery query, CancellationToken ct = default);

    Task<RemoteModDetail?> GetModDetailAsync(string slug, CancellationToken ct = default);

    /// <summary>解析出「可以下载的地址」（可能是源自己的 download 端点，会 302 到真实文件）。</summary>
    Task<RemoteDownload?> ResolveDownloadAsync(string slug, RemoteVersion version, string platform, CancellationToken ct = default);
}

/// <summary>从元数据里猜加载器（描述里常写 "requires MelonLoader"）。</summary>
public static class ModLoaderHeuristics
{
    public static ModLoader Guess(string? name, string? summary, string? description)
    {
        var text = $"{name} {summary} {description}";

        if (text.Contains("MelonLoader", StringComparison.OrdinalIgnoreCase))
        {
            return ModLoader.MelonLoader;
        }

        return ModLoader.Unknown;
    }

    /// <summary>
    /// 下载文件名里带 MelonLoader 标记（例如 Overlayer_ML_win.zip）。
    /// modlist 等站点没有"加载器"字段，只能从文件名认（"ML" 按单词匹配，避免误伤 html 之类）。
    /// </summary>
    public static bool LooksLikeMelonLoader(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var name = fileName.ToLowerInvariant();

        if (name.Contains("melonloader"))
        {
            return true;
        }

        foreach (var token in name.Split(['_', '-', '.', ' ', '(', ')'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (token is "ml" or "melon")
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>源适配器共用的 HTTP 与健全性检查。</summary>
public static class SourceHttp
{
    /// <summary>列表类接口的缓存时长（10 分钟）。</summary>
    public static readonly TimeSpan ListTtl = TimeSpan.FromMinutes(10);

    /// <summary>详情类接口的缓存时长（30 分钟）。</summary>
    public static readonly TimeSpan DetailTtl = TimeSpan.FromMinutes(30);

    /// <summary>
    /// 带缓存的 GET（JSON）。
    /// 目的：切来源 / 反复搜索时不再重复打第三方站，界面也不会卡一下。
    /// 缓存分两层：进程内（一定有）+ 应用磁盘缓存（由 AppServices 挂上来）。
    /// </summary>
    public static async Task<JsonDocument> GetJsonCachedAsync(
        HttpClient http,
        string url,
        TimeSpan ttl,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var generation = SourceCache.Generation;
        if (SourceCache.TryGet(url, ttl, out var cached) && !string.IsNullOrWhiteSpace(cached))
        {
            try
            {
                return JsonDocument.Parse(cached);
            }
            catch (JsonException ex)
            {
                // 旧版本可能已把站点错误页写入缓存，直接重试网络请求，无须用户手动清缓存。
                AppPaths.AppendDebugLog($"[http] 缓存内容无效，重新获取：{ex.Message}");
            }
        }

        try
        {
            using var response = await http.GetAsync(url, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;

                // 界面只给看得懂的说明（技术细节由调用方按需记录）
                throw new HttpRequestException(code switch
                {
                    >= 500 => $"站点服务器暂时出问题了（{code}），请稍后再试。",
                    401 or 403 => $"站点拒绝了请求（{code}，可能是 API key 无效或未填写）。",
                    404 => "站点上没有找到这个资源（404）。",
                    _ => $"站点返回了错误（{code}）。",
                });
            }

            // 部分站点出错时仍返回 200 和 HTML。先解析，避免覆盖上次可用的离线数据。
            var parsed = JsonDocument.Parse(body);
            try
            {
                ct.ThrowIfCancellationRequested();
                SourceCache.Set(url, body, ttl, generation);
                return parsed;
            }
            catch
            {
                parsed.Dispose();
                throw;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 调用方主动取消（例如用户切换了来源）：原样抛出，不要退化成"用过期缓存"
            throw;
        }
        catch (Exception ex)
        {
            // 记一笔（第三方站慢/超时很常见，排查时要能看出是超时还是掉线）
            AppPaths.AppendDebugLog($"[http] 请求失败（{ex.GetType().Name}）：{url} — {ex.Message}");

            // 网络失败时用过期缓存兜底（总比什么都没有强）
            if (SourceCache.TryGetStale(url, out var stale) && !string.IsNullOrWhiteSpace(stale) && stale != cached)
            {
                return JsonDocument.Parse(stale);
            }

            if (ex is TaskCanceledException && !ct.IsCancellationRequested)
                throw new TimeoutException("获取站点信息超时。", ex);
            throw;
        }
    }

    /// <summary>
    /// 从下载 URL 里取文件名。
    /// ① GitHub/CDN 的签名链接常把文件名放在查询串里（rscd / response-content-disposition 的 filename=），
    ///    而路径最后一段可能是 GUID；
    /// ② 普通直链就看路径最后一段。
    /// </summary>
    internal static string ExtractFileNameFromUrl(string url)
    {
        try
        {
            var uri = new Uri(url);

            var query = uri.Query;
            if (!string.IsNullOrEmpty(query))
            {
                var decoded = Uri.UnescapeDataString(query);
                var match = System.Text.RegularExpressions.Regex.Match(
                    decoded,
                    @"filename\s*=\s*""?([^""&]+)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                if (match.Success)
                {
                    var fromQuery = Path.GetFileName(match.Groups[1].Value.Trim());
                    if (fromQuery.Contains('.'))
                    {
                        return fromQuery;
                    }
                }
            }

            return Path.GetFileName(uri.AbsolutePath);
        }
        catch
        {
            return string.Empty;
        }
    }

    public static HttpClient CreateClient() => CreateClient(followRedirects: true);

    public static HttpClient CreateClient(bool followRedirects)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = followRedirects,
            UseProxy = true,   // 跟随系统代理（和主程序一致）
        };

        // 第三方源（TUF / modlist / modrift …）在国内网络下可能很慢（实测 TUF 列表接口
        // 走代理要 50s+），所以给 30 秒：既不会像 60 秒那样"卡满一分钟"，
        // 又比 20 秒更容得下"慢但能通"的站点。失败时会退回上次的缓存，不会白屏。
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"Aurora/{AppUpdateService.CurrentVersion} (+https://github.com/lishangi688/adofai-aurora)");
        return client;
    }

    internal static bool LooksLikeArchive(string? contentType, string finalName)
    {
        // 部分来源的跳转落在发布页，即使地址以 .zip 结尾也不能安装网页。
        if (string.Equals(contentType, "text/html", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(contentType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase)) return false;

        return finalName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            (contentType != null && (contentType.Contains("zip", StringComparison.OrdinalIgnoreCase) ||
                contentType.Contains("octet-stream", StringComparison.OrdinalIgnoreCase) ||
                contentType.Contains("compressed", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// 校验一个下载地址：**手动跟随 302**（只有这样才能拿到真实的最终文件名 ——
    /// 用来判断"这个包是不是 MelonLoader 版"），并如实判断是不是压缩包。
    /// 返回 null 表示下不动；<c>IsArchive=false</c> 表示"下到的不是压缩包"（例如跳到了项目主页）。
    /// </summary>
    public static async Task<RemoteDownload?> ProbeAsync(string url, string fallbackName, CancellationToken ct = default)
    {
        try
        {
            using var client = CreateClient(followRedirects: false);

            var current = url;
            HttpResponseMessage? final = null;

            for (var hop = 0; hop < 4; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.Range = new RangeHeaderValue(0, 0);

                var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    current = (location.IsAbsoluteUri ? location : new Uri(new Uri(current), location)).ToString();
                    response.Dispose();
                    continue;
                }

                final = response;
                break;
            }

            if (final is null)
            {
                return null;
            }

            using (final)
            {
                if (!final.IsSuccessStatusCode)
                {
                    return null;
                }

                var finalName = ExtractFileNameFromUrl(current);
                var size = final.Content.Headers.ContentRange?.Length
                           ?? final.Content.Headers.ContentLength
                           ?? 0;
                var contentType = final.Content.Headers.ContentType?.MediaType;

                // 判断"是不是压缩包"只看证据：Content-Type + 最终 URL 的后缀。
                // 注意：不能用兜底文件名来判断，否则会把跳到网页的情况误判成压缩包。
                var isArchive = LooksLikeArchive(contentType, finalName);

                var displayName = finalName.Contains('.') ? finalName : fallbackName;
                return new RemoteDownload(current, displayName, size, contentType, isArchive);
            }
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// 源接口响应的缓存（按 URL 缓存原始 JSON）。
/// 两层：进程内字典（一定有）+ 可选的应用磁盘缓存（启动时由 AppServices 挂上，
/// 这样独立的小工具（冒烟测试）不依赖应用的路径/配置也能跑）。
/// </summary>
public static class SourceCache
{
    private static readonly Dictionary<string, (DateTime Expires, string Body)> Memory = new(StringComparer.Ordinal);
    private const int MaxEntries = 400;
    private const long MaxChars = 8 * 1024 * 1024;
    private static long _chars;
    private static int _generation;
    internal static int Generation => Volatile.Read(ref _generation);

    /// <summary>可选的磁盘缓存读（返回 null 表示没有）。</summary>
    public static Func<string, TimeSpan, string?>? DiskRead { get; set; }

    /// <summary>可选的磁盘缓存写。</summary>
    public static Action<string, string>? DiskWrite { get; set; }

    public static bool TryGet(string key, TimeSpan ttl, out string body)
    {
        var generation = Generation;
        lock (Memory)
        {
            if (Memory.TryGetValue(key, out var hit) && hit.Expires > DateTime.UtcNow)
            {
                body = hit.Body;
                return true;
            }
        }

        if (DiskRead?.Invoke(key, ttl) is { Length: > 0 } fromDisk)
        {
            lock (Memory)
            {
                if (_generation == generation)
                {
                    Remember(key, fromDisk, ttl);
                    body = fromDisk;
                    return true;
                }
            }
        }

        body = string.Empty;
        return false;
    }

    public static bool TryGetStale(string key, out string body)
    {
        lock (Memory)
        {
            if (Memory.TryGetValue(key, out var stale))
            {
                body = stale.Body;
                return true;
            }
        }

        body = string.Empty;
        return false;
    }

    public static void Set(string key, string body, TimeSpan ttl) => Set(key, body, ttl, Generation);

    internal static void Set(string key, string body, TimeSpan ttl, int generation)
    {
        lock (Memory)
        {
            if (_generation != generation) return;
            Remember(key, body, ttl);
            DiskWrite?.Invoke(key, body);
        }
    }

    /// <summary>清空进程内缓存（磁盘缓存由 ApiCache.Clear 负责）。</summary>
    public static void Clear(Action? clearDisk = null)
    {
        lock (Memory)
        {
            Interlocked.Increment(ref _generation);
            Memory.Clear();
            _chars = 0;
            clearDisk?.Invoke();
        }
    }

    // 调用方已持有 Memory 锁，代次检查与写入不可分开。
    private static void Remember(string key, string body, TimeSpan ttl)
    {
        // 新鲜与过期响应共用容量限制；优先淘汰已过期或最早到期的条目。
        if (Memory.Remove(key, out var previous)) _chars -= previous.Body.Length;
        if (body.Length > MaxChars) return;
        while (Memory.Count >= MaxEntries || _chars + body.Length > MaxChars)
        {
            var oldest = Memory.MinBy(pair => pair.Value.Expires);
            _chars -= oldest.Value.Body.Length;
            Memory.Remove(oldest.Key);
        }
        Memory[key] = (DateTime.UtcNow.Add(ttl), body);
        _chars += body.Length;
    }
}

/// <summary>容错的 JSON 取值（各站字段时有时无、类型不一）。</summary>
public static class Json
{
    public static string Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return string.Empty;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            _ => string.Empty,
        };
    }

    public static long Long(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : 0;

    public static bool Bool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>取时间字段（各站都是 ISO 字符串）。</summary>
    public static DateTime? DateTime(JsonElement element, string name)
    {
        var text = Text(element, name);
        return System.DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    public static List<string> Strings(JsonElement element, string arrayName, string fieldName)
    {
        var result = new List<string>();
        if (!element.TryGetProperty(arrayName, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in array.EnumerateArray())
        {
            var text = item.ValueKind == JsonValueKind.String
                ? item.GetString()
                : Text(item, fieldName);

            if (!string.IsNullOrWhiteSpace(text))
            {
                result.Add(text);
            }
        }

        return result;
    }

    /// <summary>取描述的第一行当摘要（TUF 只给一段 markdown）。</summary>
    public static string FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimStart('#', '-', '*', ' ', '>');
            if (line.Length > 0)
            {
                return line.Length > 160 ? line[..160] : line;
            }
        }

        return string.Empty;
    }
}
