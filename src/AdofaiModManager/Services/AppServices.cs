using System.IO;
using AdofaiModManager.Services.Sources;

namespace AdofaiModManager.Services;

/// <summary>
/// 极简的全局服务容器（后续会替换为正式依赖注入）。
/// </summary>
public static class AppServices
{
    public static SettingsService Settings { get; private set; } = null!;

    public static SteamGameLocator GameLocator { get; private set; } = null!;

    public static InstallMapService InstallMap { get; private set; } = null!;

    public static UpdateSourceStore UpdateSources { get; private set; } = null!;

    public static UpdateCenter Updates { get; private set; } = null!;
    internal static InstanceCatalog Instances { get; private set; } = null!;
    internal static event Action<UpdateCenter>? InstanceChanged;
    internal static bool InstanceBusy => CriticalWork.IsActive || CriticalWork.Exiting || _operations > 0;
    private static int _operations;
    internal const string ModBusyMessage = "另一个操作正在进行，请等待完成后再试。";

    // Mod 和 UMM 的安装、更新、卸载、回滚共用这一个排他许可。
    // 各页面在第一次 await 之前占用实例，直到下载、换源和安装全部结束。
    // ModService 仍独立保护后台写入；这里也覆盖尚未取得下载地址的时间窗口。
    internal static IDisposable? TryBeginModOperation()
    {
        if (CriticalWork.IsActive || CriticalWork.Exiting || Interlocked.CompareExchange(ref _operations, 1, 0) != 0)
            return null;
        return new InstanceLease();
    }

    // 仅供启动游戏使用：调用方先检查 InstanceBusy。写入 Mod 或 UMM 的操作要用上面的排他许可。
    internal static IDisposable HoldInstance()
    {
        Interlocked.Increment(ref _operations);
        return new InstanceLease();
    }
    private sealed class InstanceLease : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Interlocked.Decrement(ref _operations);
        }
    }

    internal static bool SelectDirectory(string text, out string error)
    {
        var path = SteamGameLocator.NormalizePath(text);
        error = "";
        if (InstanceBusy) error = "请等待当前操作完成后再切换目录。";
        else if (!InstanceCatalog.Valid(path)) error = "未找到游戏主程序，当前实例保持不变。";
        if (error.Length > 0) return false;
        var previous = Instances.Active;
        var item = Instances.Find(path) ?? Instances.Register(path);
        Instances.Activate(item);
        SaveInstance(item != previous);
        return true;
    }
    internal static void SaveInstance(bool changed)
    {
        Settings.Save();
        if (!changed) return;
        var previous = Updates;
        Updates = new UpdateCenter();
        InstanceChanged?.Invoke(previous);
    }

    public static FavoritesStore Favorites { get; private set; } = null!;

    internal static void AccessChanged()
    {
        // 旧请求即使稍后完成，也只能写回旧配置的缓存；断网时也不能读取旧账户的快照。
        Settings.Settings.SiteCacheScope = Guid.NewGuid().ToString("N");
        Settings.Save();
        Updates.SourcesChanged();
    }

    /// <summary>当前游戏版本：优先用户手动填写，否则尝试自动读取。</summary>
    public static string? GameVersion
    {
        get
        {
            var manual = Settings.Settings.GameVersionOverride;
            if (!string.IsNullOrWhiteSpace(manual))
            {
                return manual.Trim();
            }

            var path = Settings.Settings.GamePath;
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                return null;
            }

            return GameVersionReader.TryRead(path!);
        }
    }

    /// <summary>
    /// 界面上给默认站点起的名字：
    /// ① 用户填了「站点名称」就用它；② 地址判定是 adofaitools 就显示 ADOFAITools；
    /// ③ 其它地址显示它的域名；④ 没配置就返回 ADOFAITools。
    /// </summary>
    public static string SiteDisplayName
    {
        get
        {
            var settings = Settings.Settings;

            if (!string.IsNullOrWhiteSpace(settings.SiteName))
            {
                return settings.SiteName.Trim();
            }

            if (!string.IsNullOrWhiteSpace(settings.ApiBaseUrl)
                && Uri.TryCreate(settings.ApiBaseUrl, UriKind.Absolute, out var uri))
            {
                return uri.Host.Contains("adofaitools", StringComparison.OrdinalIgnoreCase)
                    ? "ADOFAITools"
                    : uri.Host;
            }

            return "ADOFAITools";
        }
    }

    /// <summary>
    /// 按当前设置创建资源站客户端。
    /// 优先级：用户自己填的 key &gt; 内置公共 key（仅默认站点）。
    /// 自定义站点不会拿到内置 key，避免把 ATL 的 key 发给别的站点。
    /// </summary>
    public static AdofaiToolsClient? CreateApiClient()
    {
        var settings = Settings.Settings;
        if (!ExternalLinks.IsHttpUrl(settings.ApiBaseUrl))
        {
            return null;
        }

        var key = settings.ApiKey;
        if (string.IsNullOrWhiteSpace(key) && IsAdofaiToolsHost(settings.ApiBaseUrl))
        {
            key = AppSecrets.AdofaiToolsApiKey;
        }

        return new AdofaiToolsClient(settings.ApiBaseUrl, key, settings.SiteCacheScope);
    }

    /// <summary>判断地址是不是 ADOFAI Tools（含 www），只有它才使用内置 key、才参与 Aurora 自身的更新。</summary>
    public static bool IsAdofaiToolsHost(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        return uri.Host.Equals("adofaitools.top", StringComparison.OrdinalIgnoreCase)
               || uri.Host.EndsWith(".adofaitools.top", StringComparison.OrdinalIgnoreCase);
    }

    public static void Initialize()
    {
        // 第三方源接口的磁盘缓存（和资源站共用同一套缓存目录与实现）
        SourceCache.DiskRead = (key, ttl) =>
            ApiCache.TryGet<string>(ApiCache.Key("src", key), ttl, out var cached) ? cached : null;
        SourceCache.DiskWrite = (key, body) => ApiCache.Set(ApiCache.Key("src", key), body);

        // modrift 一个版本可能有多个"按游戏版本分流"的文件，需要当前游戏版本来挑对的
        ModriftSource.GameVersionProvider = () => GameVersion;

        Settings = new SettingsService();
        Settings.Load();

        GameLocator = new SteamGameLocator();
        InstallMap = new InstallMapService();
        UpdateSources = new UpdateSourceStore();
        Updates = new UpdateCenter();
        Favorites = new FavoritesStore();

        var settings = Settings.Settings;
        // 空列表和空活动 ID 表示用户主动移除了最后一项。仅旧配置和首次使用自动查找。
        var migrate = settings.GameInstances is not { Count: > 0 } && settings.ActiveInstanceId != "";
        if (migrate && string.IsNullOrWhiteSpace(settings.GamePath)) settings.GamePath = GameLocator.FindBest();
        var steam = true;
        if (migrate)
        {
            var file = Path.Combine(AppPaths.DataDirectory, "launch-mode.txt");
            try { steam = !File.Exists(file) || File.ReadAllText(file) != "Direct"; }
            catch { /* 保留默认偏好 */ }
        }
        Instances = new InstanceCatalog(settings);
        Instances.Initialize(steam);
        if (migrate && Instances.Active != null) Settings.Save();
    }
}
