using System.IO;
using AdofaiModManager.Models;

namespace AdofaiModManager.Services;

internal sealed class InstanceCatalog(AppSettings settings)
{
    internal IReadOnlyList<GameInstance> Items => settings.GameInstances;
    internal GameInstance? Active => Items.FirstOrDefault(i => i.Id == settings.ActiveInstanceId);

    internal void Initialize(bool preferSteam)
    {
        settings.GameInstances ??= [];
        settings.GameInstances.RemoveAll(i => i == null || string.IsNullOrWhiteSpace(i.Path));
        if (Items.Count == 0 && !string.IsNullOrWhiteSpace(settings.GamePath))
        {
            settings.GameInstances.Add(new GameInstance { Name = "默认", Path = settings.GamePath,
                GameVersionOverride = settings.GameVersionOverride, PreferSteam = preferSteam });
        }
        if (Items.Count > 0) Activate(Active ?? Items[0]);
    }

    internal static bool Valid(string path) => Path.IsPathFullyQualified(path) &&
        File.Exists(Path.Combine(path, SteamGameLocator.GameExeName));

    private static string Identity(string path)
    {
        // 也处理上级目录为联接的情况，不修改用户保存的路径。
        try
        {
            var full = Path.GetFullPath(path);
            var current = Path.GetPathRoot(full)!;
            foreach (var segment in full[current.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                current = Directory.ResolveLinkTarget(current, true)?.FullName ?? current;
            }
            return current;
        }
        catch { return SteamGameLocator.NormalizePath(path); }
    }

    internal GameInstance? Find(string path)
    {
        var key = Identity(path);
        return Items.FirstOrDefault(i => string.Equals(Identity(i.Path), key, StringComparison.OrdinalIgnoreCase));
    }

    internal GameInstance Register(string path, GameInstance? relocate = null)
    {
        path = SteamGameLocator.NormalizePath(path);
        if (!Valid(path)) throw new InvalidOperationException("请选中包含 A Dance of Fire and Ice.exe 的游戏目录。");
        if (Find(path) is { } duplicate && duplicate != relocate)
            throw new InvalidOperationException($"该目录已登记为「{duplicate.Name}」。");
        var item = relocate ?? new GameInstance { Name = Path.GetFileName(path) };
        item.Path = path;
        if (relocate == null) settings.GameInstances.Add(item);
        if (Active == null || item == Active) Activate(item);
        return item;
    }

    internal void Activate(GameInstance item)
    {
        if (!Items.Contains(item)) throw new InvalidOperationException("该实例已移除。");
        settings.ActiveInstanceId = item.Id;
        settings.GamePath = item.Path;
        settings.GameVersionOverride = item.GameVersionOverride;
    }

    internal void Remove(GameInstance item)
    {
        var active = Active == item;
        settings.GameInstances.Remove(item);
        if (!active) return;
        if (Items.Count > 0) Activate(Items[0]);
        else
        {
            settings.ActiveInstanceId = "";
            settings.GamePath = settings.GameVersionOverride = null;
        }
    }
}
