using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AdofaiModManager.Models;

namespace AdofaiModManager.Services;

/// <summary>NeoUMM 测试版运行时的当前状态。</summary>
public sealed class NeoUmmStatus
{
    public bool Installed { get; init; }
    public bool Active { get; init; }
    public bool IsBundledVersion { get; init; }
    public bool CanRollback { get; init; }
    public string? Version { get; init; }
}

/// <summary>
/// 实验性 NeoUMM 多加载器运行时：与默认 UMM 分开管理，切换前备份原有代理与 Doorstop 配置，
/// 支持恢复之前的加载器和卸载。Mods 目录始终不动。
/// </summary>
public sealed class NeoUmmService
{
    private const string RuntimeFolderName = "UnityModManager";
    private const string DoorstopTarget = "UnityModManager\\UnityModManager.dll";

    private readonly LoaderService _loader;

    public NeoUmmService(LoaderService loader, string? backupRoot = null)
    {
        _loader = loader;
        BackupRoot = backupRoot ?? Path.Combine(AppPaths.DataDirectory, "neoumm", PathHash(loader.GamePath));
    }

    public string RuntimePath => Path.Combine(_loader.GamePath, RuntimeFolderName);
    public string RuntimeDllPath => Path.Combine(RuntimePath, "UnityModManager.dll");
    public string WinhttpPath => _loader.WinhttpPath;
    public string DoorstopConfigPath => _loader.DoorstopConfigPath;

    /// <summary>随测试版携带的 NeoUMM v26.1.20 运行时。</summary>
    public string BundledPath => Path.Combine(AppContext.BaseDirectory, "Resources", "NeoUmm");

    public string BackupRoot { get; }
    private string BackupStatePath => Path.Combine(BackupRoot, "state");
    private string ManifestPath => Path.Combine(BackupRoot, "backup.json");

    private sealed class BackupManifest
    {
        public string PreviousKind { get; set; } = "None";
        public bool HasRuntime { get; set; }
        public bool HasWinhttp { get; set; }
        public bool HasDoorstop { get; set; }
        public string? DeployedWinhttpSha256 { get; set; }
        public string? CreatedAt { get; set; }
    }

    public NeoUmmStatus Detect()
    {
        var installed = false;
        string? version = null;
        try
        {
            if (File.Exists(RuntimeDllPath))
            {
                var name = AssemblyName.GetAssemblyName(RuntimeDllPath);
                version = name.Version is null ? null : KernelService.ToDisplayVersion(name.Version.ToString());
                installed = name.Name == "UnityModManager" && name.Version?.Major >= 26;
            }
        }
        catch
        {
            // 文件损坏或不是托管程序集
        }

        var isBundled = false;
        try
        {
            var bundledDll = Path.Combine(BundledPath, RuntimeFolderName, "UnityModManager.dll");
            isBundled = installed && File.Exists(bundledDll) && FilesEqual(bundledDll, RuntimeDllPath);
        }
        catch
        {
            // 忽略
        }

        return new NeoUmmStatus
        {
            Installed = installed,
            Active = installed && DoorstopPointsToRuntime(),
            IsBundledVersion = isBundled,
            Version = version,
            CanRollback = File.Exists(ManifestPath),
        };
    }

