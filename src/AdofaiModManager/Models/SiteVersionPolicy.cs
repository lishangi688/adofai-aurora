using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;

namespace AdofaiModManager.Models;

/// <summary>
/// 资源站版本列表的排序与默认选择规则。
///
/// LevelLibrary 把 Mod 本体和资源包发布在同一个条目的版本列表里，资源包版本号以 00 开头。
/// 资源包仍保留在下拉框中供手动选择，但不能在默认选择、排序或更新判断中冒充 Mod 的最新版本。
/// </summary>
public static class SiteVersionPolicy
{
    private const string LevelLibrarySlug = "mod-levellibrary";

    public static bool IsLevelLibrary(string? slug, string? resourceType) =>
        string.Equals((slug ?? string.Empty).Trim(), LevelLibrarySlug, StringComparison.OrdinalIgnoreCase)
        && (string.IsNullOrWhiteSpace(resourceType)
            || string.Equals(resourceType.Trim(), "MOD", StringComparison.OrdinalIgnoreCase));

    public static bool IsResourcePack(string? slug, string? resourceType, string? versionId) =>
        IsLevelLibrary(slug, resourceType)
        && !string.IsNullOrWhiteSpace(versionId)
        && VersionScheme.Identity(versionId).StartsWith("00", StringComparison.Ordinal);

    public static bool IsResourcePack(ModDetail detail, ModVersion version) =>
        IsResourcePack(detail.Slug, detail.ResourceType, version.VersionId);

    public static bool IsResourcePack(ModListItem item, string? versionId) =>
        IsResourcePack(item.Slug, item.ResourceType, versionId);

    /// <summary>界面版本下拉框的顺序；非 LevelLibrary 条目保持原有排序。</summary>
    public static IReadOnlyList<ModVersion> OrderForDisplay(ModDetail detail)
    {
        var comparer = Comparer<string>.Create(KernelService.CompareVersions);
        var versions = detail.Versions
            .Where(v => !string.IsNullOrWhiteSpace(v.VersionId))
            .ToList();

        if (!IsLevelLibrary(detail.Slug, detail.ResourceType))
        {
            return versions.OrderByDescending(v => v.VersionId!, comparer).ToList();
        }

        var declared = VersionScheme.FindUnique(versions, detail.LatestVersion?.VersionId, v => v.VersionId);
        var modVersions = versions
            .Where(v => !IsResourcePack(detail, v))
            .OrderByDescending(v => v == declared)
            .ThenByDescending(v => v.PublishedAt ?? DateTime.MinValue)
            .ThenByDescending(v => v.VersionId!, comparer)
            .ToList();
        var resourcePacks = versions
            .Where(v => IsResourcePack(detail, v))
            .OrderByDescending(v => v.PublishedAt ?? DateTime.MinValue)
            .ThenByDescending(v => v.VersionId!, comparer)
            .ToList();

        return [.. modVersions, .. resourcePacks];
    }

    /// <summary>
    /// 默认安装版本。非 LevelLibrary 条目沿用作者标记的最新版逻辑（与 FindVersion 一致）；
    /// LevelLibrary 只取 Mod 本体，没有本体时返回 null，不自动选择资源包。
    /// </summary>
    public static ModVersion? PickDefaultVersion(ModDetail detail)
    {
        if (!detail.AllowDefaultVersion) return null;
        if (IsLevelLibrary(detail.Slug, detail.ResourceType))
        {
            if (detail.LatestVersion?.VersionId is { } target && !string.IsNullOrWhiteSpace(target) &&
                !IsResourcePack(detail.Slug, detail.ResourceType, target))
                return VersionScheme.FindUnique(detail.Versions, target, v => v.VersionId);
            return OrderForDisplay(detail).FirstOrDefault(v => !IsResourcePack(detail, v));
        }

        var declared = detail.LatestVersion?.VersionId;
        if (!string.IsNullOrWhiteSpace(declared))
        {
            return VersionScheme.FindUnique(detail.Versions, declared, v => v.VersionId);
        }

        if (!string.IsNullOrWhiteSpace(detail.LatestVersion?.Id))
        {
            return detail.Versions.FirstOrDefault(v => v.Id == detail.LatestVersion.Id);
        }

        return detail.Versions.FirstOrDefault();
    }

    /// <summary>用于更新判断和自动安装的有效最新版本 ID，不把 LevelLibrary 资源包当成 Mod 新版。</summary>
    public static string? EffectiveLatestVersionId(ModDetail detail) =>
        IsLevelLibrary(detail.Slug, detail.ResourceType)
            ? PickDefaultVersion(detail)?.VersionId
            : detail.LatestVersion?.VersionId;

    internal static IReadOnlyList<VersionStamp> History(ModDetail detail) => detail.Versions
        .Where(v => !string.IsNullOrWhiteSpace(v.VersionId) && !IsResourcePack(detail, v))
        .Select(v => new VersionStamp(v.VersionId!, v.PublishedAt ?? v.CreatedAt)).ToArray();

    // 列表的有效期短于详情。旧详情不得把刚刷新的推荐目标换成另一个版本。
    internal static void UseListRecommendation(ModListItem item, ModDetail detail)
    {
        if (!detail.AllowDefaultVersion || string.IsNullOrWhiteSpace(item.LatestVersion?.VersionId) ||
            IsResourcePack(item, item.LatestVersion.VersionId)) return;
        detail.LatestVersion = item.LatestVersion;
    }

    public static bool IsRemoteNewer(string? local, string? remote, ModDetail? detail = null)
    {
        if (detail is null) return VersionScheme.IsRemoteNewer(local, remote);
        if (IsLevelLibrary(detail.Slug, detail.ResourceType)) remote = EffectiveLatestVersionId(detail);
        return VersionScheme.Evaluate(local, remote, History(detail)) == VersionRelation.RemoteNewer;
    }

}
