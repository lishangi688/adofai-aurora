using System.Text;
using System.Text.RegularExpressions;
using AdofaiModManager.Models;
using AdofaiModManager.Services.Sources;

namespace AdofaiModManager.Services;

public readonly record struct ModCheckProgress(string Message, int Completed = 0, int Total = 0);

/// <summary>
/// 全局的"更新中心"：保存各 mod 的更新检查结果，供启动检查、角标提醒和各页面共用。
///
/// 更新来源分两类，都参与判断：
///  ① 资源站（只要配置了站点）—— 与「在线 Mod」页看到的一致；
///  ② mod 自带的 GitHub 更新源（Repository.json / Releases）。
/// </summary>
public sealed class UpdateCenter
{
    private static readonly TimeSpan SiteMapTtl = TimeSpan.FromMinutes(10);

    private readonly Dictionary<string, UpdateCheckResult> _results = new(StringComparer.OrdinalIgnoreCase);

    // 检查结果的键是文件夹名（兼容重复安装），这里额外记住它属于哪个 UMM Id，
    // 安装 / 更新 / 卸载后才能按 Mod 清掉全部旧结果（包括改名前的旧文件夹）。
    private readonly Dictionary<string, string> _resultOwners = new(StringComparer.OrdinalIgnoreCase);
    // 当前检查的输入也必须参与扫描比对，首次检查尚未产生任何结果。
    private readonly HashSet<PendingCheck> _checking = [];

    private sealed class PendingCheck(UpdateCenter center, IReadOnlyList<InstalledMod> mods) : IDisposable
    {
        internal bool Matches(Dictionary<string, InstalledMod> current) => mods.All(old =>
            current.TryGetValue(old.UpdateKey, out var mod) && old.Id.Equals(mod.Id, StringComparison.OrdinalIgnoreCase)
            && VersionScheme.SameLocalVersion(old.Version, mod.Version));

        public void Dispose()
        {
            lock (center._resultsLock) center._checking.Remove(this);
        }
    }

    private long AdvanceRevision()
    {
        _checking.Clear();
        return ++_revision;
    }

    /// <summary>更新检查现在会并发写 _results，读写都要拿这把锁。</summary>
    private readonly object _resultsLock = new();

    // 清除结果或开始新一轮检查后，先前的网络请求不能再写回旧状态。
    private long _revision;
    internal long Revision { get { lock (_resultsLock) return _revision; } }
    // 只有检查输入发生变化才取消共享任务，CheckAllAsync 自己开始新一轮不触发。
    internal event Action? Invalidated;
    internal event Action? LocalModsChanged;

    internal void Installed(string? modId)
    {
        // 安装可能刚建立站点条目与 UMM Id 的映射，下一轮从接口缓存重建索引。
        ResetMaps();
        ClearForMod(modId);
        LocalModsChanged?.Invoke();
    }

    internal void Uninstalled(InstalledMod mod)
    {
        Clear(mod);
        LocalModsChanged?.Invoke();
    }
    private long _keyRevision;
    private readonly Dictionary<string, long> _keyRevisions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _keyCommitted = new(StringComparer.OrdinalIgnoreCase);
    private int _cacheEpoch;
    private readonly object _mapLock = new();

    private Dictionary<string, List<SiteModMatch>> _siteMap = new(StringComparer.OrdinalIgnoreCase);

    private DateTime _siteMapTime = DateTime.MinValue;

    private DateTime _siteMapFailedTime = DateTime.MinValue;