    /// <summary>部署内置 NeoUMM 运行时。已有 UMM 代理和 Doorstop 配置会先备份，可回滚。</summary>
    public InstallResult InstallBundled()
    {
        if (SteamGameLocator.IsGameRunning())
            return new InstallResult(false, SteamGameLocator.GameRunningMessage);
        if (!File.Exists(_loader.ExecutablePath))
            return new InstallResult(false, $"没找到游戏主程序：{_loader.ExecutablePath}");
        if (!_loader.Detect().Is64BitGame)
            return new InstallResult(false, "NeoUMM 测试版目前只提供 64 位 Windows 运行时。");

        using var writeLease = LaunchGate.TryEnterWrite(out var gameRunning);
        if (writeLease is null)
            return new InstallResult(false, gameRunning ? SteamGameLocator.GameRunningMessage : LaunchGate.StartingMessage);
        using var criticalWork = CriticalWork.TryBegin("安装 NeoUMM 加载器");
        if (criticalWork is null) return new(false, CriticalWork.ExitMessage);

        string? stage = null;
        string? oldRuntime = null;
        string? stagedProxy = null;
        BackupManifest? manifest = ReadManifest();
        var backupCreated = false;
        try
        {
            if (ValidateBundled() is { } error) return new InstallResult(false, error);
            CheckPaths();

            var status = Detect();
            // 更新/修复已激活的 NeoUMM 时保留最初切换前的备份，回滚仍回到原加载器。
            if (!(status.Active && manifest is not null))
            {
                manifest = CreateBackup();
                backupCreated = manifest is not null;
            }

            Directory.CreateDirectory(_loader.GamePath);
            stage = Path.Combine(_loader.GamePath, $".aurora-neoumm-{Guid.NewGuid():N}");
            CopyDirectory(Path.Combine(BundledPath, RuntimeFolderName), stage);

            // 保留已存在运行时的 Params.xml；首次从 UMM 切换时沿用 UMM 的 Mod 启停配置。
            var stagedParams = Path.Combine(stage, "Params.xml");
            if (File.Exists(Path.Combine(RuntimePath, "Params.xml")))
            {
                File.Copy(Path.Combine(RuntimePath, "Params.xml"), stagedParams, true);
            }
            else
            {
                var ummParams = Path.Combine(_loader.LoaderPath, "Params.xml");
                if (File.Exists(ummParams) && new FileInfo(ummParams).LinkTarget is null)
                    File.Copy(ummParams, stagedParams, true);
            }

            if (Directory.Exists(RuntimePath))
            {
                oldRuntime = Path.Combine(_loader.GamePath, $".aurora-neoumm-old-{Guid.NewGuid():N}");
                Directory.Move(RuntimePath, oldRuntime);
            }

            try
            {
                Directory.Move(stage, RuntimePath);
                stage = null;

                stagedProxy = Path.Combine(_loader.GamePath, $".aurora-neoumm-winhttp-{Guid.NewGuid():N}");
                var bundledProxy = Path.Combine(BundledPath, "winhttp.dll");
                File.Copy(bundledProxy, stagedProxy, true);
                File.Move(stagedProxy, WinhttpPath, true);
                stagedProxy = null;

                File.WriteAllText(DoorstopConfigPath,
                    $"[General]\r\nenabled = true\r\ntarget_assembly = {DoorstopTarget}\r\n",
                    new UTF8Encoding(false));
            }
            catch
            {
                if (oldRuntime is not null && Directory.Exists(oldRuntime))
                {
                    if (Directory.Exists(RuntimePath)) TryDeleteDirectory(RuntimePath);
                    Directory.Move(oldRuntime, RuntimePath);
                    oldRuntime = null;
                }
                RestoreProxyAndConfig(manifest!, forceRemoveNew: true);
                throw;
            }

            if (oldRuntime is not null)
            {
                TryDeleteDirectory(oldRuntime);
                oldRuntime = null;
            }

            manifest!.DeployedWinhttpSha256 = Sha256Of(WinhttpPath);
            SaveManifest(manifest);
            return new InstallResult(true,
                $"NeoUMM 运行时已启用（测试版）。\n\n安装前已备份当前加载器，可在「UMM 环境」中切回或卸载；Mods 未被改动。");
        }
        catch (Exception ex)
        {
            if (backupCreated) TryDeleteDirectory(BackupRoot);
            return new InstallResult(false, $"安装 NeoUMM 失败：{ex.Message}");
        }
        finally
        {
            if (stage is not null) TryDeleteDirectory(stage);
            if (stagedProxy is not null) TryDeleteFile(stagedProxy);
            if (oldRuntime is not null && Directory.Exists(oldRuntime) && Directory.Exists(RuntimePath))
                TryDeleteDirectory(oldRuntime);
        }
    }

    /// <summary>恢复安装 NeoUMM 前的代理、Doorstop 配置和（如存在）旧运行时目录。</summary>
    public InstallResult Rollback()
    {
        if (SteamGameLocator.IsGameRunning())
            return new InstallResult(false, SteamGameLocator.GameRunningMessage);

        using var writeLease = LaunchGate.TryEnterWrite(out var gameRunning);
        if (writeLease is null)
            return new InstallResult(false, gameRunning ? SteamGameLocator.GameRunningMessage : LaunchGate.StartingMessage);
        using var criticalWork = CriticalWork.TryBegin("回滚 NeoUMM 加载器");
        if (criticalWork is null) return new(false, CriticalWork.ExitMessage);

        var manifest = ReadManifest();
        if (manifest is null)
            return new InstallResult(false, "没有可以恢复的 NeoUMM 安装备份。");

        try
        {
            CheckPaths();
            RestoreProxyAndConfig(manifest);
            if (manifest.HasRuntime && Directory.Exists(Path.Combine(BackupStatePath, "runtime")))
            {
                var current = Path.Combine(_loader.GamePath, $".aurora-neoumm-current-{Guid.NewGuid():N}");
                if (Directory.Exists(RuntimePath)) Directory.Move(RuntimePath, current);
                try
                {
                    CopyDirectory(Path.Combine(BackupStatePath, "runtime"), RuntimePath);
                    if (Directory.Exists(current)) TryDeleteDirectory(current);
                }
                catch
                {
                    if (Directory.Exists(current) && !Directory.Exists(RuntimePath))
                        Directory.Move(current, RuntimePath);
                    throw;
                }
            }

            TryDeleteDirectory(BackupRoot);
            var message = manifest.PreviousKind == "Umm"
                ? "已恢复之前的 UMM 加载器配置。NeoUMM 文件如仍保留在游戏目录，只会作为未启用的备份，不会被加载。"
                : manifest.PreviousKind == "None"
                    ? "已恢复为安装 NeoUMM 前的加载器状态。NeoUMM 文件如仍保留在游戏目录，不会被加载。"
                    : "已恢复之前的加载器配置。";
            return new InstallResult(true, message);
        }
        catch (Exception ex)
        {
            return new InstallResult(false, $"恢复加载器失败：{ex.Message}");
        }
    }

