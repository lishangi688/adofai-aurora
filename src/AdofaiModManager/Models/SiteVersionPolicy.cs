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
    /// 默认安装版本。非 LevelLibrary 条目取原有排序的第一项；
    /// LevelLibrary 取排序后的第一个 Mod 本体，只有在没有 Mod 本体时才退回资源包。
    /// </summary>
    public static ModVersion? PickDefaultVersion(ModDetail detail)
    {
        var ordered = OrderForDisplay(detail);
        if (!IsLevelLibrary(detail.Slug, detail.ResourceType))
        {
            return ordered.FirstOrDefault();
        }

        return ordered.FirstOrDefault(v => !IsResourcePack(detail, v)) ?? ordered.FirstOrDefault();
    }

    /// <summary>用于更新判断和自动安装的有效最新版本 ID，不把 LevelLibrary 资源包当成 Mod 新版。</summary>
    public static string? EffectiveLatestVersionId(ModDetail detail) =>
        IsLevelLibrary(detail.Slug, detail.ResourceType)
            ? PickDefaultVersion(detail)?.VersionId
            : detail.LatestVersion?.VersionId;

    public static ModVersionFile? PreferredFile(ModDetail detail)
    {
        if (IsLevelLibrary(detail.Slug, detail.ResourceType))
        {
            return PreferredFileOf(PickDefaultVersion(detail));
        }

        foreach (var version in detail.Versions)
        {
            foreach (var file in version.Files)
            {
                if (file.Loaders.Any(l => l.Equals("unitymodmanager", StringComparison.OrdinalIgnoreCase)))
                {
                    return file;
                }
            }
        }

        return detail.Versions.FirstOrDefault()?.Files.FirstOrDefault();
    }

    private static ModVersionFile? PreferredFileOf(ModVersion? version) =>
        version?.Files.FirstOrDefault(f =>
            f.Loaders.Any(l => l.Equals("unitymodmanager", StringComparison.OrdinalIgnoreCase)))
        ?? version?.Files.FirstOrDefault();

    private static int IsDeclaredLatest(ModVersion version, string? declared) =>
        !string.IsNullOrWhiteSpace(declared)
        && string.Equals(version.VersionId?.Trim(), declared, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
}
