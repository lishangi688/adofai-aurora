using System.IO;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using AdofaiModManager.Models;

namespace AdofaiModManager.Services;

internal enum LocalPackageKind { Invalid, Mod, Kernel }

/// <summary>
/// 用户拖入或选择的本地 ZIP。只读取清单和程序集元数据，不解压、不加载其中的程序。
/// 按内容识别，不看压缩包文件名（下载时可能被改名）。
/// </summary>
internal sealed record LocalPackage(string Path, LocalPackageKind Kind, string Id, string Name, string? Version, string? Error = null, long Size = 0)
{
    // 官方的 UnityModManager.dll 约 200 KB。上限用于避免异常压缩包占满内存。
    private const long MaxAssemblyBytes = 16 * 1024 * 1024;

    internal string FileName => System.IO.Path.GetFileName(Path);

    internal string Label => string.IsNullOrWhiteSpace(Version) ? Name : $"{Name} {Version}";

    /// <summary>
    /// 能确定比其它文件都新的那一个；版本写法无法比较先后（例如 2.1.2 与 2.1.2_hotfix1）时返回 null，由用户选择。
    /// </summary>
    internal static LocalPackage? Newest(IReadOnlyList<LocalPackage> packages) => packages.FirstOrDefault(p =>
        packages.All(other => ReferenceEquals(p, other) || VersionScheme.IsRemoteNewer(other.Version, p.Version)));

    internal static LocalPackage Inspect(string path)
    {
        // 大小在这里一并读出，之后文件被移走也不影响选择窗口
        var package = InspectCore(path);
        try { return package with { Size = new FileInfo(path).Length }; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return package; }
    }

    private static LocalPackage InspectCore(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);

            // 有 Info.json 就是 Mod：个别 Mod 可能附带加载器文件，不能因此当成 UMM 部署
            if (ModService.FindInfoEntry(archive) is { } entry)
            {
                using var stream = entry.Open();
                var info = JsonSerializer.Deserialize<ModInfoJson>(stream, ModService.JsonOptions);
                return string.IsNullOrWhiteSpace(info?.Id)
                    ? Invalid(path, "Info.json 无效或缺少 Id 字段。")
                    : new(path, LocalPackageKind.Mod, info.Id,
                        string.IsNullOrWhiteSpace(info.DisplayName) ? info.Id : info.DisplayName, info.Version);
            }

            if (ReadKernelVersion(archive) is { } version)
                return new(path, LocalPackageKind.Kernel, "UnityModManager", "UnityModManager", version);

            // NeoUMM 也能直接加载文件夹形式的 MelonLoader / BepInEx Mod（没有 Info.json）。
            if (ModService.InspectExternalZip(archive, System.IO.Path.GetFileNameWithoutExtension(path)) is { } external)
                return new(path, LocalPackageKind.Mod, external.Id, external.Id, external.Version);

            return Invalid(path, "不是支持格式的 Mod（没有 Info.json / 主 DLL），也不是 UnityModManager 压缩包。");
        }
        catch (InvalidDataException) { return Invalid(path, "压缩包已损坏或不是 ZIP 格式。"); }
        catch (JsonException) { return Invalid(path, "Info.json 格式有误。"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Invalid(path, $"无法读取：{ex.Message}");
        }
    }

    private static LocalPackage Invalid(string path, string error) =>
        new(path, LocalPackageKind.Invalid, "", System.IO.Path.GetFileName(path), null, error);

    /// <summary>同一目录下有 UnityModManager.dll 和注入组件，且程序集名正确，才算 UMM。返回三段或四段版本号。</summary>
    private static string? ReadKernelVersion(ZipArchive archive)
    {
        var names = archive.Entries.Select(e => e.FullName.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        const string dll = "UnityModManager.dll";
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (!name.Equals(dll, StringComparison.OrdinalIgnoreCase) &&
                !name.EndsWith("/" + dll, StringComparison.OrdinalIgnoreCase)) continue;
            var folder = name[..^dll.Length];
            if (!names.Contains(folder + "winhttp_x64.dll") && !names.Contains(folder + "winhttp_x86.dll")) continue;
            if (entry.Length is 0 or > MaxAssemblyBytes) continue;

            using var buffer = new MemoryStream();
            using (var stream = entry.Open()) stream.CopyTo(buffer);
            buffer.Position = 0;
            try
            {
                using var pe = new PEReader(buffer);
                if (!pe.HasMetadata) continue;
                var metadata = pe.GetMetadataReader();
                if (!metadata.IsAssembly) continue;
                var assembly = metadata.GetAssemblyDefinition();
                if (metadata.GetString(assembly.Name) == "UnityModManager")
                    return KernelService.ToDisplayVersion(assembly.Version.ToString());
            }
            catch (BadImageFormatException) { /* 不是有效程序集 */ }
        }
        return null;
    }
}
