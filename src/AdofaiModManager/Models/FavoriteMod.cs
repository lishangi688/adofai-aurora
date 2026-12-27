using System.ComponentModel;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace AdofaiModManager.Models;

/// <summary>收藏的（在线）mod。</summary>
public sealed class FavoriteMod : INotifyPropertyChanged
{
    private ImageSource? _iconSource;

    public string SiteId { get; set; } = string.Empty;

    /// <summary>来源标识（adofaitools / tuf / modlist）；旧数据默认按资源站处理。</summary>
    public string SourceId { get; set; } = "adofaitools";

    /// <summary>可配置来源的接口身份。旧自定义收藏缺失此值时需要重新收藏。</summary>
    public string? SiteIdentity { get; set; }

    internal bool MatchesSource(string? sourceId, string? identity) => SourceId switch
    {
        "custom" => sourceId == "custom" && SiteIdentity != null && SiteIdentity == identity,
        "adofaitools" or "site" or null or "" => sourceId == null &&
            (SiteIdentity ?? Services.AdofaiToolsClient.OfficialIdentity) == identity,
        _ => sourceId != null && SourceId.Equals(sourceId, StringComparison.OrdinalIgnoreCase),
    };

    public string? ResourceType { get; set; }

    public string Slug { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string? Summary { get; set; }

    public string? IconUrl { get; set; }

    public string? AuthorsLabel { get; set; }

    public string? VersionLabel { get; set; }
    public string? FileId { get; set; }

    public string? HomepageUrl { get; set; }

    public string? SourceUrl { get; set; }

    public DateTime AddedAt { get; set; } = DateTime.Now;

    // 属于当前游戏目录，不写入收藏文件。null 表示尚未确认安装状态。
    [JsonIgnore]
    public bool? IsInstalled
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(IsInstalled)));
            PropertyChanged?.Invoke(this, new(nameof(CanInstall)));
            PropertyChanged?.Invoke(this, new(nameof(InstallLabel)));
        }
    }

    [JsonIgnore] public bool CanInstall => IsInstalled == false;
    [JsonIgnore] public string InstallLabel => IsInstalled switch { true => "已安装", false => "安装", null => "待确认" };

    [JsonIgnore]
    public string Initial =>
        string.IsNullOrWhiteSpace(DisplayName) ? "?" : DisplayName.Trim()[..1].ToUpperInvariant();

    [JsonIgnore]
    public string Subtitle => string.IsNullOrWhiteSpace(VersionLabel)
        ? (AuthorsLabel ?? string.Empty)
        : $"{VersionLabel}  ·  {AuthorsLabel}";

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
