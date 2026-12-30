using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AdofaiModManager.Models;

namespace AdofaiModManager.Services;

/// <summary>
/// 本地 mod 管理：扫描 Mods 文件夹、安装本地 zip、卸载、启用/禁用。
/// </summary>
public sealed class ModService
{
    private static readonly HttpClient Http = CreateHttpClient();
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public string GamePath { get; }

    public string ModsPath { get; }

    public string LoaderPath { get; }

    private readonly LoaderService _loader;

    // UMM 和 NeoUMM 各自读写自己运行目录里的 Params.xml；NeoUMM 激活时不能改到旧 UMM 的那份。
    public UmmParamsService Params => new(NeoUmmActive
        ? Path.Combine(GamePath, "UnityModManager", "Params.xml")
        : Path.Combine(LoaderPath, "Params.xml"));

    private bool NeoUmmActive => new NeoUmmService(_loader).Detect().Active;

    // 只有已安装页的「更新」绑定检查时的本地版本。用户仍可从在线页或 ZIP 主动换版。
    private InstalledMod? UpdateTarget { get; init; }
    private Func<bool>? IsCurrentUpdate { get; init; }

    internal ModService ForUpdate(InstalledMod mod, Func<bool> isCurrent) =>
        new(GamePath) { UpdateTarget = mod, IsCurrentUpdate = isCurrent };

    internal string? ValidateUpdate()
    {
        if (UpdateTarget is not { } mod) return null;
        try
        {
            if (IsCurrentUpdate?.Invoke() == true && ValidateInstalledMod(mod, checkVersion: true) == null) return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return "无法核对本地 Mod，请检查 Info.json 后重新检查更新。";
        }
        return "本地 Mod 或更新来源已变化，请重新检查更新。";
    }

    public ModService(string gamePath)
    {
        GamePath = gamePath;
        ModsPath = Path.Combine(gamePath, "Mods");

        var dataFolder = Path.GetFileNameWithoutExtension(SteamGameLocator.GameExeName) + "_Data";
        LoaderPath = Path.Combine(gamePath, dataFolder, "Managed", "UnityModManager");
        _loader = new LoaderService(gamePath);
    }

    /// <summary>是否已部署 UMM 的托管程序集。</summary>
    public bool IsLoaderInstalled =>
        Directory.Exists(LoaderPath) &&
        File.Exists(Path.Combine(LoaderPath, "UnityModManager.dll"));

    /// <summary>UMM 或 NeoUMM 任意一个加载器可用。</summary>
    public bool IsAnyLoaderInstalled => IsLoaderInstalled || NeoUmmActive;

    /// <summary>
    /// 安装过程中在 Mods 下用到的临时文件夹前缀（解压暂存 / 旧版本备份）。
    /// 以点开头、名字固定，扫描时会跳过，残留的也会被顺手清理掉。
    /// </summary>
    private const string TempFolderPrefix = ".aurora-";

    /// <summary>
    /// 全局互斥：同一时间只允许一个"改 Mods 目录 / Params.xml"的操作（安装、更新、卸载、启停）。
    ///
    /// 「已安装」「在线 Mod」「收藏」三个页面各有自己的忙碌标记，互相看不见；以前没出事
    /// 只是因为 InstallFromZip 碰巧总在 UI 线程上同步执行。这里不排队，直接拒绝第二个请求，
    /// 让用户看到明确的提示。静态的：每个页面都会 new 自己的 ModService。
    /// </summary>
    private static readonly SemaphoreSlim OperationGate = new(1, 1);

    private const string BusyMessage = "另一个 Mod 安装 / 更新 / 卸载操作正在进行，请等它完成后再试。";

    private static InstallResult RunExclusive(Func<InstallResult> operation)
    {
        if (!OperationGate.Wait(0))
        {
            return new InstallResult(false, BusyMessage);
        }

        try
        {
            return operation();
        }
        finally
        {
            OperationGate.Release();
        }
    }

    public IReadOnlyList<InstalledMod> Scan() => Scan(recover: true);

    internal IReadOnlyList<InstalledMod> Scan(bool recover)
    {
        var result = new List<InstalledMod>();

        if (!Directory.Exists(ModsPath))
        {
            return result;
        }

        // 清理 / 恢复临时目录要和安装互斥：安装进行中时 .aurora-new-* / .aurora-old-* 正在使用，
        // 这时清理会删掉正在合并的暂存目录，或者把刚挪开的旧版本"恢复"回去。
        // 拿不到锁就跳过这一次清理（列表照常扫描，下次再清）；用 Wait(0) 不会因为嵌套调用而死锁。
        if (recover && OperationGate.Wait(0))
        {
            try
            {
                // 软链接允许只读查看。只有确实有遗留目录时才需要枚举游戏进程。
                if (new DirectoryInfo(ModsPath).LinkTarget is null)
                {
                    CleanupTempFolders();
                }
            }
            finally
            {
                OperationGate.Release();
            }
        }

        // Params.xml 只读一次（原来每个 mod 都重新解析一遍整个文件）
        var enabledStates = Params.ReadAll();

        foreach (var dir in Directory.EnumerateDirectories(ModsPath))
        {
            if (IsTempFolder(dir))
            {
                continue;
            }

            try
            {
                var info = ReadManifest(dir);
                if (info is null || string.IsNullOrWhiteSpace(info.Id))
                {
                    // 没有 Info.json：按 NeoUMM 的规则识别为 MelonLoader / BepInEx Mod（主 DLL 可带 .disabled）。
                    if (DetectExternalMod(dir) is { } external)
                    {
                        result.Add(new InstalledMod
                        {
                            Id = external.Id,
                            DisplayName = external.DisplayName,
                            Version = external.Version,
                            FolderPath = dir,
                            FolderName = Path.GetFileName(dir),
                            IsEnabled = external.Enabled,
                            LoaderKind = external.Kind,
                            MainDll = external.MainDll,
                        });
                    }
                    continue;
                }

                result.Add(new InstalledMod
                {
                    Id = info.Id,
                    DisplayName = string.IsNullOrWhiteSpace(info.DisplayName) ? info.Id : info.DisplayName,
                    Version = info.Version,
                    Author = info.Author,
                    GameVersion = info.GameVersion,
                    ManagerVersion = info.ManagerVersion,
                    Requirements = info.Requirements,
                    HomePage = info.HomePage,
                    Repository = info.Repository,
                    FolderPath = dir,
                    FolderName = Path.GetFileName(dir),
                    IsEnabled = !enabledStates.TryGetValue(info.Id, out var enabled) || enabled,
                    LoaderKind = ModLoaderKind.Umm,
                });
            }
            catch
            {
                // 单个 mod 解析失败不影响其它 mod
            }
        }

        result.Sort((a, b) =>
            string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase));

