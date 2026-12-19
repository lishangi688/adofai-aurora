using AdofaiModManager.Models;

namespace AdofaiModManager.Services;

/// <summary>以当前目录的扫描结果为准，历史安装映射只用于识别 UMM ID。</summary>
public sealed class FavoriteInstallIndex
{
    private readonly HashSet<string> _ids = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

    public FavoriteInstallIndex(IEnumerable<InstalledMod> mods)
    {
        foreach (var mod in mods)
        {
            _ids.Add(mod.Id);
            _names.Add(UpdateCenter.NormalizeName(mod.Id));
            _names.Add(UpdateCenter.NormalizeName(mod.DisplayName));
        }
        _names.Remove(string.Empty);
    }

    public bool Contains(FavoriteMod favorite, string? mappedId)
    {
        if (!string.IsNullOrWhiteSpace(mappedId)) return _ids.Contains(mappedId);
        return _ids.Contains(favorite.Slug) || _ids.Contains(favorite.DisplayName)
            || _names.Contains(UpdateCenter.NormalizeName(favorite.DisplayName));
    }
}
