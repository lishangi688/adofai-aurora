using AdofaiModManager.Models;

namespace AdofaiModManager.Services;

/// <summary>以当前目录的扫描结果为准，历史安装映射只用于识别 UMM ID。</summary>
public sealed class FavoriteInstallIndex
{
    private readonly HashSet<string> _ids = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _normalized = new(StringComparer.OrdinalIgnoreCase);

    public FavoriteInstallIndex(IEnumerable<InstalledMod> mods)
    {
        foreach (var mod in mods)
        {
            _ids.Add(mod.Id);
            Add(_names, mod.Id, mod.Id);
            Add(_names, mod.DisplayName, mod.Id);
            Add(_normalized, UpdateCenter.NormalizeName(mod.Id), mod.Id);
            Add(_normalized, UpdateCenter.NormalizeName(mod.DisplayName), mod.Id);
        }

        static void Add(Dictionary<string, string?> map, string key, string id)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            if (!map.TryAdd(key, id) && !string.Equals(map[key], id, StringComparison.OrdinalIgnoreCase)) map[key] = null;
        }
    }

    // 同名的本地 Mod 仍应阻止从收藏重复安装，但无法确定版本时不显示更新角标。
    internal string? Resolve(string displayName, string? mappedId)
    {
        if (!string.IsNullOrWhiteSpace(mappedId)) return _ids.Contains(mappedId) ? mappedId : null;
        return _names.TryGetValue(displayName, out var id) ? id : _normalized.GetValueOrDefault(UpdateCenter.NormalizeName(displayName));
    }

    public bool Contains(FavoriteMod favorite, string? mappedId)
    {
        if (!string.IsNullOrWhiteSpace(mappedId)) return _ids.Contains(mappedId);
        return _ids.Contains(favorite.Slug) || _names.ContainsKey(favorite.DisplayName)
            || _normalized.ContainsKey(UpdateCenter.NormalizeName(favorite.DisplayName));
    }
}
