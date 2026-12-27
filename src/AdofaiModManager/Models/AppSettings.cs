namespace AdofaiModManager.Models;

/// <summary>
/// 用户配置，保存在 %AppData%\AdofaiModManager\settings.json
/// </summary>
public sealed class AppSettings
{
    /// <summary>游戏安装目录（含 A Dance of Fire and Ice.exe）</summary>
    public string? GamePath { get; set; }
    public List<GameInstance> GameInstances { get; set; } = [];
    public string? ActiveInstanceId { get; set; }

    /// <summary>资源站接口地址</summary>
    public string ApiBaseUrl { get; set; } = "https://www.adofaitools.top";

    /// <summary>用户自己的 API key（优先于内置公共 key；留空则默认站点使用内置 key）</summary>
    public string? ApiKey { get; set; }

    /// <summary>默认站点的显示名（留空则按地址自动判断：adofaitools → ADOFAITools，其它用域名）</summary>
    public string? SiteName { get; set; }

    /// <summary>自定义站点：显示名（留空用「自定义站点」）</summary>
    public string? CustomSiteName { get; set; }

    /// <summary>自定义站点：接口地址（留空 = 不启用这个来源）</summary>
    public string? CustomSiteUrl { get; set; }

    /// <summary>自定义站点：API key（可留空，看站点是否要求鉴权）</summary>
    public string? CustomSiteApiKey { get; set; }

    /// <summary>更改站点访问配置时重新生成，隔离旧客户端的目录快照。与凭据无关。</summary>
    public string? SiteCacheScope { get; set; }

    /// <summary>主题：System（跟随系统） / Light / Dark</summary>
    public string Theme { get; set; } = "System";

    /// <summary>手动指定的游戏版本（留空则自动检测）</summary>
    public string? GameVersionOverride { get; set; }

    /// <summary>是否已完成首次使用向导</summary>
    public bool HasCompletedSetup { get; set; }

    /// <summary>打开软件时检查更新</summary>
    public bool CheckUpdatesOnStartup { get; set; } = true;

    /// <summary>Aurora 自身更新：两站提供相同版本时优先 GitHub，默认优先 ADOFAITools。</summary>
    public bool PreferGitHubForAppUpdates { get; set; }

    /// <summary>Mod 下载偏好；留空沿用自动选择。仅在多个来源都有目标版本时生效。</summary>
    public string? PreferredModSource { get; set; }

    /// <summary>
    /// 用户选择「忽略此版本」的 Aurora 版本号。
    /// 记下来后，同一个版本不再重复提示（换了新版本还会提示）。
    /// </summary>
    public string? SkippedAppVersion { get; set; }

    /// <summary>
    /// 用户选择「忽略此版本」的 UMM 内核版本号。
    /// 内置内核升到更高版本后会重新提示。
    /// </summary>
    public string? SkippedKernelVersion { get; set; }

    /// <summary>
    /// 检查更新时是否同时查询 GitHub。
    ///
    /// 开启（默认）：GitHub 更新通常比资源站快，能第一时间看到作者的新版；
    ///   但国内访问 GitHub 不稳定，连不上时会自动忽略、只用资源站的结果。
    /// 关闭：只查资源站，检查更快更安静（适合网络环境差的情况）。
    /// </summary>
    public bool CheckGitHubUpdates { get; set; } = true;

    /// <summary>
    /// 是否记录诊断日志（默认开）。
    ///
    /// 日志写在本机用户目录（%LocalAppData%\AdofaiModManager\logs），单文件封顶 2 MB、
    /// 超了自动轮转，并会对 API key / 签名参数做脱敏。关掉后只保留崩溃日志。
    /// </summary>
    public bool DiagnosticLogging { get; set; } = true;

    /// <summary>
    /// 被用户关掉的 mod 来源（存来源 Id；默认站点用 "site"）。
    /// 关掉的来源不会出现在「在线 Mod」的来源列表里，更新检查也会跳过它。
    /// 至少会保留一个来源可用。
    /// </summary>
    public List<string> DisabledSources { get; set; } = [];

    /// <summary>
    /// 用户更新某个 mod 时选择过的文件变体（mod Id → 去掉版本号后的文件名）。
    /// 下次同一 mod 有新版本时，如果文件列表里还能匹配到这个变体，就默认选中它，
    /// 避免 AETC 这类「基础包 / 完整包」每次更新都要重新选。
    /// </summary>
    public Dictionary<string, string> ModFileChoices { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
