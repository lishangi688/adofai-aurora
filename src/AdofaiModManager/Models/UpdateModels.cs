using AdofaiModManager.Services.Sources;

namespace AdofaiModManager.Models;

public enum UpdateSourceKind
{
    None,
    RepositoryJson,
    GitHubRepo,
}

/// <summary>某个 mod 的更新来源。</summary>
public sealed class UpdateSource
{
    public UpdateSourceKind Kind { get; init; }

    public string? Url { get; init; }

    public string? Owner { get; init; }

    public string? Repo { get; init; }

    public bool IsManual { get; init; }

    public string Description => Kind switch
    {
        UpdateSourceKind.RepositoryJson => Url ?? string.Empty,
        UpdateSourceKind.GitHubRepo => $"GitHub：{Owner}/{Repo}",
        _ => "未设置",
    };
}

/// <summary>一次更新检查的结果。</summary>
public sealed class UpdateCheckResult
{
    public bool Success { get; init; }

    public string Message { get; init; } = string.Empty;

    public bool UpdateAvailable { get; init; }

    public string? LocalVersion { get; init; }

    public string? RemoteVersion { get; init; }

    public string? DownloadUrl { get; set; }

    public string? FileName { get; set; }

    /// <summary>来源标签：ADOFAITools / TUF / modlist / GitHub</summary>
    public string? SourceLabel { get; set; }

    /// <summary>资源站 mod 的标识（若更新来自资源站）</summary>
    public string? SiteSlug { get; set; }

    public string? SiteResourceType { get; set; }

    /// <summary>GitHub 发布更快时，资源站兜底包的版本可能低于 RemoteVersion。</summary>
    public string? SiteVersion { get; init; }

    /// <summary>第三方源标识（tuf / modlist）+ 该源上的 slug（若更新来自第三方源）</summary>
    public string? RemoteSourceId { get; set; }

    public string? RemoteSlug { get; set; }

    /// <summary>
    /// 次要来源的说明，例如「资源站 2.5.0」或「GitHub 连不上」。
    /// 用于让用户知道"另一个来源是什么情况"。
    /// </summary>
    public string? SecondaryNote { get; set; }

    internal IReadOnlyList<VersionStamp>? History { get; init; }
    internal bool HasInstallFile { get; init; } = true;
    internal string? SiteIdentity { get; init; }
    internal IReadOnlyList<UpdateCheckResult> Alternatives { get; init; } = [];

    /// <summary>版本不同，缺少足够的信息判断先后。</summary>
    public bool VersionSchemeMismatch { get; set; }

    /// <summary>是否同时存在可用于下载的资源站版本（GitHub 下载失败时兜底用）</summary>
    public bool HasSiteFallback => !string.IsNullOrWhiteSpace(SiteSlug);

    public string ShortStatus => !Success
        ? "检查失败"
        : !HasInstallFile ? Message : UpdateAvailable
            ? $"可更新 → {RemoteVersion}"
            : VersionSchemeMismatch ? "版本不同，无法判断先后" : "已是最新";
}