    /// <summary>卸载 NeoUMM 运行时，恢复之前加载器的代理配置；保留用户自己放进运行时的配置与日志。</summary>
    public InstallResult Uninstall()
    {
        if (SteamGameLocator.IsGameRunning())
            return new InstallResult(false, SteamGameLocator.GameRunningMessage);

        using var writeLease = LaunchGate.TryEnterWrite(out var gameRunning);
        if (writeLease is null)
            return new InstallResult(false, gameRunning ? SteamGameLocator.GameRunningMessage : LaunchGate.StartingMessage);
        using var criticalWork = CriticalWork.TryBegin("卸载 NeoUMM 加载器");
        if (criticalWork is null) return new(false, CriticalWork.ExitMessage);

        try
        {
            CheckPaths();
            var manifest = ReadManifest();
            if (manifest is not null)
            {
                RestoreProxyAndConfig(manifest);
            }
            else if (Detect().Active)
            {
                RemoveDeployedProxyAndConfig();
            }

            var kept = RemoveBundledRuntimeFiles();
            TryDeleteDirectory(BackupRoot);
            var message = "已卸载 NeoUMM 运行时。已安装的 Mod 和 Mods 目录未受影响。";
            if (kept.Count > 0)
                message += "\n以下用户文件已保留：" + string.Join("、", kept);
            return new InstallResult(true, message);
        }
        catch (Exception ex)
        {
            return new InstallResult(false, $"卸载 NeoUMM 失败：{ex.Message}");
        }
    }

    private BackupManifest? CreateBackup()
    {
        var umm = _loader.Detect();
        var status = Detect();
        var previousKind = umm.IsInstalled && !status.Active ? "Umm" : status.Active ? "NeoUmm" : "None";

        var manifest = new BackupManifest
        {
            PreviousKind = previousKind,
            HasRuntime = Directory.Exists(RuntimePath),
            HasWinhttp = File.Exists(WinhttpPath),
            HasDoorstop = File.Exists(DoorstopConfigPath),
            CreatedAt = DateTime.UtcNow.ToString("O"),
        };

        if (Directory.Exists(BackupRoot)) TryDeleteDirectory(BackupRoot);
        Directory.CreateDirectory(BackupStatePath);
        if (manifest.HasRuntime) CopyDirectory(RuntimePath, Path.Combine(BackupStatePath, "runtime"));
        if (manifest.HasWinhttp) File.Copy(WinhttpPath, Path.Combine(BackupStatePath, "winhttp.dll"), true);
        if (manifest.HasDoorstop) File.Copy(DoorstopConfigPath, Path.Combine(BackupStatePath, "doorstop_config.ini"), true);
        SaveManifest(manifest);
        return manifest;
    }

    private void RestoreProxyAndConfig(BackupManifest manifest, bool forceRemoveNew = false)
    {
        if (manifest.HasWinhttp && File.Exists(Path.Combine(BackupStatePath, "winhttp.dll")))
        {
            File.Copy(Path.Combine(BackupStatePath, "winhttp.dll"), WinhttpPath, true);
        }
        else if (File.Exists(WinhttpPath) &&
                 (forceRemoveNew ||
                  manifest.DeployedWinhttpSha256 is { } hash &&
                  string.Equals(Sha256Of(WinhttpPath), hash, StringComparison.OrdinalIgnoreCase)))
        {
            File.Delete(WinhttpPath);
        }

        if (manifest.HasDoorstop && File.Exists(Path.Combine(BackupStatePath, "doorstop_config.ini")))
        {
            File.Copy(Path.Combine(BackupStatePath, "doorstop_config.ini"), DoorstopConfigPath, true);
        }
        else if (File.Exists(DoorstopConfigPath) && (forceRemoveNew || DoorstopPointsToRuntime()))
        {
            File.Delete(DoorstopConfigPath);
        }
    }