    /// <summary>当前结果的快照（拷贝一份，调用方遍历时不会和后台写入冲突）。</summary>
    public IReadOnlyDictionary<string, UpdateCheckResult> Results
    {
        get
        {
            lock (_resultsLock)
            {
                return new Dictionary<string, UpdateCheckResult>(_results, StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    public int UpdatableCount { get; private set; }

    public bool HasChecked { get; private set; }

    /// <summary>结果变化（检查完成 / 清除 / 站点映射刷新）时触发。</summary>
    public event Action? Changed;

    public UpdateCheckResult? Get(string modId)
    {
        lock (_resultsLock)
        {
            return _results.TryGetValue(modId, out var result) ? result : null;
        }
    }

    /// <summary>取某个已安装 mod 的检查结果（按文件夹区分，避免重复安装时互相覆盖）。</summary>
    public UpdateCheckResult? Get(InstalledMod mod)
    {
        lock (_resultsLock)
        {
            return _results.TryGetValue(mod.UpdateKey, out var result) && MatchesLocal(mod, result) ? result : null;
        }
    }

    private bool MatchesLocal(InstalledMod mod, UpdateCheckResult result) =>
        _resultOwners.TryGetValue(mod.UpdateKey, out var owner) && owner.Equals(mod.Id, StringComparison.OrdinalIgnoreCase)
        && VersionScheme.SameLocalVersion(mod.Version, result.LocalVersion);

    // 仅接受当前实例的完整扫描。文件夹可能被外部工具移除、换成另一个 Mod 或换版。
    internal void DiscardStaleResults(IReadOnlyList<InstalledMod> mods)
    {
        bool invalidate, changed;
        lock (_resultsLock)
        {
            if (_results.Count == 0 && _checking.Count == 0) return;
            var current = mods.ToDictionary(m => m.UpdateKey, StringComparer.OrdinalIgnoreCase);
            invalidate = _checking.Any(check => !check.Matches(current));
            if (invalidate) AdvanceRevision();
            var stale = _results.Keys.Where(k => !current.TryGetValue(k, out var mod) || !MatchesLocal(mod, _results[k])).ToArray();
            changed = stale.Length > 0;
            foreach (var key in stale)
            {
                _results.Remove(key);
                _resultOwners.Remove(key);
            }
            if (changed) Recount();
        }
        if (invalidate) Invalidated?.Invoke();
        if (changed) Changed?.Invoke();
    }

    /// <summary>在资源站上找与某个已安装 mod 对应的条目（对站长改名有容错）。</summary>
    public SiteModMatch? FindSiteMod(InstalledMod mod) => FindSiteMod(mod, _siteMap);

    private static IEnumerable<string> MatchKeys(InstalledMod mod) =>
        new[] { mod.Id, mod.DisplayName, NormalizeName(mod.Id), NormalizeName(mod.DisplayName) }
            .Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase);

    private static int MatchRank(InstalledMod mod, string? owner, string name, string? slug = null)
    {
        if (!string.IsNullOrWhiteSpace(owner)) return owner.Equals(mod.Id, StringComparison.OrdinalIgnoreCase) ? 3 : 0;
        bool Exact(string? key) => !string.IsNullOrWhiteSpace(key) && (key.Equals(mod.Id, StringComparison.OrdinalIgnoreCase)
            || key.Equals(mod.DisplayName, StringComparison.OrdinalIgnoreCase));
        return Exact(name) || Exact(slug) ? 2 : 1;
    }

    private static IEnumerable<T> UniqueBest<T>(IEnumerable<T> matches, Func<T, int> rank)
    {
        var top = matches.Select(m => (Entry: m, Rank: rank(m))).Where(x => x.Rank > 0)
            .OrderByDescending(x => x.Rank).Take(2).ToArray();
        if (top.Length == 1 || top.Length == 2 && top[0].Rank > top[1].Rank) yield return top[0].Entry;
    }

    internal static SiteModMatch? FindSiteMod(InstalledMod mod, IReadOnlyDictionary<string, List<SiteModMatch>> siteMap) =>
        UniqueBest(MatchKeys(mod).SelectMany(k => siteMap.TryGetValue(k, out var entries) ? entries : [])
            .DistinctBy(m => (m.ResourceType, m.Slug)), m => MatchRank(mod, m.InstalledId, m.DisplayName, m.Slug)).SingleOrDefault();

    /// <summary>
    /// 名字规范化：去掉括号里的附加说明（如 "(3.4.0 and 3.3.1)"）、空格、点、横线等，
    /// 只留字母和数字并转小写。
    /// 例：`ADOFAI Editor Tweaks - BetterZip` → `adofaieditortweaksbetterzip`
    ///     `ADOFAI.EditorTweaks.BetterZip`      → `adofaieditortweaksbetterzip`（同一个 mod）
    /// </summary>
    public static string NormalizeName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var text = Regex.Replace(value, @"[\(\[（【].*?[\)\]）】]", " ");
        var builder = new StringBuilder(text.Length);

        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }

        return builder.ToString();
    }

    public void Set(string modId, UpdateCheckResult result) => Set(modId, modId, result);

    internal void Set(string modKey, string ownerModId, UpdateCheckResult result)
    {
        lock (_resultsLock)
        {
            AdvanceRevision();
            _results[modKey] = result;
            _resultOwners[modKey] = ownerModId;
        }

        Invalidated?.Invoke();
        Recount();
        Changed?.Invoke();
    }

    public void Clear(string modId)
    {
        bool removed;
        lock (_resultsLock)
        {
            AdvanceRevision();
            removed = _results.Remove(modId);
            _resultOwners.Remove(modId);
        }

        Invalidated?.Invoke();
        if (removed)
        {
            Recount();
            Changed?.Invoke();
        }
    }

    public void Clear(InstalledMod mod) => Clear(mod.UpdateKey);

    /// <summary>
    /// 某个 Mod 的本地文件发生变化后（安装 / 更新 / 重新安装 / 改更新源），
    /// 清掉它名下的全部旧检查结果。结果按文件夹名保存，所以这里按 Mod Id 查找，
    /// 连同历史上旧文件夹名对应的结果一起清掉，避免「已安装」页和角标继续提示更新。
    /// 同时递增 revision，让进行中的旧版本检查结果不会再写回来。
    /// </summary>
    public void ClearForMod(string? modId)
    {
        if (string.IsNullOrWhiteSpace(modId))
        {
            return;
        }

        bool removed;
        lock (_resultsLock)
        {
            AdvanceRevision();
            var keys = _results.Keys
                .Where(key => key.Equals(modId, StringComparison.OrdinalIgnoreCase)
                    || (_resultOwners.TryGetValue(key, out var owner)
                        && owner.Equals(modId, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            foreach (var key in keys)
            {
                _results.Remove(key);
                _resultOwners.Remove(key);
            }

            removed = keys.Count > 0;
        }

        Invalidated?.Invoke();
        if (removed)
        {
            Recount();
            Changed?.Invoke();
        }
    }

    public void ClearAll()
    {
        lock (_resultsLock)
        {
            AdvanceRevision();
            _results.Clear();
            _resultOwners.Clear();
            HasChecked = false;
        }

        Invalidated?.Invoke();
        Recount();
        Changed?.Invoke();
    }

    /// <summary>
    /// 手动检查更新时用：把各层缓存清掉，保证这次真的联网。
    /// 覆盖：本中心的内存映射、接口的磁盘缓存、第三方源的进程内缓存、GitHub 探测结果。
    /// 否则点第二次会全部命中缓存，秒回"检查完成"，看起来像没检查。
    /// </summary>
    public void InvalidateCaches()
    {
        ResetMaps();
        SourceCache.Clear(ApiCache.Clear);
        GitHubUpdateService.InvalidateProbe();
    }

    internal void SourcesChanged()
    {
        ResetMaps();
        ClearAll();
    }

    internal void RefreshCatalog()
    {
        SourceCache.Clear(ApiCache.Expire);
        ResetMaps();
    }

    private void ResetMaps()
    {
        lock (_mapLock)
        {
            Interlocked.Increment(ref _cacheEpoch);
            _siteMap = new(StringComparer.OrdinalIgnoreCase);
            _siteMapTime = DateTime.MinValue;
            _siteMapFailedTime = DateTime.MinValue;

            _remoteMap = new Dictionary<string, List<(IRemoteSource Source, RemoteMod Mod)>>(StringComparer.OrdinalIgnoreCase);
            _remoteMapTime = DateTime.MinValue;
        }
    }

    /// <summary>
    /// 拉取/刷新「资源站 mod 映射」。10 分钟内重复调用直接返回。
    /// 映射更新后会触发 Changed，让页面刷新（显示更新源与图标）。
    /// </summary>
    internal async Task<IReadOnlyDictionary<string, List<SiteModMatch>>> EnsureSiteMapAsync(
        bool force = false, CancellationToken ct = default)
    {
        // 用户在设置里关掉了默认站点：既不拉它的 mod 列表，也不参与更新比对
        if (!RemoteSources.IsSiteEnabled())
        {
            lock (_mapLock)
            {
                _siteMap = new(StringComparer.OrdinalIgnoreCase);
                _siteMapTime = DateTime.MinValue;
                return _siteMap;
            }
        }

        lock (_mapLock)
        {
            if (!force &&
                _siteMap.Count > 0 &&
                DateTime.UtcNow - _siteMapTime < SiteMapTtl)
            {
                return _siteMap;
            }

            // 刚失败过（断网 / 站点挂了）：1 分钟内不再重试，免得每次切回「已安装」页都卡一次超时
            if (!force && DateTime.UtcNow - _siteMapFailedTime < TimeSpan.FromMinutes(1))
            {
                return _siteMap;
            }
        }

        int epoch;
        lock (_mapLock) epoch = _cacheEpoch;
        var client = BuildSiteClient();
        if (client is null)
        {
            lock (_mapLock) return _siteMap;
        }

        var map = await TryFetchSiteVersionsAsync(client, ct);
        ct.ThrowIfCancellationRequested();
        var updated = false;
        lock (_mapLock)
        {
            if (epoch == _cacheEpoch)
            {
                if (map is null || map.Count == 0)
                {
                    _siteMapFailedTime = DateTime.UtcNow;
                    return _siteMap;
                }

                _siteMap = map;
                _siteMapTime = DateTime.UtcNow;
                updated = true;
            }
            else if (map is null || map.Count == 0)
            {
                // 请求期间缓存被手动刷新，旧请求不能写回旧映射；有成功结果则只返回给本次调用者。
                return _siteMap;
            }
        }
        if (updated) Changed?.Invoke();
        return map!;
    }

    /// <summary>
    /// 检查全部已安装 mod 的更新。
    ///
    /// 每个来源独立判断；进度只统计已经完成检查的条目，包含未能检查的条目。
    /// </summary>
    /// <returns>本轮结果是否成功提交。检查中来源或本地文件改变时，旧结果会被丢弃。</returns>
    public async Task<bool> CheckAllAsync(
        IReadOnlyList<InstalledMod> mods,
        IProgress<ModCheckProgress>? progress = null,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        ct.ThrowIfCancellationRequested();
        long revision;
        Dictionary<string, long> keySnapshot;
        using var pending = new PendingCheck(this, mods);
        lock (_resultsLock)
        {
            revision = AdvanceRevision();
            _checking.Add(pending);
            keySnapshot = new Dictionary<string, long>(_keyCommitted, StringComparer.OrdinalIgnoreCase);
        }
        DiscardStaleResults(mods);
        if (mods.Count == 0)
        {
            return PublishResults(revision, keySnapshot, []);
        }

        var github = new GitHubUpdateService(AppServices.UpdateSources);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        if (forceRefresh)
        {
            InvalidateCaches();
            AppPaths.AppendDebugLog("[check] 手动检查：已清空缓存，强制联网");
        }

        AppPaths.AppendDebugLog($"[check] 开始检查 {mods.Count} 个 mod");
        progress?.Report(new("正在连接更新源…"));
        if (Revision != revision) return false;
        var gitHubState = await ResolveGitHubStateAsync(ct);
        if (Revision != revision) return false;
        AppPaths.AppendDebugLog($"[check] GitHub 状态 = {gitHubState}（{stopwatch.ElapsedMilliseconds}ms）");

        // 资源站：一次性取出全部 mod 的最新版本；本次批量检查固定使用这一份快照。
        progress?.Report(new("正在读取 Mod 列表…"));
        var siteMapSnapshot = await EnsureSiteMapAsync(ct: ct);
        if (Revision != revision) return false;
        AppPaths.AppendDebugLog($"[check] 站点映射就绪，{siteMapSnapshot.Count} 条（{stopwatch.ElapsedMilliseconds}ms）");

        // 第三方源：同样预取一次（并发检查时如果每个 mod 各自去拉，会重复请求同一个站点）
        var remoteMapSnapshot = await GetRemoteMapAsync(ct);
        if (Revision != revision) return false;
        AppPaths.AppendDebugLog($"[check] 第三方源映射就绪，{remoteMapSnapshot.Count} 条（{stopwatch.ElapsedMilliseconds}ms）");

        // 并发检查（限 6 个）：以前是串行，第一个 GitHub 请求的冷启动（DNS + 代理 + TLS + 跳转，
        // 实测约 10 秒）会把总时长整个拉满；其余 mod 明明只要几百毫秒。
        const int maxParallel = 6;
        using var gate = new SemaphoreSlim(maxParallel, maxParallel);
        var completed = 0;
        progress?.Report(new("检查 Mod 更新", 0, mods.Count));

        var results = await Task.WhenAll(mods.Select(async mod =>
        {
            await gate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (Revision != revision) return default;
                var before = stopwatch.ElapsedMilliseconds;
                var result = await CheckOneCoreAsync(mod, github, gitHubState, ct, siteMapSnapshot, remoteMapSnapshot);
                ct.ThrowIfCancellationRequested();
                if (progress is not null && Revision == revision)
                    progress.Report(new(mod.DisplayName, Interlocked.Increment(ref completed), mods.Count));

                var detail = result.Success
                    ? result.ShortStatus
                    : $"失败：{result.Message}";
                AppPaths.AppendDebugLog($"[check] {mod.Id} 用时 {stopwatch.ElapsedMilliseconds - before}ms · {detail}");
                return (mod.UpdateKey, mod.Id, result);
            }
            finally
            {
                gate.Release();
            }
        }));

        ct.ThrowIfCancellationRequested();
        if (!PublishResults(revision, keySnapshot, results)) return false;
        AppPaths.AppendDebugLog($"[check] 完成（{stopwatch.ElapsedMilliseconds}ms）");
        return true;
    }

    private bool PublishResults(
        long revision, Dictionary<string, long> keySnapshot, (string Key, string ModId, UpdateCheckResult Result)[] results)
    {
        // 整批提交，取消时保留上次完整结果，同时剔除已被外部工具移除的目录。
        // 批量检查期间被单条强制刷新过的键保留单条结果，不被旧批量覆盖。
        lock (_resultsLock)
        {
            if (revision != _revision) return false;
            var next = new Dictionary<string, UpdateCheckResult>(StringComparer.OrdinalIgnoreCase);
            var nextOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in _results)
            {
                var before = keySnapshot.TryGetValue(key, out var ticket) ? ticket : 0;
                var current = _keyCommitted.TryGetValue(key, out var now) ? now : 0;
                if (current != before)
                {
                    next[key] = value;
                    if (_resultOwners.TryGetValue(key, out var owner)) nextOwners[key] = owner;
                }
            }
            foreach (var (key, modId, result) in results)
            {
                var before = keySnapshot.TryGetValue(key, out var ticket) ? ticket : 0;
                var current = _keyCommitted.TryGetValue(key, out var now) ? now : 0;
                if (current == before)
                {
                    next[key] = result;
                    nextOwners[key] = modId;
                }
            }
            _results.Clear();
            _resultOwners.Clear();
            foreach (var pair in next) _results[pair.Key] = pair.Value;
            foreach (var pair in nextOwners) _resultOwners[pair.Key] = pair.Value;
            HasChecked = true;
            Recount();
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>只检查一个 mod（「已安装」页的单条「检查更新」按钮用）。</summary>
    public async Task<UpdateCheckResult> CheckOneAsync(InstalledMod mod, CancellationToken ct = default, bool forceRefresh = false)
    {
        ct.ThrowIfCancellationRequested();
        long revision;
        long keyRevision;
        using var pending = new PendingCheck(this, [mod]);
        lock (_resultsLock)
        {
            revision = _revision;
            keyRevision = ++_keyRevision;
            _keyRevisions[mod.UpdateKey] = keyRevision;
            _checking.Add(pending);
        }
        if (forceRefresh)
        {
            InvalidateCaches();
        }

        var github = new GitHubUpdateService(AppServices.UpdateSources);
        var gitHubState = await ResolveGitHubStateAsync(ct);

        var siteSnapshot = await EnsureSiteMapAsync(ct: ct);

        var result = await CheckOneCoreAsync(mod, github, gitHubState, ct, siteSnapshot);

        ct.ThrowIfCancellationRequested();
        lock (_resultsLock)
        {
            if (revision != _revision ||
                !_keyRevisions.TryGetValue(mod.UpdateKey, out var current) ||
                current != keyRevision)
            {
                return result;
            }
            _results[mod.UpdateKey] = result;
            _resultOwners[mod.UpdateKey] = mod.Id;
            _keyCommitted[mod.UpdateKey] = keyRevision;
        }

        Recount();
        Changed?.Invoke();
        return result;
    }

    /// <summary>GitHub 侧的三种状态。</summary>
    private enum GitHubState
    {
        /// <summary>用户关闭了"同时查询 GitHub"</summary>
        Disabled,

        /// <summary>探测到连不上（国内常见）</summary>
        Unreachable,

        /// <summary>可以用</summary>
        Ready,
    }

    private static async Task<GitHubState> ResolveGitHubStateAsync(CancellationToken ct)
    {
        if (!AppServices.Settings.Settings.CheckGitHubUpdates)
        {
            return GitHubState.Disabled;
        }

        return await GitHubUpdateService.ProbeAsync(ct)
            ? GitHubState.Ready
            : GitHubState.Unreachable;
    }

    /// <summary>检查一个 Mod 的所有可用来源，并合并成一条结果。</summary>
    private async Task<UpdateCheckResult> CheckOneCoreAsync(
        InstalledMod mod,
        GitHubUpdateService github,
        GitHubState gitHubState,
        CancellationToken ct,
        IReadOnlyDictionary<string, List<SiteModMatch>>? siteMap = null,
        IReadOnlyDictionary<string, List<(IRemoteSource Source, RemoteMod Mod)>>? remoteMap = null)
    {
        var site = await BuildSiteResultAsync(mod, ct, siteMap);
        UpdateCheckResult? gitHub = null;
        string? gitHubNote = null;

        if (gitHubState != GitHubState.Disabled)
        {
            var source = github.ResolveSource(mod);
            if (source.Kind != UpdateSourceKind.None)
            {
                // 探测只针对 GitHub 本身；mod 自带的其它 Repository.json（例如 yqloss.net）
                // 不受 GitHub 连通性影响，照常检查。
                var isGitHubHost = source.Kind == UpdateSourceKind.GitHubRepo
                    || (source.Url?.Contains("github", StringComparison.OrdinalIgnoreCase) ?? false);

                if (gitHubState == GitHubState.Unreachable && isGitHubHost)
                {
                    gitHubNote = "GitHub 未连通";
                }
                else
                {
                    var check = await github.CheckAsync(source, mod.Id, mod.Version, ct);
                    if (check.Success)
                    {
                        check.SourceLabel = source.Kind == UpdateSourceKind.GitHubRepo || isGitHubHost
                            ? "GitHub"
                            : "Repository.json";
                        gitHub = check;
                    }
                    else
                    {
                        gitHubNote = isGitHubHost ? "GitHub 检查失败" : "更新源检查失败";
                    }
                }
            }
        }

        var remote = await BuildRemoteResultsAsync(mod, ct, remoteMap);
        var preference = AppServices.Settings.Settings.PreferredModSource;
        var merged = Merge(mod, site, remote, gitHub, gitHubNote, preference);
        // 标签本身无法排序时，只有其它来源已确认同一目标更新，才消耗 GitHub API 额度取附件。
        if (gitHub is { VersionSchemeMismatch: true, DownloadUrl: null, RemoteVersion: { } tag } &&
            (merged.UpdateAvailable || !merged.HasInstallFile) && VersionScheme.Identical(tag, merged.RemoteVersion) &&
            github.ResolveSource(mod) is { Kind: UpdateSourceKind.GitHubRepo } repo)
        {
            var copy = await github.CheckAsync(repo, mod.Id, mod.Version, ct, tag);
            if (copy.Success && VersionScheme.Identical(copy.RemoteVersion, tag))
            {
                copy.SourceLabel = "GitHub";
                return Merge(mod, site, remote, copy, gitHubNote, preference);
            }
        }
        return merged;
    }

    // ---------------- 第三方源（TUF / modlist）----------------

    private static readonly TimeSpan RemoteMapTtl = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan RemoteMapFailureTtl = TimeSpan.FromMinutes(1);

    private Dictionary<string, List<(IRemoteSource Source, RemoteMod Mod)>> _remoteMap = new(StringComparer.OrdinalIgnoreCase);

    private DateTime _remoteMapTime = DateTime.MinValue;

    /// <summary>
    /// 把第三方源的目录拉下来，建立「规范化名字 → (源, mod)」索引。
    /// 各源适配器自带 HTTP 缓存，所以反复调用只会在过期后真正联网；
    /// 某个源连不上就跳过（不影响其它源，也不影响资源站/GitHub 的结果）。
    /// </summary>
    private async Task<IReadOnlyDictionary<string, List<(IRemoteSource Source, RemoteMod Mod)>>> GetRemoteMapAsync(CancellationToken ct)
    {
        // 拉成功的结果缓存 10 分钟；全部失败（断网）也要记住 1 分钟 ——
        // 否则"检查全部"时每个 mod 都会把所有第三方源重新请求一遍，每个源最多等 30 秒
        int epoch;
        lock (_mapLock)
        {
            var ttl = _remoteMap.Count > 0 ? RemoteMapTtl : RemoteMapFailureTtl;
            if (DateTime.UtcNow - _remoteMapTime < ttl)
            {
                return _remoteMap;
            }
            epoch = _cacheEpoch;
        }

        var map = new Dictionary<string, List<(IRemoteSource Source, RemoteMod Mod)>>(StringComparer.OrdinalIgnoreCase);

        // 各源并发拉取：以前是串行，TUF 慢的时候会把总时长整个拖满（网页走代理时
        // 两个源各 4~5 秒，串行就是 9 秒；并发之后只等最慢的那个）。
        var fetched = await Task.WhenAll(RemoteSources.All.Select(async source =>
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));

                var items = await ReadCatalogAsync(source.GetModsAsync, timeout.Token);
                AppPaths.AppendDebugLog($"[check] 源 {source.Id} 取到 {items.Count} 条（{watch.ElapsedMilliseconds}ms）");
                return (Source: source, Mods: items);
            }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                // 这个源不可用：跳过
                AppPaths.AppendDebugLog($"[check] 源 {source.Id} 不可用（{watch.ElapsedMilliseconds}ms）：{ex.Message}");
                return (Source: source, Mods: new List<RemoteMod>());
            }
        }));

