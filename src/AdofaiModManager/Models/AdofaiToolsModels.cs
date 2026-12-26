using System.ComponentModel;
using System.Text.Json.Serialization;
using System.Windows.Media;
using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;

namespace AdofaiModManager.Models;

public sealed record ModDate(string Action, DateTime Time)
{
    public string Label => $"{Action} {Time.ToLocalTime():yyyy-MM-dd}";
    public string Tooltip => $"{Action}于 {Time.ToLocalTime():yyyy-MM-dd HH:mm:ss}（本地时间）";

    internal static ModDate? From(string action, DateTime? time) =>
        time is { Year: > 1 } value ? new(action, value) : null;
}

public sealed class ModListPage
{
    public List<ModListItem> Items { get; set; } = [];

    public int Total { get; set; }

    public int Page { get; set; }

    public int PageSize { get; set; }
}

public sealed class ModAuthor
{
    public string? Name { get; set; }

    public string? Username { get; set; }

    public string? Nickname { get; set; }

    public string? AvatarUrl { get; set; }
}

public sealed class ModLatestVersion
{
    public string Id { get; set; } = string.Empty;

    public string? VersionId { get; set; }

    public string? VersionType { get; set; }

    public string? DisplayName { get; set; }

    public DateTime? PublishedAt { get; set; }
}

public sealed class ModListItem : INotifyPropertyChanged
{
    private ImageSource? _iconSource;

    public string Id { get; set; } = string.Empty;

    public string? ResourceType { get; set; }

