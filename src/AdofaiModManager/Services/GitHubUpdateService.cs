using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using AdofaiModManager.Models;
using AdofaiModManager.Services.Sources;

namespace AdofaiModManager.Services;

/// <summary>
/// GitHub 更新通道：
///  1) 优先读 mod 自带的 Repository 字段（UMM 标准 Repository.json）；
///  2) 没有则用 GitHub Releases（取最新 Release 里的 Repository.json 或 zip）。
/// </summary>
public sealed class GitHubUpdateService
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly UpdateSourceStore _store;
    private readonly string _platform;

    public GitHubUpdateService(UpdateSourceStore store, string platform = "windows")
    {
        _store = store;
        _platform = platform;
    }

    // ---- 检查结果缓存 ----
    // 目的：GitHub 未授权接口只有 60 次/小时，启动检查和手动刷新短时间内重复请求会把它打爆。
    private static volatile ConcurrentDictionary<string, (DateTime Time, UpdateCheckResult Result)> _resultCache = new();

    private static readonly TimeSpan SuccessCacheTtl = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan FailureCacheTtl = TimeSpan.FromMinutes(2);

    // ---- 连通性探测 ----
    // GitHub 在国内经常连不上；先花一次很短的探测，连不上就直接跳过所有 GitHub 检查，
    // 避免"每个 mod 都等一次超时"（12 个 mod × 20 秒会非常难受）。
    private static readonly object ProbeLock = new();

    private static DateTime _probeTime = DateTime.MinValue;

    private static bool _probeResult;

    /// <summary>GitHub 是否可达（结果会缓存：成功 5 分钟 / 失败 60 秒）。</summary>
    public static async Task<bool> ProbeAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var cache = _resultCache;
        lock (ProbeLock)
        {
            var ttl = _probeResult ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(60);
            if (DateTime.UtcNow - _probeTime < ttl)
            {
                return _probeResult;
            }
        }

        var ok = false;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/");
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var response = await Http.SendAsync(request, cts.Token);

            // 拿到任何响应（包括 403/429）都算"网络能通"
            ok = true;
        }
        catch
        {
            ct.ThrowIfCancellationRequested();
            ok = false;
        }

        lock (ProbeLock)
        {
            if (cache != _resultCache) return ok;
            _probeTime = DateTime.UtcNow;
            _probeResult = ok;
        }

        return ok;
    }

    /// <summary>让下一次探测重新联网（手动检查更新时用）。</summary>
    public static void InvalidateProbe()
    {
        lock (ProbeLock)
        {
            _probeTime = DateTime.MinValue;
            // 手动刷新必须同时清除每个 Mod 的结果。进行中的旧请求只会写回原来的字典。
            _resultCache = new();
        }
    }

    /// <summary>解析某个 mod 的更新来源（手动指定优先）。</summary>
    public UpdateSource ResolveSource(InstalledMod mod)
    {
        var manual = _store.GetOverride(mod.Id);
        if (!string.IsNullOrWhiteSpace(manual))
        {
            var source = ParseUrl(manual, true);
            if (source.Kind != UpdateSourceKind.None)
            {
                return source;
            }
        }

        if (!string.IsNullOrWhiteSpace(mod.Repository))
        {
            var source = ParseUrl(mod.Repository, false);
            if (source.Kind != UpdateSourceKind.None)
            {
                return source;
            }
        }

        if (!string.IsNullOrWhiteSpace(mod.HomePage))
        {
            var repo = TryParseGitHubRepo(mod.HomePage);
            if (repo is not null)
            {
                return new UpdateSource
                {
                    Kind = UpdateSourceKind.GitHubRepo,
                    Owner = repo.Value.Owner,
                    Repo = repo.Value.Repo,
                };
            }
        }

        return new UpdateSource { Kind = UpdateSourceKind.None };
    }

    public async Task<UpdateCheckResult> CheckAsync(UpdateSource source, string modId, string? localVersion,
        CancellationToken ct = default, string? confirmedTag = null)
    {
        ct.ThrowIfCancellationRequested();
        var cache = _resultCache;
        var cacheKey = $"{_platform}|{source.Kind}|{source.Url}|{source.Owner}/{source.Repo}|{modId}|{localVersion}|{confirmedTag}";

        if (cache.TryGetValue(cacheKey, out var hit))
        {
            var ttl = hit.Result.Success ? SuccessCacheTtl : FailureCacheTtl;
            if (DateTime.UtcNow - hit.Time < ttl)
            {
                return hit.Result;
            }
        }

        var result = await CheckCoreAsync(source, modId, localVersion, ct, confirmedTag);
        ct.ThrowIfCancellationRequested();
        cache[cacheKey] = (DateTime.UtcNow, result);
        return result;
    }

    private async Task<UpdateCheckResult> CheckCoreAsync(UpdateSource source, string modId, string? localVersion, CancellationToken ct, string? confirmedTag)
    {
        try
        {
            return source.Kind switch
            {
                UpdateSourceKind.RepositoryJson => await CheckRepositoryAsync(source.Url!, modId, localVersion, ct),
                UpdateSourceKind.GitHubRepo => await CheckGitHubAsync(source.Owner!, source.Repo!, modId, localVersion, ct, confirmedTag),
                _ => new UpdateCheckResult { Success = false, Message = "该 mod 没有可用的更新源。" },
            };
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult { Success = false, Message = $"检查失败：{ex.Message}" };
        }
    }

    private async Task<UpdateCheckResult> CheckRepositoryAsync(
        string url,
        string modId,
        string? localVersion,
        CancellationToken ct,
        bool allowApiFallback = true)
    {
        try
        {
            var json = await GetStringAsync(url, ct);
            return ParseRepositoryJson(json, modId, localVersion);
        }
        catch (Exception ex)
        {
            // raw.githubusercontent.com 在国内经常被 DNS 污染（连不上），
            // 但 api.github.com 通常能通 → 认出是 GitHub 上的文件就改用 API 再试一次
            if (allowApiFallback && TryParseGitHubOwnerRepo(url, out var owner, out var repo))
            {
                try
                {
                    return await CheckGitHubAsync(owner, repo, modId, localVersion, ct);
                }
                catch
                {
                    // 两条路都不通，保留原始错误信息
                }
            }

            throw new InvalidOperationException(ex.Message);
        }
    }

    internal static UpdateCheckResult ParseRepositoryJson(string json, string modId, string? localVersion)
    {
        var repository = JsonSerializer.Deserialize<UmmRepositoryFile>(json, JsonOptions);

        if (repository?.Releases is null || repository.Releases.Count == 0)
        {
            return new UpdateCheckResult { Success = false, Message = "Repository.json 里没有版本信息。" };
        }

        // 一个 Repository.json 里可能列着同一作者的好几个 mod：
        // 只有"整个文件就一条"时才允许按位置兜底，否则拿别的 mod 的版本号会误报更新
        var release = repository.Releases.FirstOrDefault(r =>
                          string.Equals(r.Id, modId, StringComparison.OrdinalIgnoreCase))
                      ?? (repository.Releases.Count == 1 ? repository.Releases[0] : null);

        if (release is null)
        {
            return new UpdateCheckResult { Success = false, Message = $"Repository.json 里没有 {modId} 这个 mod。" };
        }

        if (string.IsNullOrWhiteSpace(release.Version))
        {
            return new UpdateCheckResult { Success = false, Message = "Repository.json 里没有版本号。" };
        }

        var remote = release.Version;
        var relation = VersionScheme.Evaluate(localVersion, remote);
        var available = relation == VersionRelation.RemoteNewer;
        var hasFile = ExternalLinks.IsHttpUrl(release.DownloadUrl);

        return new UpdateCheckResult
        {
            Success = true,
            UpdateAvailable = available,
            LocalVersion = localVersion,
            RemoteVersion = remote,
            VersionSchemeMismatch = relation == VersionRelation.Unknown,
            HasInstallFile = hasFile,
            DownloadUrl = hasFile ? release.DownloadUrl : null,
            Message = available && !hasFile ? $"发现新版本 {remote}，但 Repository.json 未提供有效下载地址。"
                : available ? $"发现新版本 {remote}" : relation == VersionRelation.Unknown
                ? "版本不同，无法判断先后" : $"已是最新（{localVersion}）",
        };
    }

    private async Task<UpdateCheckResult> CheckGitHubAsync(string owner, string repo, string modId, string? localVersion, CancellationToken ct,
        string? confirmedTag = null)
    {
        // 版本号用「302 跳转」取，不消耗 API 额度：
        //   GET https://github.com/{owner}/{repo}/releases/latest
        //   → 302 Location: https://github.com/{owner}/{repo}/releases/tag/v1.2.3
        // 匿名 api.github.com 只有 60 次/小时，以前每次检查都要打一次，很容易被限流。
        var tag = confirmedTag ?? await TryGetLatestTagAsync(owner, repo, ct);

        if (tag is null)
        {
            return new UpdateCheckResult
            {
                Success = false,
                Message = $"仓库 {owner}/{repo} 没有找到 Release（或仓库不可访问）。",
            };
        }

        var relation = VersionScheme.Evaluate(localVersion, tag);

        // 没有更新：到此为止，完全不碰 API
        if (relation != VersionRelation.RemoteNewer && confirmedTag == null)
        {
            return new UpdateCheckResult
            {
                Success = true,
                UpdateAvailable = false,
                VersionSchemeMismatch = relation == VersionRelation.Unknown,
                LocalVersion = localVersion,
                RemoteVersion = tag,
                Message = relation == VersionRelation.Unknown ? $"GitHub 为 {tag}，版本不同，无法判断先后" : $"已是最新（{localVersion}）",
            };
        }

        // 有更新才需要资产列表（拿下载地址），这一步仍然要用 API；
        // 被限流时不要报"检查失败"——版本已经确认了，让用户去发布页手动下载。
        string json;
        try
        {
            json = await GetStringAsync($"https://api.github.com/repos/{owner}/{repo}/releases/latest", ct, gitHubApi: true);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult
            {
                Success = true,
                UpdateAvailable = true,
                HasInstallFile = false,
                LocalVersion = localVersion,
                RemoteVersion = tag,
                Message = $"发现新版本 {tag}，但获取下载地址失败（{ex.Message}）。可到发布页手动下载。",
            };
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        // 探测版本和读取附件是两次请求，期间作者可能又发布了一版。
        if (!VersionScheme.Identical(Json.Text(root, "tag_name"), tag))
            return new UpdateCheckResult { Success = false, Message = "发布版本已变化，请重新检查更新。" };

        string? repositoryJsonUrl = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind == JsonValueKind.Object &&
                    Json.Text(asset, "name").Equals("Repository.json", StringComparison.OrdinalIgnoreCase) &&
                    Json.Text(asset, "browser_download_url") is { Length: > 0 } url)
                {
                    repositoryJsonUrl = url;
                    break;
                }
            }
        }

        if (repositoryJsonUrl is not null)
        {
            try
            {
                var result = await CheckRepositoryAsync(repositoryJsonUrl, modId, localVersion, ct, allowApiFallback: false);
                return SelectReleaseDownload(root, modId, _platform, localVersion, tag, result);
            }
            catch (InvalidOperationException) when (!ct.IsCancellationRequested)
            {
                // 无法读取作者清单时保留已确认的标签，不能把更旧的站点版本当作最新。
                return new UpdateCheckResult
                {
                    Success = true, UpdateAvailable = true, HasInstallFile = false,
                    LocalVersion = localVersion, RemoteVersion = tag,
                    Message = $"发现新版本 {tag}，但无法读取发布附件 Repository.json，请到发布页确认。",
                };
            }
        }

        return SelectReleaseDownload(root, modId, _platform, localVersion, tag);
    }

    internal static UpdateCheckResult SelectReleaseDownload(JsonElement root, string modId, string platform,
        string? localVersion, string tag, UpdateCheckResult? repository = null)
    {
        // 同版的 Repository.json 缺地址时，还可用这次发布的唯一匹配附件。
        if (repository is { Success: true } && (repository.HasInstallFile || !VersionScheme.Identical(repository.RemoteVersion, tag)))
            return repository;

        if (GitHubReleaseAssets.SelectZip(root, modId, platform) is not { } zip)
        {
            return new UpdateCheckResult
            {
                Success = true,
                UpdateAvailable = true,
                HasInstallFile = false,
                LocalVersion = localVersion,
                RemoteVersion = tag,
                Message = $"GitHub 版本 {tag} 没有唯一匹配当前平台的 UMM 压缩包，请手动选择。",
            };
        }

        return new UpdateCheckResult
        {
            Success = true,
            UpdateAvailable = true,
            LocalVersion = localVersion,
            RemoteVersion = tag,
            DownloadUrl = zip.Url,
            FileName = zip.Name,
            Message = $"发现新版本 {tag}（{zip.Name}）",
        };
    }

    /// <summary>
    /// 用 GitHub 网页的 302 跳转取最新 tag：
    ///   GET https://github.com/{owner}/{repo}/releases/latest
    ///   → 302 Location: .../releases/tag/v1.2.3
    /// 这条路径不消耗 api.github.com 的匿名额度（60 次/小时），作为默认的版本检查方式。
    /// 网页不可达 / 结构变化时回退到接口，保证行为不会比旧版本差。
    /// </summary>
    private static async Task<string?> TryGetLatestTagAsync(string owner, string repo, CancellationToken ct)
    {
        try
        {
            using var response = await Http.GetAsync(
                $"https://github.com/{owner}/{repo}/releases/latest",
                HttpCompletionOption.ResponseHeadersRead,
                ct);

            if (response.IsSuccessStatusCode)
            {
                var path = response.RequestMessage?.RequestUri?.AbsolutePath ?? string.Empty;

                const string marker = "/releases/tag/";
                var index = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (index >= 0)
                {
                    var tag = Uri.UnescapeDataString(path[(index + marker.Length)..]).Trim('/');
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        return VersionScheme.Identity(tag);
                    }
                }

                // 跳到了 /releases（而不是 tag 页）：这个仓库没有任何 Release
                if (path.EndsWith("/releases", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }
        }
        catch
        {
            // 网页不可达：走下面的接口回退
        }

        try
        {
            var json = await GetStringAsync($"https://api.github.com/repos/{owner}/{repo}/releases/latest", ct, gitHubApi: true);
            using var document = JsonDocument.Parse(json);
            var tag = document.RootElement.TryGetProperty("tag_name", out var element) ? element.GetString() : null;
            return string.IsNullOrWhiteSpace(tag) ? null : VersionScheme.Identity(tag);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>仓库名去掉结尾的 .git（只去结尾，名字中间带 .git 的仓库不能误伤）。</summary>
    private static string TrimGitSuffix(string repo) =>
        repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? repo[..^4] : repo;

    private static async Task<string> GetStringAsync(string url, CancellationToken ct, bool gitHubApi = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", gitHubApi ? "application/vnd.github+json" : "application/json");

        using var response = await Http.SendAsync(request, ct);

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            throw new InvalidOperationException("GitHub 接口访问受限（可能是请求太频繁），请稍后再试。");
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException("地址不存在（404）。请检查更新源地址是否正确。");
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }

    private static UpdateSource ParseUrl(string url, bool manual)
    {
        var trimmed = url.Trim();

        var repo = TryParseGitHubRepo(trimmed);
        if (repo is not null &&
            !trimmed.Contains("/raw/", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return new UpdateSource
            {
                Kind = UpdateSourceKind.GitHubRepo,
                Owner = repo.Value.Owner,
                Repo = repo.Value.Repo,
                IsManual = manual,
            };
        }

        var repositoryUrl = trimmed.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed.TrimEnd('/') + "/Repository.json";

        return new UpdateSource
        {
            Kind = UpdateSourceKind.RepositoryJson,
            Url = repositoryUrl,
            IsManual = manual,
        };
    }

    private static (string Owner, string Repo)? TryParseGitHubRepo(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parts = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        return (parts[0], TrimGitSuffix(parts[1]));
    }

    /// <summary>
    /// 从任意 GitHub 域名（github.com / raw.githubusercontent.com / codeload.github.com）
    /// 的链接里取出 作者/仓库，用于"raw 访问不通时改走 API"。
    /// </summary>
    private static bool TryParseGitHubOwnerRepo(string url, out string owner, out string repo)
    {
        owner = string.Empty;
        repo = string.Empty;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        if (host is not ("github.com" or "www.github.com" or "raw.githubusercontent.com" or "codeload.github.com"))
        {
            return false;
        }

        var parts = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return false;
        }

        owner = parts[0];
        repo = TrimGitSuffix(parts[1]);
        return true;
    }

    private static HttpClient CreateHttpClient()
    {
        // 超时不要太长：GitHub 不可达时要尽快失败，不要让"检查更新"卡住
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AdofaiModManager/0.1");
        return client;
    }

    private sealed class UmmRepositoryFile
    {
        public List<UmmRepositoryRelease> Releases { get; set; } = [];
    }

    private sealed class UmmRepositoryRelease
    {
        public string? Id { get; set; }

        public string? Version { get; set; }

        public string? DownloadUrl { get; set; }
    }
}