        ct.ThrowIfCancellationRequested();
        foreach (var (source, mods) in fetched)
        {
            foreach (var mod in mods)
            {
                if (!mod.ResourceType.Equals("mod", StringComparison.OrdinalIgnoreCase) ||
                    mod.Loader == ModLoader.MelonLoader) continue;

                var mapped = AppServices.InstallMap.GetUmmId(RemoteSources.InstallKey(source, mod.Slug));
                var keys = string.IsNullOrWhiteSpace(mapped) ? RemoteCatalog.Keys(mod) : [mapped];
                foreach (var key in keys.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!map.TryGetValue(key, out var list))
                    {
                        map[key] = list = [];
                    }

                    list.Add((source, mod));
                }
            }
        }

        lock (_mapLock)
        {
            if (epoch == _cacheEpoch)
            {
                if (map.Count > 0) _remoteMap = map;
                // 失败时保留上一次成功的映射（如果有），只是推迟下一次重试
                _remoteMapTime = DateTime.UtcNow;
                return _remoteMap;
            }

            // 请求期间共享缓存被刷新：不写回旧映射，但本次成功获取的局部映射仍返回给本次调用者。
            return map.Count > 0 ? map : _remoteMap;
        }
    }

    internal static async Task<List<RemoteMod>> ReadCatalogAsync(
        Func<RemoteModQuery, CancellationToken, Task<RemoteModPage>> fetch, CancellationToken ct)
    {
        // 各站限制每页 100 或 200 条，按实际页大小翻页。忽略页码的站点会重复返回首页，
        // 因此以新增条目判断是否继续，并与默认资源站一样设置请求上限。
        var items = new List<RemoteMod>();
        var seen = new HashSet<(string Id, string Slug)>();
        for (var page = 1; page <= 50; page++)
        {
            ct.ThrowIfCancellationRequested();
            var query = new RemoteModQuery(Page: page, PageSize: 200);
            var result = await fetch(query, ct);
            ct.ThrowIfCancellationRequested();
            var before = items.Count;
            foreach (var item in result.Items)
            {
                if (seen.Add((item.Id, item.Slug))) items.Add(item);
            }

            var size = result.PageSize > 0 ? result.PageSize : query.PageSize;
            if (before == items.Count || (long)page * size >= result.Total) break;
        }
        return items;
    }

    // 每个站点独立匹配。已知的安装映射优先；同站有多个同等可信的条目时跳过该站。
    internal static IEnumerable<(IRemoteSource Source, RemoteMod Mod)> MatchRemoteMods(
        InstalledMod mod, IReadOnlyDictionary<string, List<(IRemoteSource Source, RemoteMod Mod)>> map,
        IEnumerable<IRemoteSource> sources, Func<string, string?> getOwner)
    {
        var matches = MatchKeys(mod)
            .SelectMany(k => map.TryGetValue(k, out var entries) ? entries : [])
            .DistinctBy(e => (e.Source.Id, e.Mod.Slug, e.Mod.Id))
            .ToLookup(e => e.Source.Id);
        foreach (var source in sources)
        {
            foreach (var match in UniqueBest(matches[source.Id], e => MatchRank(mod,
                         getOwner(RemoteSources.InstallKey(e.Source, e.Mod.Slug)), e.Mod.Name)))
                yield return match;
        }
    }

    /// <summary>先保留各站的结论，避免过早丢弃能识别其他候选版本的历史。</summary>
    private async Task<List<UpdateCheckResult>> BuildRemoteResultsAsync(
        InstalledMod mod, CancellationToken ct,
        IReadOnlyDictionary<string, List<(IRemoteSource Source, RemoteMod Mod)>>? snapshot = null)
    {
        var map = snapshot ?? await GetRemoteMapAsync(ct);

        var candidates = MatchRemoteMods(mod, map, RemoteSources.All, AppServices.InstallMap.GetUmmId);
        var results = new List<UpdateCheckResult>();

        foreach (var (source, remoteMod) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!RemoteSources.IsEnabled(source.Id) || string.IsNullOrWhiteSpace(remoteMod.LatestVersion))
            {
                continue;
            }

            var target = remoteMod.LatestVersion;
            var history = remoteMod.History;
            var hasFile = remoteMod.HasInstallFile;
            var pack = SiteVersionPolicy.IsResourcePack(remoteMod.Slug, remoteMod.ResourceType, target);
            if (pack || (history is not { Count: > 0 } && VersionScheme.NeedsHistory(mod.Version, target)))
            {
                var detail = await LoadHistoryAsync(token => source.GetResourceAsync(remoteMod.Slug, remoteMod.ResourceType, token), ct);
                if (detail is { AllowDefaultVersion: false }) continue;
                if (detail is not null)
                {
                    var mapped = RemoteCatalog.ToDetail(detail, target);
                    if (pack) target = SiteVersionPolicy.EffectiveLatestVersionId(mapped);
                    history = SiteVersionPolicy.History(mapped);
                    hasFile = detail.Mod.Loader != ModLoader.MelonLoader &&
                        detail.Mod.ResourceType.Equals("mod", StringComparison.OrdinalIgnoreCase) &&
                        detail.FindVersion(target) is { HasInstallFile: true };
                }
            }
            if (string.IsNullOrWhiteSpace(target) || SiteVersionPolicy.IsResourcePack(remoteMod.Slug, remoteMod.ResourceType, target)) continue;
            var relation = VersionScheme.Evaluate(mod.Version, target, history);
            var newer = relation == VersionRelation.RemoteNewer;

            var result = new UpdateCheckResult
            {
                Success = true,
                UpdateAvailable = newer,
                LocalVersion = mod.Version,
                RemoteVersion = target,
                History = history,
                VersionSchemeMismatch = relation == VersionRelation.Unknown,
                SourceLabel = source.DisplayName,
                RemoteSourceId = source.Id,
                SiteIdentity = (source as AdofaiToolsSource)?.SiteIdentity,
                HasInstallFile = hasFile,
                RemoteSlug = remoteMod.Slug,
                Message = Describe(source.DisplayName, target, relation),
            };

            results.Add(result);
        }

        return results;
    }

    /// <summary>同一目标优先采信完整历史。不同目标只能在同一个来源内比较时间，不能比较跨站上传时间。</summary>
    internal static UpdateCheckResult Best(UpdateCheckResult a, UpdateCheckResult b)
    {
        if (VersionScheme.Identical(a.RemoteVersion, b.RemoteVersion))
        {
            var first = VersionScheme.FromHistory(a.LocalVersion, a.RemoteVersion, a.History);
            var second = VersionScheme.FromHistory(b.LocalVersion, b.RemoteVersion, b.History);
            if (first == VersionRelation.RemoteOlder) return a;
            if (second == VersionRelation.RemoteOlder) return b;
            if (first == VersionRelation.RemoteNewer) return a;
            if (second == VersionRelation.RemoteNewer) return b;
            if (a.UpdateAvailable == b.UpdateAvailable && a.VersionSchemeMismatch == b.VersionSchemeMismatch) return a;
        }
        if (a.UpdateAvailable != b.UpdateAvailable)
        {
            return a.UpdateAvailable ? a : b;
        }

        if (!a.UpdateAvailable) return a.VersionSchemeMismatch && !b.VersionSchemeMismatch ? b : a;
        var relation = VersionScheme.FromHistory(a.RemoteVersion, b.RemoteVersion, a.History)
            ?? VersionScheme.FromHistory(a.RemoteVersion, b.RemoteVersion, b.History);
        if (relation is null)
        {
            // 跨站无共同历史时，仅在两个方向都能确定先后时按版本号选取。
            if (VersionScheme.Evaluate(b.RemoteVersion, a.RemoteVersion) != VersionRelation.RemoteOlder) return a;
            relation = VersionScheme.Evaluate(a.RemoteVersion, b.RemoteVersion);
        }
        return relation == VersionRelation.RemoteNewer ? b : a;
    }

    /// <summary>把"已安装 mod"转成资源站侧的检查结果（没有匹配则为 null）。</summary>
    private async Task<UpdateCheckResult?> BuildSiteResultAsync(
        InstalledMod mod, CancellationToken ct,
        IReadOnlyDictionary<string, List<SiteModMatch>>? siteMap = null)
    {
        if (FindSiteMod(mod, siteMap ?? _siteMap) is not { } site)
        {
            return null;
        }

        IReadOnlyList<VersionStamp>? history = null;
        var hasFile = true;
        if (VersionScheme.NeedsHistory(mod.Version, site.Version) && AppServices.CreateApiClient() is { } client
            && client.SiteIdentity == site.SiteIdentity)
        {
            var detail = await LoadHistoryAsync(token => client.GetModDetailAsync(site.ResourceType, site.Slug, token), ct);
            if (detail is not null)
            {
                history = SiteVersionPolicy.History(detail);
                hasFile = detail.FindVersion(site.Version)?.PreferredFile != null;
            }
        }
        var relation = VersionScheme.Evaluate(mod.Version, site.Version, history);
        return new UpdateCheckResult
        {
            Success = true,
            UpdateAvailable = relation == VersionRelation.RemoteNewer,
            LocalVersion = mod.Version,
            RemoteVersion = site.Version,
            SiteSlug = site.Slug,
            SiteIdentity = site.SiteIdentity,
            HasInstallFile = hasFile,
            SiteResourceType = site.ResourceType,
            SourceLabel = AppServices.SiteDisplayName,
            History = history,
            VersionSchemeMismatch = relation == VersionRelation.Unknown,
            Message = Describe(AppServices.SiteDisplayName, site.Version, relation),
        };
    }

    internal static async Task<T?> LoadHistoryAsync<T>(Func<CancellationToken, Task<T>> fetch, CancellationToken ct) where T : class?
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var result = await fetch(ct);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            AppPaths.AppendDebugLog($"[check] 版本历史不可用：{ex.Message}");
            return null;
        }
    }

    private static string Describe(string source, string remote, VersionRelation relation) => relation switch
    {
        VersionRelation.RemoteNewer => $"{source} 有新版 {remote}",
        VersionRelation.RemoteOlder => $"本地版本比 {source} 的 {remote} 更新",
        VersionRelation.Same => $"已是最新（{remote}）",
        _ => $"{source} 为 {remote}，版本不同，无法判断先后",
    };

    /// <summary>合并所有来源。其他站点能确认是旧版时，不能仅靠版本号猜测或回退下载该版本。</summary>
    internal static UpdateCheckResult Merge(
        InstalledMod mod,
        UpdateCheckResult? site,
        IReadOnlyList<UpdateCheckResult> remote,
        UpdateCheckResult? gitHub,
        string? gitHubNote,
        string? preferredSource = null)
    {
        var candidates = new List<UpdateCheckResult>();
        if (site is not null) candidates.Add(site);
        candidates.AddRange(remote);
        if (gitHub is not null) candidates.Add(gitHub);
        if (candidates.Count > 0)
        {
            var eligible = candidates.Where(c => !c.UpdateAvailable || !candidates.Any(other =>
                VersionScheme.FromHistory(mod.Version, c.RemoteVersion, other.History) == VersionRelation.RemoteOlder)).ToList();
            if (eligible.Count == 0) return new UpdateCheckResult
            {
                Success = true, LocalVersion = mod.Version, RemoteVersion = candidates[0].RemoteVersion,
                SourceLabel = candidates[0].SourceLabel, VersionSchemeMismatch = true,
                Message = "各来源的版本历史冲突，无法判断先后。",
            };
            var main = eligible.Aggregate(Best);
            // 无可用文件的版本仍参与历史判断，不能让下载偏好或缺包改变目标版本。
            var target = main;
            bool Downloadable(UpdateCheckResult c) => c.Success && c.HasInstallFile &&
                (c == gitHub ? ExternalLinks.IsHttpUrl(c.DownloadUrl) : c == site
                    ? !string.IsNullOrWhiteSpace(c.SiteSlug)
                    : !string.IsNullOrWhiteSpace(c.RemoteSourceId) && !string.IsNullOrWhiteSpace(c.RemoteSlug));
            var copies = eligible.Where(c => target.UpdateAvailable && (c.UpdateAvailable || c.VersionSchemeMismatch)
                && Downloadable(c) && VersionScheme.Identical(c.RemoteVersion, target.RemoteVersion)).ToList();
            if (main.UpdateAvailable && copies.Count > 0)
            {
                main = copies.FirstOrDefault(c => preferredSource != null && preferredSource ==
                    (c == site ? RemoteSources.SiteId : c == gitHub ? RemoteSources.RepositoryId : c.RemoteSourceId))
                    ?? (copies.Contains(main) ? main : copies[0]);
            }
            else if (main.UpdateAvailable)
                return new UpdateCheckResult
                {
                    Success = true, LocalVersion = mod.Version, RemoteVersion = main.RemoteVersion,
                    HasInstallFile = false, SourceLabel = main.SourceLabel, History = main.History,
                    RemoteSourceId = main.RemoteSourceId,
                    Message = $"{main.RemoteVersion} 暂无可用的 UMM 下载入口，请刷新或到原站查看。",
                };
            var other = main == gitHub ? eligible.FirstOrDefault(c => c != gitHub) : gitHub;
            var note = other is null || !eligible.Contains(other) || VersionScheme.Identical(main.RemoteVersion, other.RemoteVersion)
                ? gitHubNote : $"{other.SourceLabel} {other.RemoteVersion}";
            var fallback = main == gitHub && site is { UpdateAvailable: true } && eligible.Contains(site) && Downloadable(site) ? site : null;
            copies.Remove(main);
            // 保留既有 GitHub 下载失败时的站点回退，优先尝试同版副本。
            if (fallback != null && !copies.Contains(fallback)) copies.Add(fallback);
            return Combine(main, fallback, note, copies, target);
        }

        if (gitHubNote is not null)
        {
            return new UpdateCheckResult
            {
                Success = false,
                LocalVersion = mod.Version,
                Message = "无法检查更新源（网络不通或更新源不可用）。",
            };
        }

        return new UpdateCheckResult
        {
            Success = true,
            UpdateAvailable = false,
            LocalVersion = mod.Version,
            Message = "该 mod 没有可用的更新源（可点「绑定 GitHub」手动指定）。",
        };
    }

    /// <summary>
    /// 以 main 为主结果，并保留资源站信息作为下载兜底
    /// （主来源是 GitHub 时，只有资源站那边确实有更新才值得兜底）。
    /// </summary>
    internal static UpdateCheckResult Combine(UpdateCheckResult main, UpdateCheckResult? other, string? note,
        IReadOnlyList<UpdateCheckResult>? alternatives = null, UpdateCheckResult? target = null)
    {
        target ??= main;
        var fallback = main.SiteSlug is not null
            ? main
            : other is { UpdateAvailable: true, SiteSlug: not null }
                ? other
                : null;

        return new UpdateCheckResult
        {
            Success = main.Success,
            UpdateAvailable = target.UpdateAvailable,
            LocalVersion = main.LocalVersion,
            RemoteVersion = main.RemoteVersion,
            DownloadUrl = main.DownloadUrl,
            FileName = main.FileName,
            SourceLabel = main.SourceLabel,
            Message = target.UpdateAvailable && main != target ? $"{main.SourceLabel} 有新版 {main.RemoteVersion}" : main.Message,
            SecondaryNote = note,
            VersionSchemeMismatch = target.VersionSchemeMismatch,
            History = target.History,
            RemoteSourceId = main.RemoteSourceId,
            RemoteSlug = main.RemoteSlug,
            SiteSlug = fallback?.SiteSlug,
            SiteResourceType = fallback?.SiteResourceType,
            SiteVersion = fallback?.RemoteVersion,
            SiteIdentity = main.SiteIdentity ?? fallback?.SiteIdentity,
            Alternatives = alternatives ?? [],
        };
    }

    private static AdofaiToolsClient? BuildSiteClient() => AppServices.CreateApiClient();

    /// <summary>
    /// 拉取资源站全部 mod，建立 "UMM Id / 显示名 → 站点条目" 的映射。
    /// 一次拉 100 条（接口上限），翻页取完。
    /// </summary>
    private static async Task<Dictionary<string, List<SiteModMatch>>?> TryFetchSiteVersionsAsync(
        AdofaiToolsClient client,
        CancellationToken ct)
    {
        try
        {
            var map = new Dictionary<string, List<SiteModMatch>>(StringComparer.OrdinalIgnoreCase);
            const int pageSize = 100;

            // 翻页上限：站点如果忽略 page 参数（或 pageSize 返回 0），原来的条件永远不成立，会无限请求
            for (var page = 1; page <= 50; page++)
            {
                var result = await client.GetModsAsync(page, pageSize, null, null, null, "updated", null, ct);

                foreach (var item in result.Items)
                {
                    var version = item.LatestVersion?.VersionId;

                    // 列表接口只给最新版本号。LevelLibrary 新发资源包时最新版本号可能是 00 开头的资源包，
                    // 此时查一次详情，改用其中最新的 Mod 本体版本，避免把资源包当成 Mod 更新。
                    if (SiteVersionPolicy.IsResourcePack(item.Slug, item.ResourceType, version))
                    {
                        try
                        {
                            var detail = await client.GetModDetailAsync(item.ResourceType ?? "MOD", item.Slug, ct);
                            version = SiteVersionPolicy.EffectiveLatestVersionId(detail);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            AppPaths.AppendDebugLog($"[check] 解析 {item.Slug} 的 Mod 版本失败：{ex.Message}");
                            version = null;
                        }
                    }

                    if (string.IsNullOrWhiteSpace(version))
                    {
                        continue;
                    }

                    var match = new SiteModMatch(
                        version,
                        item.Slug,
                        item.ResourceType ?? "MOD",
                        item.IconUrl,
                        item.DisplayName,
                        client.SiteIdentity,
                        AppServices.InstallMap.GetUmmId(client.InstallKey(item.Id)));

                    // 多个键都登记，尽量抗"站长改名"：
                    // 显示名、slug、以及规范化之后的形式（去掉括号说明和标点）
                    string[] keys = !string.IsNullOrWhiteSpace(match.InstalledId) ? [match.InstalledId] :
                        [item.DisplayName, item.Slug, NormalizeName(item.DisplayName), NormalizeName(item.Slug)];
                    foreach (var key in keys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
                        list.Add(match);
                    }
                }

                var effectivePageSize = result.PageSize > 0 ? result.PageSize : pageSize;
                if (result.Items.Count == 0 || page * effectivePageSize >= result.Total)
                {
                    break;
                }
            }

            return map;
        }
        catch (AdofaiToolsException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void Recount()
    {
        lock (_resultsLock)
        {
            UpdatableCount = _results.Values.Count(r => r.Success && r.UpdateAvailable);
        }
    }
}