    public string Slug { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string? Summary { get; set; }

    public List<ModAuthor> Authors { get; set; } = [];

    public string? IconUrl { get; set; }

    public int DownloadCount { get; set; }

    public int FavoriteCount { get; set; }

    public int FollowerCount { get; set; }

    public int CommentCount { get; set; }

    public bool? Favorited { get; set; }

    public bool? Followed { get; set; }

    public ModLatestVersion? LatestVersion
    {
        get;
        set
        {
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(VersionLabel)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ListDate)));
        }
    }

    public DateTime? PublishedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }

    [JsonIgnore] public bool IsUploadDate { get; init; }
    [JsonIgnore] internal IReadOnlyList<VersionStamp>? History { get; init; }
    [JsonIgnore] internal bool HasInstallFile { get; init; } = true;
    [JsonIgnore] public ModDate? ListDate => ModDate.From("发布", LatestVersion?.PublishedAt)
        ?? ModDate.From(IsUploadDate ? "上传" : "更新", UpdatedAt);

    // ---- UI 辅助 ----
    [JsonIgnore]
    public string Initial => string.IsNullOrWhiteSpace(DisplayName) ? "?" : DisplayName.Trim()[..1].ToUpperInvariant();

    [JsonIgnore]
    public string AuthorsLabel => string.Join("、", Authors
        .Select(a => a.Name ?? a.Nickname ?? a.Username ?? string.Empty)
        .Where(s => s.Length > 0));

    [JsonIgnore]
    public string VersionLabel => string.IsNullOrWhiteSpace(LatestVersion?.VersionId)
        ? string.Empty
        : LatestVersion!.VersionId!;

    [JsonIgnore]
    public string DownloadsLabel => DownloadCount >= 10000
        ? $"{DownloadCount / 10000.0:0.#} 万"
        : DownloadCount.ToString();

    /// <summary>本地状态（已安装 / 可更新），由页面在加载后填入。</summary>
    [JsonIgnore]
    public string? LocalState
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LocalState)));
        }
    }

    /// <summary>图标（页面异步加载后填入）。</summary>
    [JsonIgnore]
    public ImageSource? IconSource
    {
        get => _iconSource;
        set
        {
            _iconSource = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IconSource)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class ModDetail
{
    public string Id { get; set; } = string.Empty;

    public string? ResourceType { get; set; }

    public string Slug { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string? Summary { get; set; }

    public List<ModAuthor> Authors { get; set; } = [];

    public string? IconUrl { get; set; }

    public int DownloadCount { get; set; }

    public int FavoriteCount { get; set; }

    public string? Description { get; set; }

    public string? Readme { get; set; }

    public string? License { get; set; }

    public string? SourceUrl { get; set; }

    public string? HomepageUrl { get; set; }

    public ModLatestVersion? LatestVersion { get; set; }

    public List<ModVersion> Versions { get; set; } = [];

    [JsonIgnore] internal bool AllowDefaultVersion { get; init; } = true;

    public string AuthorsLabel => string.Join("、", Authors
        .Select(a => a.Name ?? a.Nickname ?? a.Username ?? string.Empty)
        .Where(s => s.Length > 0));

    /// <summary>默认跟随作者标记的最新版；LevelLibrary 的资源包不会冒充 Mod 最新版。指定版本已下架时不能拿另一版的包冒充它。</summary>
    public ModVersion? FindVersion(string? versionId = null)
    {
        if (string.IsNullOrWhiteSpace(versionId))
        {
            if (!AllowDefaultVersion) return null;
            if (SiteVersionPolicy.IsLevelLibrary(Slug, ResourceType))
                return SiteVersionPolicy.PickDefaultVersion(this);
            versionId = LatestVersion?.VersionId;
        }

        if (!string.IsNullOrWhiteSpace(versionId))
            return VersionScheme.FindUnique(Versions, versionId, v => v.VersionId);

        // 部分旧条目只有站内记录 Id，两个标识都没有时才按站点返回顺序选择。
        return !string.IsNullOrWhiteSpace(LatestVersion?.Id)
            ? Versions.FirstOrDefault(v => v.Id == LatestVersion.Id)
            : Versions.FirstOrDefault();
    }

    [JsonIgnore] public ModVersionFile? PreferredFile => FindVersion()?.PreferredFile;
}

public sealed class ModVersion
{
    public string Id { get; set; } = string.Empty;

    public string? VersionId { get; set; }

    public string? VersionType { get; set; }

    public List<string> Tags { get; set; } = [];

    public string? Changelog { get; set; }

    public List<ModVersionFile> Files { get; set; } = [];

    public DateTime? PublishedAt { get; set; }

    [JsonIgnore] public DateTime? CreatedAt { get; init; }
    // 第三方来源在下载时解析 URL，不能用本站的 Files 集合推断是否有包。
    [JsonIgnore] internal bool? RemoteHasInstallFile { get; init; }
    [JsonIgnore] internal bool HasInstallFile => RemoteHasInstallFile ?? PreferredFile != null;
    [JsonIgnore] public ModDate? VersionDate => ModDate.From("发布", PublishedAt) ?? ModDate.From("创建", CreatedAt);

    // 有明确 UMM 标记的包优先。未声明加载器的老包仍会由安装流程校验清单。
    [JsonIgnore] public ModVersionFile? PreferredFile => Files.Where(f => f.CanInstall)
        .OrderByDescending(f => f.Loaders.Count > 0).FirstOrDefault();

    internal ModVersionFile? FindFile(string? fileId)
    {
        if (fileId == null) return PreferredFile;
        var matches = Files.Where(f => f.CanInstall && f.Id == fileId).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
}

public sealed class ModVersionFile
{
    public string Id { get; set; } = string.Empty;

    public string? Name { get; set; }

    public List<SupportedGame> SupportedGames { get; set; } = [];

    public List<string> Loaders { get; set; } = [];

    [JsonIgnore] public bool CanInstall => !string.IsNullOrWhiteSpace(Id)
        && !Services.Sources.ModLoaderHeuristics.LooksLikeMelonLoader(Name)
        && (Loaders.Count == 0 || Loaders.Any(l => string.Equals(l, "unitymodmanager", StringComparison.OrdinalIgnoreCase)
            || string.Equals(l, "umm", StringComparison.OrdinalIgnoreCase)));

    public long Size { get; set; }

    public string? MimeType { get; set; }

    public string? DownloadUrl { get; set; }

    /// <summary>服务端计算的 SHA256；旧条目可能为 null。</summary>
    public string? Sha256 { get; set; }

    public int DownloadCount { get; set; }

    public string SizeLabel => Size <= 0
        ? string.Empty
        : Size >= 1048576
            ? $"{Size / 1048576.0:0.#} MB"
            : $"{Size / 1024.0:0} KB";
}

public sealed class SupportedGame
{
    public string? Name { get; set; }

    public string? Version { get; set; }
}

public sealed class DownloadIntent
{
    public string Url { get; set; } = string.Empty;

    public string? SourceUrl { get; set; }

    public string? FileName { get; set; }
}
