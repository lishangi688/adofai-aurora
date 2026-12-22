using AdofaiModManager.Services;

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
        && versionId.Trim().StartsWith("00", StringComparison.Ordinal);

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

        var declared = detail.LatestVersion?.VersionId?.Trim();
        var modVersions = versions
            .Where(v => !IsResourcePack(detail, v))
            .OrderByDescending(v => IsDeclaredLatest(v, declared))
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
        if (IsLevelLibrary(detail.Slug, detail.ResourceType))
        {
            return OrderForDisplay(detail).FirstOrDefault(v => !IsResourcePack(detail, v));
        }

        var declared = detail.LatestVersion?.VersionId;
        if (!string.IsNullOrWhiteSpace(declared))
        {
            return detail.Versions.FirstOrDefault(v =>
                string.Equals(v.VersionId, declared, StringComparison.OrdinalIgnoreCase));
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

    /// <summary>
    /// 判断本地版本是否落后。LevelLibrary 有详情时按站点版本列表做身份判断，
    /// 避免 3.4-169 与 3.4-170 被普通数字分段当成相同版本。
    /// </summary>
    public static bool IsRemoteNewer(string? local, string? remote, ModDetail? detail = null)
    {
        if (string.IsNullOrWhiteSpace(local) || string.IsNullOrWhiteSpace(remote)) return false;
        if (detail is null || !IsLevelLibrary(detail.Slug, detail.ResourceType))
        {
            return VersionScheme.IsRemoteNewer(local, remote);
        }

        var effective = EffectiveLatestVersionId(detail);
        if (string.IsNullOrWhiteSpace(effective)) return false;
        var target = UpdateCenter.NormalizeName(local);
        if (target.Length > 0)
        {
            var matched = detail.Versions
                .Where(v => !string.IsNullOrWhiteSpace(v.VersionId))
                .Select(v => UpdateCenter.NormalizeName(v.VersionId))
                .Where(id => id == target)
                .ToList();
            if (matched.Count > 0)
            {
                return matched.Any(id => !string.Equals(id, UpdateCenter.NormalizeName(effective), StringComparison.Ordinal));
            }
        }

        return VersionScheme.IsRemoteNewer(local, effective);
    }

    private static int IsDeclaredLatest(ModVersion version, string? declared) =>
        !string.IsNullOrWhiteSpace(declared)
        && string.Equals(version.VersionId?.Trim(), declared, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
}