    private void RemoveDeployedProxyAndConfig()
    {
        if (File.Exists(WinhttpPath))
        {
            var bundled = Path.Combine(BundledPath, "winhttp.dll");
            if (File.Exists(bundled) && FilesEqual(bundled, WinhttpPath)) File.Delete(WinhttpPath);
        }
        if (File.Exists(DoorstopConfigPath) && DoorstopPointsToRuntime())
            File.Delete(DoorstopConfigPath);
    }

    private List<string> RemoveBundledRuntimeFiles()
    {
        if (!Directory.Exists(RuntimePath)) return [];

        var bundledRuntime = Path.Combine(BundledPath, RuntimeFolderName);
        if (!Directory.Exists(bundledRuntime)) return [];

        foreach (var source in Directory.EnumerateFiles(bundledRuntime, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(bundledRuntime, source);
            var target = Path.Combine(RuntimePath, relative);
            TryDeleteFile(target);
        }

        // 只清理空目录，保留 Params.xml / Log.txt / 用户配置等非内置文件。
        foreach (var dir in Directory.EnumerateDirectories(RuntimePath, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            }
            catch
            {
                // 忽略
            }
        }

        var kept = Directory.Exists(RuntimePath)
            ? Directory.EnumerateFiles(RuntimePath, "*", SearchOption.AllDirectories)
                .Select(Path.GetFileName).Where(n => n is not null).Select(n => n!).ToList()
            : [];
        try
        {
            if (Directory.Exists(RuntimePath) && !Directory.EnumerateFileSystemEntries(RuntimePath).Any())
                Directory.Delete(RuntimePath);
        }
        catch
        {
            // 忽略
        }
        return kept;
    }

    private string? ValidateBundled()
    {
        var dll = Path.Combine(BundledPath, RuntimeFolderName, "UnityModManager.dll");
        var proxy = Path.Combine(BundledPath, "winhttp.dll");
        if (!File.Exists(dll) || new FileInfo(dll).Length == 0)
            return "测试版缺少 NeoUMM 运行时文件，请重新构建。";
        if (!File.Exists(proxy) || !LoaderService.IsValidNativePe(proxy, is64Bit: true))
            return "测试版缺少有效的 NeoUMM 代理组件。";
        return null;
    }

    private void CheckPaths()
    {
        string[] paths =
        [
            Path.Combine(_loader.GamePath, _loader.DataFolderName), _loader.ManagedPath, RuntimePath,
            WinhttpPath, DoorstopConfigPath, Path.Combine(RuntimePath, "UnityModManager.dll"),
        ];
        foreach (var path in paths)
        {
            if (new FileInfo(path).LinkTarget != null)
                throw new IOException($"加载器路径是符号链接或目录联接，请先检查：{path}");
        }
    }

    private bool DoorstopPointsToRuntime()
    {
        try
        {
            if (!File.Exists(DoorstopConfigPath)) return false;
            foreach (var line in File.ReadLines(DoorstopConfigPath))
            {
                var sep = line.IndexOf('=');
                if (sep < 0 || !line[..sep].Trim().Equals("target_assembly", StringComparison.OrdinalIgnoreCase)) continue;
                var target = line[(sep + 1)..].Trim().Trim('"').Replace('\\', '/').TrimStart('.', '/');
                return target.Equals("UnityModManager/UnityModManager.dll", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // 读不了按未激活处理
        }
        return false;
    }

    private BackupManifest? ReadManifest()
    {
        try
        {
            if (!File.Exists(ManifestPath)) return null;
            return JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(ManifestPath));
        }
        catch
        {
            return null;
        }
    }

    private void SaveManifest(BackupManifest manifest)
    {
        Directory.CreateDirectory(BackupRoot);
        File.WriteAllText(ManifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string PathHash(string path)
    {
        var normalized = SteamGameLocator.NormalizePath(path).ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16].ToLowerInvariant();
    }

    private static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool FilesEqual(string a, string b) =>
        new FileInfo(a).Length == new FileInfo(b).Length && Sha256Of(a) == Sha256Of(b);

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, dir);
            Directory.CreateDirectory(Path.Combine(destination, rel));
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
            // 忽略清理失败
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 忽略清理失败
        }
    }
}