        return result;
    }

    /// <summary>
    /// 安装一个 mod 压缩包。
    ///
    /// 流程刻意做成"先准备好新版本，再替换旧版本"：
    ///  ① 整包解压到 Mods 下的临时文件夹（包坏了 / 磁盘满了，旧版本毫发无损）；
    ///  ② 在临时文件夹里把旧版本的内容补进来（新包里有的文件以新包为准），合并成完整的新版本；
    ///  ③ 把旧版本文件夹整个改名挪开（文件被占用时这一步就会失败 → 原样还原，不会删出半个 mod）；
    ///  ④ 临时文件夹**一次改名**成正式文件夹，最后才删掉旧版本。
    ///
    /// ⚠ 正式文件夹只能靠④这一次改名出现，改名前在暂存目录里写入完成标记（.aurora-complete）。
    /// CleanupTempFolders 只有看到正式文件夹带着这个标记，才会删除旧版本备份；
    /// 没有标记的（例如 0.1.10～0.1.12.2 在正式目录里逐个复制、中途被强杀留下的半个目录）一律按"不确定完整"处理。
    ///
    /// expectedId：从「已安装」页更新某个 mod 时传入它的 Id。更新来源是按名字匹配的，
    /// 匹配错了会下到另一个 mod；包里的 Id 对不上就拒绝，不能装成别的东西。
    /// </summary>
    public InstallResult InstallFromZip(string zipPath, string? expectedId = null) =>
        RunExclusive(() => InstallFromZipCore(zipPath, expectedId));

    /// <summary>包里可能不止一个 Info.json（例如附带的示例 / 依赖），取层级最浅的那个。</summary>
    internal static ZipArchiveEntry? FindInfoEntry(ZipArchive archive) => archive.Entries
        .Where(e => NameOf(e).Equals("Info.json", StringComparison.OrdinalIgnoreCase))
        .OrderBy(e => Normalize(e.FullName).Count(c => c == '/'))
        .FirstOrDefault();

    private InstallResult InstallFromZipCore(string zipPath, string? expectedId)
    {
        if (!File.Exists(zipPath))
        {
            return new InstallResult(false, "文件不存在。");
        }

        if (SteamGameLocator.IsGameRunning())
        {
            return new InstallResult(false, SteamGameLocator.GameRunningMessage);
        }

        using var writeLease = LaunchGate.TryEnterWrite(out var gameRunning);
        if (writeLease is null)
        {
            return new InstallResult(false, gameRunning ? SteamGameLocator.GameRunningMessage : LaunchGate.StartingMessage);
        }
        using var criticalWork = CriticalWork.TryBegin("安装或更新 Mod");
        if (criticalWork is null) return new(false, CriticalWork.ExitMessage);

        string? staging = null;

        try
        {
            if (ValidateUpdate() is { } error) return new(false, error);
            ModInfoJson? info;

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                var infoEntry = FindInfoEntry(archive);

                if (infoEntry is null)
                {
                    return InstallExternalFromZipCore(zipPath, archive, UpdateTarget?.Id ?? expectedId);
                }

                using (var stream = infoEntry.Open())
                {
                    info = JsonSerializer.Deserialize<ModInfoJson>(stream, JsonOptions);
                }

                if (info is null || string.IsNullOrWhiteSpace(info.Id))
                {
                    return new InstallResult(false, "Info.json 无效或缺少 Id 字段。");
                }

                // Id 会被直接当成文件夹名：像 ".." 或 "C:\xxx" 这样的值会让安装（以及安装前的删除）
                // 跑到 Mods 外面去，必须拦下
                if (!IsSafeFolderName(info.Id))
                {
                    return new InstallResult(false, $"Info.json 里的 Id「{info.Id}」不能用作文件夹名，已拒绝安装。");
                }

                expectedId = UpdateTarget?.Id ?? expectedId;
                if (expectedId is not null && !string.Equals(info.Id, expectedId, StringComparison.OrdinalIgnoreCase))
                {
                    return new InstallResult(
                        false,
                        $"下载到的是「{info.DisplayName ?? info.Id}」（Id：{info.Id}），不是要更新的「{expectedId}」，已取消安装。"
                        + "这通常是更新来源匹配错了，可以点「绑定 GitHub」手动指定更新源。");
                }

                var infoPath = Normalize(infoEntry.FullName);
                var prefix = infoPath[..^"Info.json".Length];

                // ① 先完整解压到临时文件夹
                RejectLinkedFolder(ModsPath);
                Directory.CreateDirectory(ModsPath);
                // 在线安装可以先于第一次可写扫描。必须在放下新完成标记前恢复旧设置，
                // 否则下次扫描会把唯一的旧版本误认为是更新成功后遗留的备份。
                CleanupTempFolders();
                staging = Path.Combine(ModsPath, $"{TempFolderPrefix}new-{Guid.NewGuid():N}");
                Directory.CreateDirectory(staging);
                ExtractModFiles(archive, prefix, staging, infoEntry);
            }

            var targetDir = Path.Combine(ModsPath, info.Id);

            // 关键：**所有** Id 相同的旧文件夹都要替换掉。
            // 历史上用 UMM（或手动解压）装过的 mod，文件夹名可能不等于 Info.json 里的 Id
            //（例如文件夹叫 out、Creplay v2.15），如果只处理同名文件夹，
            // 更新后就会留下两份"名字一样、版本不同"的副本。
            var oldFolders = FindFoldersWithModId(info.Id);
            if (Directory.Exists(targetDir) &&
                !oldFolders.Contains(targetDir, SteamGameLocator.PathComparer))
            {
                return new InstallResult(false, $"目录 {targetDir} 已存在，但无法确认它属于「{info.Id}」。请检查 Info.json 或移开该目录后重试。");
            }

            // 软链接指向的可能是用户的开发目录。既不能把它当作普通目录递归合并，也不能替换掉这个链接。
            foreach (var folder in oldFolders)
            {
                RejectLinkedFolder(folder);
            }
            if (UpdateTarget is { } original && oldFolders.Any(folder =>
                !VersionScheme.SameLocalVersion(ReadManifest(folder)?.Version, original.Version)))
                return new(false, "存在不同版本的副本，请检查安装目录后重新检查更新。");

            // ② 覆盖安装：在临时文件夹里把旧版本的内容补进来。
            //    mod 常把自己的配置（各种 json / 子文件夹）写在自己的文件夹里，
            //    所以保留旧目录的全部内容，只用新包里带的文件覆盖。
            //    多份重复文件夹时，优先用"名字正好等于 Id"的那份作为基础。
            var baseFolder = oldFolders.FirstOrDefault(f =>
                                 string.Equals(f, targetDir, SteamGameLocator.PathComparison))
                             ?? oldFolders.FirstOrDefault();

            string? recoveryDir = null;
            var conflictCount = 0;
            if (baseFolder is not null && Directory.Exists(baseFolder))
            {
                // 旧目录可能有几十 GB 的 Workspace / 渲染缓存：硬链接进暂存目录，避免整份复制。
                // 只有文件系统不支持硬链接时才退回复制。
                string? ignoredRecovery = null;
                MergePreviousFiles(baseFolder, staging, ref ignoredRecovery, null, preserveConflicts: false);
            }

            // 其它重复文件夹里的独有文件也要合并；与基础/新包同名但内容不同的文件不能静默丢弃，
            // 统一保留到 .aurora-recovered-* 让用户确认。
            foreach (var folder in oldFolders)
            {
                if (baseFolder is not null &&
                    string.Equals(folder, baseFolder, SteamGameLocator.PathComparison))
                {
                    continue;
                }

                conflictCount += MergePreviousFiles(
                    folder, staging, ref recoveryDir, Path.GetFileName(folder), preserveConflicts: true);
            }

            // 完成标记：合并全部完成后才写，随整个目录一起改名就位。
            // CleanupTempFolders 只在正式目录带着这个标记时才删旧版本备份（见 RecoverOldBackup）
            File.Open(Path.Combine(staging, CompleteMarkerName), FileMode.CreateNew).Dispose();

            // 下载、解压和合并期间，其他程序仍可能修改本地文件。
            if (ValidateUpdate() is { } changed) return new(false, changed);
            if (UpdateTarget is { } target && (!oldFolders.Contains(target.FolderPath, SteamGameLocator.PathComparer) ||
                oldFolders.Any(folder => ReadManifest(folder) is not { } existing ||
                    !string.Equals(existing.Id, target.Id, StringComparison.OrdinalIgnoreCase) ||
                    !VersionScheme.SameLocalVersion(existing.Version, target.Version))))
                return new(false, "本地 Mod 已变化或存在不同版本的副本，请检查安装目录后重新检查更新。");

            // ③ 旧版本整个挪开（失败就还原，保证不会出现“删了一半”）
            var moved = new List<(string Original, string Backup)>();
            foreach (var folder in oldFolders)
            {
                var backup = Path.Combine(ModsPath, $"{TempFolderPrefix}old-{Guid.NewGuid():N}");
                try
                {
                    Directory.Move(folder, backup);
                    moved.Add((folder, backup));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Restore(moved);
                    return new InstallResult(
                        false,
                        $"旧版本的文件被占用，无法替换（{Path.GetFileName(folder)}）。请关闭游戏和打开着该文件夹的程序后重试。");
                }
            }

            // ④ 合并好的新版本一次改名就位（同一个文件夹内改名是原子的）
            try
            {
                Directory.Move(staging, targetDir);
                staging = null;
            }
            catch
            {
                // 改名失败时正式文件夹并没有被创建，直接还原旧版本即可
                Restore(moved);
                throw;
            }

            foreach (var (_, backup) in moved)
            {
                TryDeleteDirectory(backup);
            }

            var restored = oldFolders.Count > 1 ? $"（已合并 {oldFolders.Count - 1} 个重复文件夹）" : string.Empty;
            var recovered = recoveryDir is null
                ? string.Empty
                : $"；{conflictCount} 个冲突文件已保留到 Mods{Path.DirectorySeparatorChar}{Path.GetFileName(recoveryDir)}";
            return new InstallResult(
                true,
                $"已安装 {info.DisplayName ?? info.Id} {info.Version}。{restored}{recovered}",
                info.Id);
        }
        catch (InvalidDataException)
        {
            return new InstallResult(false, "安装失败：压缩包已损坏或不是 zip 格式。");
        }
        catch (Exception ex)
        {
            return new InstallResult(false, $"安装失败：{ex.Message}");
        }
        finally
        {
            if (staging is not null)
            {
                TryDeleteDirectory(staging);
            }
        }
    }

    /// <summary>把 mod 目录（prefix 之下）的文件解压到 targetDir，带 Zip Slip 防护。</summary>
    private static void ExtractModFiles(ZipArchive archive, string prefix, string targetDir, ZipArchiveEntry infoEntry)
    {
        var targetRoot = Path.GetFullPath(targetDir) + Path.DirectorySeparatorChar;

        foreach (var entry in archive.Entries)
        {
            var relative = Normalize(entry.FullName);
            if (relative.EndsWith('/'))
            {
                continue; // 旧版压缩工具也会用反斜杠标记目录。
            }

            if (prefix.Length > 0)
            {
                if (!relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue; // mod 目录之外的文件，跳过
                }

                relative = relative[prefix.Length..];
            }

            if (string.IsNullOrEmpty(relative) || Path.IsPathRooted(relative) || relative.Split('/').Contains(".."))
            {
                continue;
            }

            // 旧包里的 info.json 等大小写变体在 Windows 能正常加载。安装时统一成 UMM 约定的名字，
            // 并确保最终落盘的清单就是上面校验过 Id 的那一份。
            if (entry == infoEntry)
            {
                relative = "Info.json";
            }

            var fullDestination = Path.GetFullPath(
                Path.Combine(targetDir, relative.Replace('/', Path.DirectorySeparatorChar)));

            // 防 Zip Slip
            if (!fullDestination.StartsWith(targetRoot, SteamGameLocator.PathComparison))
            {
                continue;
            }

            var file = fullDestination[targetRoot.Length..];
            if (file.Equals(CompleteMarkerName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (entry != infoEntry && file.Equals("Info.json", StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("压缩包的 Mod 根目录包含多份 Info.json，已取消安装。");
            }

            var parent = Path.GetDirectoryName(fullDestination);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            entry.ExtractToFile(fullDestination, true);
        }
    }

    /// <summary>zip 里的路径分隔符可能是反斜杠（PowerShell 5.1 打的包），统一成 "/"。</summary>
    private static string Normalize(string fullName) => fullName.Replace('\\', '/');

    private static string NameOf(ZipArchiveEntry entry)
    {
        var path = Normalize(entry.FullName);
        var slash = path.LastIndexOf('/');
        return slash < 0 ? path : path[(slash + 1)..];
    }

    /// <summary>能不能直接当作 Mods 下的一个文件夹名（不含路径、不是 . / ..、没有非法字符、不是保留名）。</summary>
    public static bool IsSafeFolderName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128)
        {
            return false;
        }

        // Windows 会悄悄吃掉末尾的空格和点，"Foo." 实际落到 "Foo"，干脆不接受
        if (name != name.Trim() || name.EndsWith('.'))
        {
            return false;
        }

        // 清理器会跳过或移除这些目录，不能把它们用作用户 Mod 的 Id。
        if (name.StartsWith(TempFolderPrefix, StringComparison.OrdinalIgnoreCase) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }

        // Windows 的保留设备名（CON / NUL / COM1 …）：带扩展名也一样不能用
        var stem = name.Split('.')[0];
        if (ReservedNames.Contains(stem))
        {
            return false;
        }

        return true;
    }

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static bool IsTempFolder(string path) =>
        Path.GetFileName(path).StartsWith(TempFolderPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 清理上次安装中断留下的临时文件夹。
    ///
    /// ⚠ 只有"解压暂存"和"待删除"可以直接删；**旧版本备份不能删** ——
    /// 如果上次安装正好在"移走旧版 → 放入新版"之间被强杀 / 断电，
    /// 那个备份就是这份 mod 唯一的副本，删掉等于把用户的 mod 弄丢了。
    /// 这种情况要把它按 Info.json 里的 Id 恢复回 Mods 下。
    /// .aurora-recovered-*（没法确认完整、留给用户判断的目录）也不能删。
    /// </summary>
    private void CleanupTempFolders()
    {
        try
        {
            var folders = Directory.GetDirectories(ModsPath, TempFolderPrefix + "*");
            if (folders.Length == 0) return;
            using var writeLease = LaunchGate.TryEnterWrite(out _);
            if (writeLease is null) return;
            using var cleanupWork = CriticalWork.TryBegin("恢复或清理 Mod 安装目录");
            if (cleanupWork is null) return;
            foreach (var dir in folders)
            {
                var name = Path.GetFileName(dir);

                if (new DirectoryInfo(dir).LinkTarget is not null)
                {
                    continue; // 不处理指向其它位置的伪暂存目录。
                }

                if (name.StartsWith(TempFolderPrefix + "old-", StringComparison.OrdinalIgnoreCase))
                {
                    RecoverOldBackup(dir);
                    continue;
                }

                // 只删明确可以丢弃的两种；不认识的前缀一律保留
                if (name.StartsWith(TempFolderPrefix + "new-", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(TempFolderPrefix + "del-", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteDirectory(dir);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppPaths.AppendDebugLog($"[install] 无法清理临时目录：{ex.Message}");
        }
    }

    /// <summary>把中断安装时留下的旧版本备份恢复回 Mods 下（能恢复就恢复，恢复不了先留着）。</summary>
    private void RecoverOldBackup(string backupDir)
    {
        try
        {
            var info = ReadManifest(backupDir);
            var id = info?.Id;
            if (string.IsNullOrWhiteSpace(id) || !IsSafeFolderName(id))
            {
                // 清单丢失仍可能留有用户配置，不能归为普通的解压暂存目录。
                AppPaths.AppendDebugLog($"[install] 无法确认备份归属，保留目录：{backupDir}");
                return;
            }

            var target = Path.Combine(ModsPath, id);
            if (new DirectoryInfo(target).LinkTarget is not null)
            {
                return; // 目标不是普通目录，保留备份供手动恢复。
            }

            if (!Directory.Exists(target))
            {
                Directory.Move(backupDir, target);
                MarkComplete(target);
                AppPaths.AppendDebugLog($"[install] 已恢复上次中断安装留下的旧版本：{id}");
                return;
            }

            // 目录名可以被其它 Mod 复用。只有同一 Id 的完成标记才能证明备份已过期。
            var current = ReadManifest(target);
            if (current != null && !string.Equals(current.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                AppPaths.AppendDebugLog($"[install] 恢复目标属于其他 Mod，保留备份：{backupDir}");
                return;
            }
            if (current != null && File.Exists(Path.Combine(target, CompleteMarkerName)))
            {
                // 同一个事务可能留下多份备份。不能因为目标已有完成标记就直接删掉其它备份：
                // 独有文件要合并进目标，冲突文件另存到 .aurora-recovered-*。
                string? recoveryDir = null;
                var conflicts = MergePreviousFiles(backupDir, target, ref recoveryDir, Path.GetFileName(backupDir), preserveConflicts: true);
                if (recoveryDir != null)
                {
                    var conflictNote = $"「{current.DisplayName ?? id}」恢复时发现 {conflicts} 个重复文件夹冲突文件，"
                                       + $"已保留到 Mods{Path.DirectorySeparatorChar}{Path.GetFileName(recoveryDir)}。";
                    lock (RecoveryNotes) RecoveryNotes.Add(conflictNote);
                }
                TryDeleteDirectory(backupDir);
                return;
            }

            // 正式目录没有完成标记：可能是 0.1.10～0.1.12.2 的覆盖安装中断后留下的半个目录
            //（那几个版本是在正式目录里逐个复制文件的）。这时备份是唯一确定完整的副本，绝不能删：
            // 把备份恢复到正式位置，没法确认完整的目录挪到 .aurora-recovered-* 留给用户自己判断。
            var aside = Path.Combine(ModsPath, $"{TempFolderPrefix}recovered-{Guid.NewGuid():N}");
            Directory.Move(target, aside);

            try
            {
                Directory.Move(backupDir, target);
            }
            catch
            {
                // 备份挪不过去就把原目录放回去，两边都原样保留，下次扫描再试
                Directory.Move(aside, target);
                throw;
            }

            MarkComplete(target);

            var note = $"「{info!.DisplayName ?? id}」上次更新没有完成，已恢复到更新前的版本 {info.Version}。"
                       + $"中断时留下的文件夹已移到 Mods{Path.DirectorySeparatorChar}{Path.GetFileName(aside)}，确认没问题后可以删除；需要新版本请重新更新。";
            AppPaths.AppendDebugLog($"[install] {note}");

            lock (RecoveryNotes)
            {
                RecoveryNotes.Add(note);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppPaths.AppendDebugLog($"[install] 无法恢复备份 {backupDir}：{ex.Message}");
        }
    }

    /// <summary>新流程装好的 mod 目录里的完成标记（见 InstallFromZip）。</summary>
    private const string CompleteMarkerName = ".aurora-complete";

    private static void MarkComplete(string folder)
    {
        try
        {
            var marker = Path.Combine(folder, CompleteMarkerName);
            if (!File.Exists(marker))
            {
                File.Open(marker, FileMode.CreateNew).Dispose();
            }
        }
        catch
        {
            // 标记写不进去只是下次还会按"没法确认完整"处理，不影响使用
        }
    }

    /// <summary>扫描时自动恢复了中断的更新，要告诉用户（界面取走后清空）。</summary>
    private static readonly List<string> RecoveryNotes = [];

    /// <summary>取走并清空扫描期间产生的恢复说明（可能来自启动时的后台扫描）。</summary>
    public static IReadOnlyList<string> TakeRecoveryNotes()
    {
        lock (RecoveryNotes)
        {
            var notes = RecoveryNotes.ToList();
            RecoveryNotes.Clear();
            return notes;
        }
    }

    private static void RejectLinkedFolder(string folder)
    {
        if (new DirectoryInfo(folder).LinkTarget is not null)
        {
            throw new IOException($"Mod 目录是符号链接，请手动处理：{folder}");
        }
    }

    /// <summary>
    /// 保留旧版的配置、工作区等文件。目标已有的文件默认优先（新包或基础目录），
    /// preserveConflicts 为 true 时，同名但内容不同的旧文件会保留到恢复目录并计入返回值。
    /// </summary>
    private int MergePreviousFiles(
        string source, string target, ref string? recoveryDir, string? recoveryLabel, bool preserveConflicts)
    {
        var conflicts = 0;
        var root = Path.GetFullPath(source);
        // 逐层检查链接，避免递归进入外部目录或陷入循环。软链接可能是用户的工作区，不能直接丢弃。
        var pending = new Stack<(DirectoryInfo Source, string Target)>();
        pending.Push((new DirectoryInfo(source), target));
        while (pending.TryPop(out var current))
        {
            foreach (var entry in current.Source.EnumerateFileSystemInfos())
            {
                if (current.Target == target &&
                    (entry.Name.Equals("Info.json", StringComparison.OrdinalIgnoreCase) ||
                     entry.Name.Equals(CompleteMarkerName, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new IOException($"旧版本中有符号链接，请手动处理：{entry.FullName}");
                }

                var destination = Path.Combine(current.Target, entry.Name);
                if (Directory.Exists(destination) && new DirectoryInfo(destination).LinkTarget is not null)
                {
                    throw new IOException($"目标目录中有符号链接，已停止合并：{destination}");
                }

                if (File.Exists(destination) && new FileInfo(destination).LinkTarget is not null)
                {
                    throw new IOException($"目标文件是符号链接，已停止合并：{destination}");
                }

                if (entry is DirectoryInfo dir)
                {
                    if (File.Exists(destination))
                    {
                        throw new IOException($"目标位置已有同名文件，无法合并目录：{destination}");
                    }

                    Directory.CreateDirectory(destination);
                    pending.Push((dir, destination));
                    continue;
                }

                if (Directory.Exists(destination))
                {
                    throw new IOException($"目标位置已有同名目录，无法合并文件：{destination}");
                }

                if (File.Exists(destination))
                {
                    if (!preserveConflicts || FilesEqual(entry.FullName, destination))
                    {
                        continue;
                    }

                    recoveryDir ??= Path.Combine(ModsPath, $"{TempFolderPrefix}recovered-{Guid.NewGuid():N}");
                    var relative = Path.GetRelativePath(root, entry.FullName);
                    var saved = Path.Combine(recoveryDir, recoveryLabel ?? "duplicate", relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                    if (!TryCreateHardLink(saved, entry.FullName) && !File.Exists(saved))
                    {
                        File.Copy(entry.FullName, saved, overwrite: true);
                    }
                    conflicts++;
                    continue;
                }

                if (TryCreateHardLink(destination, entry.FullName))
                {
                    continue;
                }

                // 跨文件系统等情况下硬链接失败，退回普通复制。
                if (entry is FileInfo { Length: >= 64L * 1024 * 1024 })
                {
                    AppPaths.AppendDebugLog($"[install] 硬链接失败，改为复制大文件：{entry.FullName}");
                }

                File.Copy(entry.FullName, destination);
            }
        }

        return conflicts;
    }

    private static bool FilesEqual(string first, string second)
    {
        var left = new FileInfo(first);
        var right = new FileInfo(second);
        if (left.Length != right.Length) return false;
        return string.Equals(ComputeSha256(first), ComputeSha256(second), StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(
        string lpFileName,
        string lpExistingFileName,
        IntPtr lpSecurityAttributes);

    private static bool TryCreateHardLink(string linkPath, string existingPath)
    {
        try
        {
            return CreateHardLink(linkPath, existingPath, IntPtr.Zero);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>计算文件的 SHA256（大写十六进制；站点返回值可能大小写不同，比较时忽略大小写）。</summary>
    public static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void Restore(List<(string Original, string Backup)> moved)
    {
        foreach (var (original, backup) in moved)
        {
            try
            {
                Directory.Move(backup, original);
            }
            catch
            {
                AppPaths.AppendDebugLog($"[install] 还原旧版本失败：{backup} → {original}");
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch
        {
            // 忽略
        }
    }

    private static ModInfoJson? ReadManifest(string folder)
    {
        var path = Path.Combine(folder, "Info.json");
        if (!File.Exists(path)) return null;
        // 兼容旧版 Windows 工具生成的带 UTF-16 BOM 的清单，扫描和写入前的归属判断必须一致。
        return JsonSerializer.Deserialize<ModInfoJson>(File.ReadAllText(path), JsonOptions);
    }

    /// <summary>
    /// 找出 Mods 下所有 Info.json.Id 等于指定 Id 的文件夹。
    /// 包含"文件夹名与 Id 不一致"的历史遗留（例如 out、Creplay v2.15）。
    /// </summary>
    private List<string> FindFoldersWithModId(string modId)
    {
        var result = new List<string>();

        if (!Directory.Exists(ModsPath))
        {
            return result;
        }

        foreach (var directory in Directory.EnumerateDirectories(ModsPath))
        {
            if (IsTempFolder(directory))
            {
                continue;
            }

            try
            {
                var existing = ReadManifest(directory);
                if (existing is not null &&
                    string.Equals(existing.Id, modId, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(directory);
                }
            }
            catch
            {
                // 读不出来就当它不是同名 mod
            }
        }

        return result;
    }

    /// <summary>从旧文件夹里取一份 Settings.xml（优先取文件夹名与 Id 一致的那份）。</summary>
    private static byte[]? TryReadPreviousSettings(List<string> folders)
    {
        foreach (var folder in folders)
        {
            var path = Path.Combine(folder, "Settings.xml");
            if (!File.Exists(path) || new FileInfo(path).LinkTarget is not null)
            {
                continue;
            }

            try
            {
                return File.ReadAllBytes(path);
            }
            catch
            {
                // 换下一份
            }
        }

        return null;
    }

    /// <summary>
    /// 从 URL 下载 zip 并安装，分阶段报告进度。
    /// cacheName 不为空时，安装成功后会把这个 zip 留在本地缓存里（离线可重装）。
    /// expectedId 见 <see cref="InstallFromZip"/>。
    /// </summary>
    /// <param name="expectedSha256">站点文件元数据里的 SHA256；不为空时下载后必须一致。</param>
    public async Task<InstallResult> InstallFromUrlAsync(
        string url,
        IProgress<InstallProgress>? progress = null,
        CancellationToken ct = default,
        string? cacheName = null,
        string? expectedId = null,
        string? expectedSha256 = null,
        Func<HttpResponseMessage, string?>? validateResponse = null)
    {
        // 下载阶段也要占住：否则两个安装可以同时下载，先下完的那个装到一半时另一个也开始装
        if (!OperationGate.Wait(0))
        {
            return new InstallResult(false, BusyMessage);
        }

        try
        {
            return await InstallFromUrlCoreAsync(url, progress, ct, cacheName, expectedId, expectedSha256, validateResponse);
        }
        finally
        {
            OperationGate.Release();
        }
    }

    private async Task<InstallResult> InstallFromUrlCoreAsync(
        string url,
        IProgress<InstallProgress>? progress,
        CancellationToken ct,
        string? cacheName,
        string? expectedId,
        string? expectedSha256,
        Func<HttpResponseMessage, string?>? validateResponse)
    {
        using var writeLease = LaunchGate.TryEnterWrite(out var gameRunning);
        if (writeLease is null)
        {
            return new InstallResult(false, gameRunning ? SteamGameLocator.GameRunningMessage : LaunchGate.StartingMessage);
        }
        using var criticalWork = CriticalWork.TryBegin("下载并安装 Mod");
        if (criticalWork is null) return new(false, CriticalWork.ExitMessage);

        // 在拿到互斥锁且登记关键操作后离开 UI 线程。后续哈希、解压和旧目录合并
        // 都可能涉及大文件，即使响应命中本地缓存也不能在界面线程同步执行。
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Http.Timeout);
        var token = timeout.Token;
        string? temp = null;
        try
        {
            // 取得下载意图期间，检查结果可能已失效，或用户已在外部换版。
            if (ValidateUpdate() is { } changed) return new(false, changed);
            temp = Path.Combine(Path.GetTempPath(), $"amm-mod-{Guid.NewGuid():N}.zip");

            // ResponseHeadersRead 模式下 HttpClient.Timeout 只管响应头，读取正文也必须有超时。
            using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token))
            {
                response.EnsureSuccessStatusCode();
                token.ThrowIfCancellationRequested();
                // 200 也可能是登录页或项目主页。只在读取文件之前认定入口不可用。
                var type = response.Content.Headers.ContentType?.MediaType;
                if (string.Equals(type, "text/html", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(type, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
                    return InstallResult.DownloadFailed("下载地址返回了网页，未取得压缩包。");
                if (validateResponse?.Invoke(response) is { } error) return new InstallResult(false, error);
                await InstallProgress.SaveAsync(response.Content, temp, progress, token);
            }

            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            token.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                progress?.Report(new("正在校验文件…"));
                var actual = ComputeSha256(temp);
                if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return new InstallResult(
                        false,
                        $"校验失败：下载的文件与站点公布的 SHA256 不一致，已取消安装（文件可能被篡改或下载不完整）。");
                }
            }

            // 切换目录之前响应取消。一旦开始替换文件，交由安装事务完成或回滚。
            progress?.Report(new("正在安装…"));
            token.ThrowIfCancellationRequested();
            var result = InstallFromZipCore(temp, expectedId);

            if (result.Success && !string.IsNullOrWhiteSpace(cacheName))
            {
                TrySaveToCache(temp, cacheName!);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            return ct.IsCancellationRequested ? new(false, "已取消下载。") : InstallResult.DownloadFailed("下载超时，请稍后重试。");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or HttpIOException)
        {
            return InstallResult.DownloadFailed($"下载失败：{ex.Message}");
        }
        catch (Exception ex)
        {
            return new InstallResult(false, $"下载安装失败：{ex.Message}");
        }
        finally
        {
            try
            {
                if (temp is not null && File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch
            {
                // 忽略
            }
        }
    }

    /// <summary>查本地缓存的 mod 包（离线重装用）。</summary>
    public static string? GetCachedZip(string cacheName)
    {
        try
        {
            var path = Path.Combine(AppPaths.ModCacheDirectory, SanitizeFileName(cacheName) + ".zip");
            return File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    private static void TrySaveToCache(string sourceZip, string cacheName)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ModCacheDirectory);
            var target = Path.Combine(AppPaths.ModCacheDirectory, SanitizeFileName(cacheName) + ".zip");
            File.Copy(sourceZip, target, true);
            TrimZipCache();
        }
        catch
        {
            // 缓存失败不影响安装
        }
    }

    /// <summary>限制缓存大小：最多 15 个包 / 600MB，超出的按最旧优先删除。</summary>
    private static void TrimZipCache(int maxCount = 15, long maxBytes = 600L * 1024 * 1024)
    {
        try
        {
            var files = new DirectoryInfo(AppPaths.ModCacheDirectory)
                .GetFiles("*.zip")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();

            long total = 0;
            for (var i = 0; i < files.Count; i++)
            {
                total += files[i].Length;
                if (i >= maxCount || total > maxBytes)
                {
                    files[i].Delete();
                }
            }
        }
        catch
        {
            // 忽略
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    public InstallResult Uninstall(InstalledMod mod) => RunExclusive(() => UninstallCore(mod));

    // 列表可能来自切换前的实例，也可能在用户确认时被其它工具改动。启停和卸载
    // 都要核对当前 Mods 的直接子目录及磁盘上的 Id，不能只信界面里缓存的对象。
    private string? ValidateInstalledMod(InstalledMod mod, bool checkVersion = false)
    {
        if (string.IsNullOrWhiteSpace(mod.FolderPath) ||
            !string.Equals(Directory.GetParent(mod.FolderPath)?.FullName, Path.GetFullPath(ModsPath),
                SteamGameLocator.PathComparison))
            return "此 Mod 不属于当前游戏目录，请刷新后重试。";

        if (new DirectoryInfo(ModsPath).LinkTarget is not null ||
            new DirectoryInfo(mod.FolderPath).LinkTarget is not null)
            return "Mod 目录是符号链接或目录联接，请手动处理。";

        if (IsTempFolder(mod.FolderPath)) return "Mod 目录内容已变化，请刷新后重试。";

        if (mod.LoaderKind != ModLoaderKind.Umm)
        {
            var detected = DetectExternalMod(mod.FolderPath);
            if (detected is null || !string.Equals(detected.Id, mod.Id, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(detected.MainDll, mod.MainDll, StringComparison.OrdinalIgnoreCase) ||
                checkVersion && !VersionScheme.SameLocalVersion(detected.Version, mod.Version))
                return "Mod 目录内容已变化，请刷新后重试。";
            return null;
        }

        if (ReadManifest(mod.FolderPath) is not { } manifest ||
            !string.Equals(manifest.Id, mod.Id, StringComparison.OrdinalIgnoreCase) ||
            checkVersion && !VersionScheme.SameLocalVersion(manifest.Version, mod.Version))
            return "Mod 目录内容已变化，请刷新后重试。";

        return null;
    }

    private InstallResult SetExternalEnabledCore(InstalledMod mod, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(mod.MainDll))
            return new InstallResult(false, "无法确认这个 Mod 的主 DLL，请刷新后重试。");

        RejectLinkedFolder(mod.FolderPath);
        var active = Path.Combine(mod.FolderPath, mod.MainDll);
        var disabled = active + ".disabled";
        if (new FileInfo(active).LinkTarget is not null || new FileInfo(disabled).LinkTarget is not null)
            return new InstallResult(false, "Mod 文件是符号链接，请手动处理。");

        if (enabled)
        {
            if (!File.Exists(active))
            {
                if (!File.Exists(disabled)) return new InstallResult(false, "找不到 Mod 的主 DLL。");
                File.Move(disabled, active);
            }
        }
        else
        {
            if (File.Exists(active)) File.Move(active, disabled);
            else if (!File.Exists(disabled)) return new InstallResult(false, "找不到 Mod 的主 DLL。");
        }

        return new InstallResult(true, enabled ? $"已启用 {mod.DisplayName}。" : $"已禁用 {mod.DisplayName}。", mod.Id);
    }

    internal sealed record ExternalModInfo(
        ModLoaderKind Kind, string Id, string DisplayName, string MainDll, bool Enabled, string? Version);

    internal static ExternalModInfo? DetectExternalMod(string folder)
    {
        try
        {
            var dlls = Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .Where(n => n is not null &&
                            (n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                             n.EndsWith(".dll.disabled", StringComparison.OrdinalIgnoreCase)))
                .Select(n => n!.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ? n![..^".disabled".Length] : n!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (dlls.Count == 0) return null;

            var folderName = Path.GetFileName(folder);
            var main = dlls.FirstOrDefault(n =>
                           string.Equals(Path.GetFileNameWithoutExtension(n), folderName, StringComparison.OrdinalIgnoreCase))
                       ?? dlls[0];
            var active = Path.Combine(folder, main);
            var disabled = active + ".disabled";
            var file = File.Exists(active) ? active : File.Exists(disabled) ? disabled : null;
            if (file is null) return null;

            string? version = null;
            try
            {
                var assembly = AssemblyName.GetAssemblyName(file);
                version = assembly.Version?.ToString();
            }
            catch
            {
                // 不是托管程序集也能被 NeoUMM 当作文件加载，版本号留空
            }

            var stem = Path.GetFileNameWithoutExtension(main);
            var kind = IsBepInExPlugin(file) ? ModLoaderKind.BepInEx : ModLoaderKind.MelonLoader;
            return new ExternalModInfo(kind, stem, folderName, main, File.Exists(active), version);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsBepInExPlugin(string file)
    {
        try
        {
            var needle = Encoding.ASCII.GetBytes("BepInPlugin\0");
            using var stream = File.OpenRead(file);
            var buffer = new byte[64 * 1024 + needle.Length - 1];
            var carry = 0;
            int read;
            while ((read = stream.Read(buffer, carry, buffer.Length - carry)) > 0)
            {
                var total = carry + read;
                if (buffer.AsSpan(0, total).IndexOf(needle) >= 0) return true;
                carry = Math.Min(needle.Length - 1, total);
                buffer.AsSpan(total - carry, carry).CopyTo(buffer);
            }
        }
        catch
        {
            // 读不了按 MelonLoader 处理
        }
        return false;
    }

    private static (string Rel, ZipArchiveEntry Entry)? ChooseExternalMain(
        IReadOnlyList<(string Rel, ZipArchiveEntry Entry)> files, string? preferredStem)
    {
        var dlls = files
            .Where(f => f.Rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                        !Path.GetFileName(f.Rel).Equals("UnityModManager.dll", StringComparison.OrdinalIgnoreCase) &&
                        IsManagedAssembly(f.Entry))
            .ToList();
        if (dlls.Count == 0) return null;
        var selfNamed = dlls.FirstOrDefault(f =>
            f.Rel.Contains('/') && string.Equals(
                Path.GetFileNameWithoutExtension(f.Rel), f.Rel.Split('/')[^2], StringComparison.OrdinalIgnoreCase));
        if (selfNamed.Entry is not null) return selfNamed;
        if (!string.IsNullOrWhiteSpace(preferredStem))
        {
            var preferred = dlls.FirstOrDefault(f =>
                string.Equals(Path.GetFileNameWithoutExtension(f.Rel), preferredStem, StringComparison.OrdinalIgnoreCase));
            if (preferred.Entry is not null) return preferred;
        }
        return dlls.OrderBy(f => f.Rel.Count(c => c == '/')).ThenBy(f => f.Rel, StringComparer.OrdinalIgnoreCase).First();
    }

    private static bool IsManagedAssembly(ZipArchiveEntry entry)
    {
        try
        {
            if (entry.Length is <= 0 or > 128L * 1024 * 1024) return false;
            using var buffer = new MemoryStream();
            using (var stream = entry.Open()) stream.CopyTo(buffer);
            buffer.Position = 0;
            using var pe = new PEReader(buffer);
            return pe.HasMetadata && pe.GetMetadataReader().IsAssembly;
        }
        catch
        {
            return false;
        }
    }

    private static List<(string Rel, ZipArchiveEntry Entry)> NormalizedZipFiles(ZipArchive archive)
    {
        var files = new List<(string Rel, ZipArchiveEntry Entry)>();
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
            var rel = Normalize(entry.FullName).TrimStart('/');
            while (rel.StartsWith("./", StringComparison.Ordinal)) rel = rel[2..];
            if (rel.StartsWith("Mods/", StringComparison.OrdinalIgnoreCase)) rel = rel["Mods/".Length..];
            if (rel.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase) || rel.Length == 0) continue;
            if (rel.Split('/').Any(part => part is ".." or "." || part.Contains(':'))) continue;
            files.Add((rel, entry));
        }
        return files;
    }

    internal static (string Id, string? Version)? InspectExternalZip(ZipArchive archive, string? preferredStem)
    {
        var files = NormalizedZipFiles(archive);
        var main = ChooseExternalMain(files, preferredStem);
        if (main is null) return null;
        var id = Path.GetFileNameWithoutExtension(main.Value.Rel);
        return string.IsNullOrWhiteSpace(id) || !IsSafeFolderName(id) ? null : (id, null);
    }

    private (string Folder, ModInfoJson Manifest)? FindUmmPatchTarget(string id, string? expectedId, string mainDllName)
    {
        if (!Directory.Exists(ModsPath)) return null;
        foreach (var folder in Directory.EnumerateDirectories(ModsPath))
        {
            if (IsTempFolder(folder)) continue;
            try
            {
                if (ReadManifest(folder) is not { } manifest || string.IsNullOrWhiteSpace(manifest.Id)) continue;
                var idMatches = string.Equals(manifest.Id, id, StringComparison.OrdinalIgnoreCase) ||
                                expectedId is not null && string.Equals(manifest.Id, expectedId, StringComparison.OrdinalIgnoreCase);
                var assemblyMatches = string.Equals(manifest.AssemblyName, mainDllName, StringComparison.OrdinalIgnoreCase) ||
                                      File.Exists(Path.Combine(folder, mainDllName));
                if (idMatches && assemblyMatches) return (folder, manifest);
            }
            catch
            {
                // 单个目录损坏不影响查找其它 UMM Mod
            }
        }
        return null;
    }

    private InstallResult InstallExternalFromZipCore(string zipPath, ZipArchive archive, string? expectedId)
    {
        if (UpdateTarget is { LoaderKind: ModLoaderKind.Umm })
            return new InstallResult(false, "这个压缩包不是 UMM 格式的 Mod，不能用来更新当前 UMM Mod。");
        if (UpdateTarget is { } target && target.LoaderKind == ModLoaderKind.Umm)
            return new InstallResult(false, "当前 Mod 不是 MelonLoader / BepInEx 格式。");

        var files = NormalizedZipFiles(archive);
        var preferred = Path.GetFileNameWithoutExtension(zipPath);
        var main = ChooseExternalMain(files, preferred);
        if (main is null)
            return new InstallResult(false, "压缩包里没有 Info.json，也没有可以识别的主 DLL。");

        var mainRel = main.Value.Rel;
        var id = Path.GetFileNameWithoutExtension(mainRel);
        if (!IsSafeFolderName(id))
            return new InstallResult(false, $"压缩包里的 Mod 名称「{id}」不能用作文件夹名，已拒绝安装。");
        expectedId = UpdateTarget?.Id ?? expectedId;
        if (expectedId is not null && !string.Equals(id, expectedId, StringComparison.OrdinalIgnoreCase))
            return new InstallResult(false, $"下载到的是「{id}」，不是要更新的「{expectedId}」，已取消安装。");

        var prefix = mainRel.Contains('/') ? mainRel[..(mainRel.LastIndexOf('/') + 1)] : string.Empty;

        RejectLinkedFolder(ModsPath);
        Directory.CreateDirectory(ModsPath);
        CleanupTempFolders();
        var staging = Path.Combine(ModsPath, $"{TempFolderPrefix}new-{Guid.NewGuid():N}");
        string? old = null;
        try
        {
            Directory.CreateDirectory(staging);
            var root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
            foreach (var (rel, entry) in files)
            {
                if (prefix.Length > 0 && !rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var relative = prefix.Length > 0 ? rel[prefix.Length..] : rel;
                if (string.IsNullOrEmpty(relative) || Path.IsPathRooted(relative)) continue;
                var full = Path.GetFullPath(Path.Combine(staging, relative.Replace('/', Path.DirectorySeparatorChar)));
                if (!full.StartsWith(root, SteamGameLocator.PathComparison)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                entry.ExtractToFile(full, true);
            }

            var mainInStaging = Path.Combine(staging, (prefix.Length > 0 ? mainRel[prefix.Length..] : mainRel)
                .Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(mainInStaging))
                return new InstallResult(false, "压缩包里的主 DLL 结构不受支持，已取消安装。");

            var targetDir = Path.Combine(ModsPath, id);
            // 只有 DLL 的补丁包：如果 Mods 下已有同名 UMM Mod，把它当作 UMM Mod 的文件更新，
            // 保留原 Info.json、配置和其它文件，不要误判成 MelonLoader / BepInEx Mod。
            var patch = FindUmmPatchTarget(id, expectedId, Path.GetFileName(mainRel));
            if (patch is { } patchTarget)
            {
                var (patchFolder, manifest) = patchTarget;
                if (new DirectoryInfo(patchFolder).LinkTarget is not null)
                    return new InstallResult(false, "目标 Mod 目录是符号链接，请手动处理。");
                var oldInfo = Path.Combine(patchFolder, "Info.json");
                if (!File.Exists(oldInfo))
                    return new InstallResult(false, "旧 UMM Mod 缺少 Info.json，请刷新后重试。");
                // 补丁包可能同时附带 README、安装脚本或补丁文本；只把 DLL 覆盖进现有 UMM Mod。
                foreach (var stagedFile in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
                {
                    if (!stagedFile.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) File.Delete(stagedFile);
                }
                // 先放旧 Info.json 到暂存目录；MergePreviousFiles 会保留暂存里已有新文件，
                // 把旧版其余配置和工作区补回来。
                File.Copy(oldInfo, Path.Combine(staging, "Info.json"), true);
                string? recoveryDir = null;
                MergePreviousFiles(patchFolder, staging, ref recoveryDir, null, preserveConflicts: false);
                File.Open(Path.Combine(staging, CompleteMarkerName), FileMode.CreateNew).Dispose();
                old = Path.Combine(ModsPath, $"{TempFolderPrefix}old-{Guid.NewGuid():N}");
                Directory.Move(patchFolder, old);
                try
                {
                    Directory.Move(staging, patchFolder);
                    staging = null!;
                }
                catch
                {
                    if (Directory.Exists(old) && !Directory.Exists(patchFolder))
                        Directory.Move(old, patchFolder);
                    throw;
                }
                TryDeleteDirectory(old);
                old = null;
                return new InstallResult(true, $"已更新 {manifest.DisplayName ?? manifest.Id} 的程序文件（保留 Info.json 和原有配置）。", manifest.Id);
            }

            if (Directory.Exists(targetDir))
            {
                if (new DirectoryInfo(targetDir).LinkTarget is not null)
                    return new InstallResult(false, "目标 Mod 目录是符号链接，请手动处理。");
                if (ReadManifest(targetDir) is not null)
                    return new InstallResult(false, $"目录 {targetDir} 已存在 UMM Mod，不能覆盖为 MelonLoader / BepInEx Mod。");
                string? recoveryDir = null;
                MergePreviousFiles(targetDir, staging, ref recoveryDir, null, preserveConflicts: false);
            }

            if (ValidateUpdate() is { } changed) return new(false, changed);
            File.Open(Path.Combine(staging, CompleteMarkerName), FileMode.CreateNew).Dispose();
            if (Directory.Exists(targetDir))
            {
                old = Path.Combine(ModsPath, $"{TempFolderPrefix}old-{Guid.NewGuid():N}");
                Directory.Move(targetDir, old);
            }
            try
            {
                Directory.Move(staging, targetDir);
                staging = null!;
            }
            catch
            {
                if (old is not null && Directory.Exists(old) && !Directory.Exists(targetDir))
                    Directory.Move(old, targetDir);
                throw;
            }
            if (old is not null) TryDeleteDirectory(old);
            return new InstallResult(true, $"已安装 {id}（{(DetectExternalMod(targetDir)?.Kind == ModLoaderKind.BepInEx ? "BepInEx" : "MelonLoader")} Mod）。", id);
        }
        catch (InvalidDataException)
        {
            return new InstallResult(false, "安装失败：压缩包已损坏或不是 zip 格式。");
        }
        catch (Exception ex)
        {
            return new InstallResult(false, $"安装失败：{ex.Message}");
        }
        finally
        {
            if (!string.IsNullOrEmpty(staging) && Directory.Exists(staging)) TryDeleteDirectory(staging);
        }
    }

    private InstallResult UninstallCore(InstalledMod mod)
    {
        if (SteamGameLocator.IsGameRunning())
        {
            return new InstallResult(false, SteamGameLocator.GameRunningMessage);
        }

        using var writeLease = LaunchGate.TryEnterWrite(out var gameRunning);
        if (writeLease is null)
        {
            return new InstallResult(false, gameRunning ? SteamGameLocator.GameRunningMessage : LaunchGate.StartingMessage);
        }
        using var criticalWork = CriticalWork.TryBegin("卸载 Mod");
        if (criticalWork is null) return new(false, CriticalWork.ExitMessage);

        try
        {
            if (ValidateInstalledMod(mod) is { } error) return new InstallResult(false, error);

            // 先整个改名挪开再删：文件被占用时改名就会失败，不会删出"半个 mod"
            var trash = Path.Combine(ModsPath, $"{TempFolderPrefix}del-{Guid.NewGuid():N}");
            Directory.Move(mod.FolderPath, trash);
            TryDeleteDirectory(trash);

            return new InstallResult(true, $"已卸载 {mod.DisplayName}。", mod.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new InstallResult(false, $"卸载失败：文件被占用（{ex.Message}）。请关闭打开着该文件夹的程序后重试。");
        }
        catch (Exception ex)
        {
            return new InstallResult(false, $"卸载失败：{ex.Message}");
        }
    }

    public InstallResult SetEnabled(InstalledMod mod, bool enabled) => RunExclusive(() => SetEnabledCore(mod, enabled));

    private InstallResult SetEnabledCore(InstalledMod mod, bool enabled)
    {
        // 游戏运行时 UMM 退出前会把自己内存里的启用状态写回 Params.xml，这里改了也会被覆盖
        if (SteamGameLocator.IsGameRunning())
        {
            return new InstallResult(false, SteamGameLocator.GameRunningMessage);
        }

        using var writeLease = LaunchGate.TryEnterWrite(out var gameRunning);
        if (writeLease is null)
        {
            return new InstallResult(false, gameRunning ? SteamGameLocator.GameRunningMessage : LaunchGate.StartingMessage);
        }
        using var criticalWork = CriticalWork.TryBegin("切换 Mod 启用状态");
        if (criticalWork is null) return new(false, CriticalWork.ExitMessage);

        try
        {
            if (ValidateInstalledMod(mod) is { } error) return new InstallResult(false, error);

            if (mod.LoaderKind != ModLoaderKind.Umm)
            {
                return SetExternalEnabledCore(mod, enabled);
            }

            // 启停直接写入 Params.xml，不经过加载器的部署检查。允许游戏库别名，
            // 但不能沿游戏目录内部的链接写到另一个实例。
            var activeParams = Params;
            if (NeoUmmActive)
            {
                RejectLinkedFolder(Path.Combine(GamePath, "UnityModManager"));
            }
            else
            {
                var managed = Path.GetDirectoryName(LoaderPath)!;
                RejectLinkedFolder(Path.GetDirectoryName(managed)!);
                RejectLinkedFolder(managed);
                RejectLinkedFolder(LoaderPath);
            }
            if (new FileInfo(activeParams.ParamsFilePath).LinkTarget is not null)
            {
                return new InstallResult(false, "Params.xml 是符号链接，请先检查加载器配置。");
            }
            var brokenBackup = activeParams.SetEnabled(mod.Id, enabled);
            var message = enabled ? $"已启用 {mod.DisplayName}。" : $"已禁用 {mod.DisplayName}。";

            if (brokenBackup is not null)
            {
                // 重建后其它 mod 在 UMM 里会按默认（启用）处理，UMM 自己的设置也回到默认
                message += $"\n注意：原来的 Params.xml 已损坏，已备份为 {brokenBackup} 并重新生成；"
                           + "其它 mod 的启用状态和 UMM 设置已恢复为默认。";
            }

            return new InstallResult(true, message, mod.Id);
        }
        catch (Exception ex)
        {
            return new InstallResult(false, $"修改启用状态失败：{ex.Message}");
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AdofaiModManager/0.1");
        return client;
    }
}
