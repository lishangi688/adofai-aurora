using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace AdofaiModManager.Services;

/// <summary>加载器当前状态。</summary>
public sealed class LoaderStatus
{
    public bool GameExists { get; init; }

    public bool LoaderFolderExists { get; init; }

    public bool LoaderDllExists { get; init; }

    internal bool HasManagedComponents { get; init; }

    public string? LoaderVersion { get; init; }

    public bool WinhttpExists { get; init; }

    public bool DoorstopConfigExists { get; init; }

    public bool Is64BitGame { get; init; }

    public string[] LegacyBackups { get; init; } = [];

    /// <summary>DoorstopProxy 方式是否已完整安装。</summary>
    public bool IsInstalled => GameExists && LoaderDllExists && WinhttpExists && DoorstopConfigExists;

    /// <summary>有部分文件但不算完整安装。</summary>
    public bool IsPartial =>
        GameExists && !IsInstalled && (LoaderDllExists || WinhttpExists || DoorstopConfigExists || HasManagedComponents);
}

/// <summary>
/// 接管 UMM 游戏加载器：检测 / 安装(DoorstopProxy) / 卸载。
/// </summary>
public sealed class LoaderService
{
    private static readonly string[] LoaderFiles =
    [
        "UnityModManager.dll",
        "0Harmony.dll",
        "dnlib.dll",
        "UnityModManager.xml",
    ];

    public string GamePath { get; }

    public string ExecutablePath { get; }

    public string DataFolderName { get; }

    public string ManagedPath { get; }

    public string LoaderPath { get; }

    public string WinhttpPath { get; }

    public string DoorstopConfigPath { get; }

    public LoaderService(string gamePath)
    {
        GamePath = gamePath;
        ExecutablePath = Path.Combine(gamePath, SteamGameLocator.GameExeName);
        DataFolderName = Path.GetFileNameWithoutExtension(SteamGameLocator.GameExeName) + "_Data";
        ManagedPath = Path.Combine(gamePath, DataFolderName, "Managed");
        LoaderPath = Path.Combine(ManagedPath, "UnityModManager");
        WinhttpPath = Path.Combine(gamePath, "winhttp.dll");
        DoorstopConfigPath = Path.Combine(gamePath, "doorstop_config.ini");
    }

    public LoaderStatus Detect()
    {
        var loaderDll = Path.Combine(LoaderPath, "UnityModManager.dll");

        string[] legacy = [];
        try
        {
            if (Directory.Exists(ManagedPath))
            {
                legacy = Directory.GetFiles(ManagedPath, "*.original_", SearchOption.TopDirectoryOnly);
            }
        }
        catch
        {
            // 忽略
        }

        // 恢复其它加载器后代理仍在磁盘上。用与卸载相同的判断，避免把它误报为 UMM 残留。
        var configIsOurs = File.Exists(DoorstopConfigPath) && DoorstopConfigLooksLikeOurs();
        return new LoaderStatus
        {
            GameExists = File.Exists(ExecutablePath),
            LoaderFolderExists = Directory.Exists(LoaderPath),
            LoaderDllExists = File.Exists(loaderDll),
            HasManagedComponents = LoaderFiles.Any(name => File.Exists(Path.Combine(LoaderPath, name))),
            LoaderVersion = ReadLoaderVersion(loaderDll),
            WinhttpExists = File.Exists(WinhttpPath) && WinhttpLooksLikeOurs(),
            DoorstopConfigExists = configIsOurs,
            Is64BitGame = Is64BitExecutable(ExecutablePath),
            LegacyBackups = legacy,
        };
    }

    /// <summary>从指定内核目录部署加载器（DoorstopProxy 方式）。</summary>
    public InstallResult DeployFromDirectory(string kernelDirectory)
    {
        if (!File.Exists(ExecutablePath))
        {
            return new InstallResult(false, $"没找到游戏主程序：{ExecutablePath}");
        }

        if (!Directory.Exists(kernelDirectory))
        {
            return new InstallResult(false, $"内核目录不存在：{kernelDirectory}");
        }

        if (new NeoUmmService(this).Detect().Active)
        {
            return new InstallResult(false, "当前启用了 NeoUMM 测试版加载器，请先在「UMM 环境」切回之前的加载器，再安装或更新 UMM。");
        }

        // 游戏运行时 winhttp.dll / UnityModManager.dll 都被占用，复制到一半失败会留下新旧混杂的加载器
        if (SteamGameLocator.IsGameRunning())
        {
            return new InstallResult(false, SteamGameLocator.GameRunningMessage);
        }

        // 所有前置检查都要在第一次写入之前做完：以前先复制了 UnityModManager.dll 才发现缺注入组件，
        // 游戏里会留下"新的 UMM + 旧的注入器"
        var is64 = Is64BitExecutable(ExecutablePath);
        if (ValidateKernelDirectory(kernelDirectory, is64) is { } invalid)
        {
            return new InstallResult(false, invalid);
        }

        var winhttpSource = Path.Combine(kernelDirectory, is64 ? "winhttp_x64.dll" : "winhttp_x86.dll");

        using var writeLease = LaunchGate.TryEnterWrite(out var gameRunning);
        if (writeLease is null)
        {
            return new InstallResult(false, gameRunning ? SteamGameLocator.GameRunningMessage : LaunchGate.StartingMessage);
        }
        using var criticalWork = CriticalWork.TryBegin("安装或修复 UMM 加载器");
        if (criticalWork is null) return new(false, CriticalWork.ExitMessage);

        try
        {
            CheckLoaderPaths();
            // 其它加载器（BepInEx 等）同样用 winhttp.dll + doorstop_config.ini：
            // 不是 Aurora 装的就先备份，卸载 UMM 加载器时再恢复。必须在任何写入之前判断。
            var backedUp = new List<string>();
            var configIsOurs = File.Exists(DoorstopConfigPath) && DoorstopConfigLooksLikeOurs();
            var (manifestExists, backups) = ReadBackupManifest();
            if (manifestExists && backups is null)
            {
                // 损坏记录的副本先保留，下面用新记录接管；保存失败时拒绝继续覆盖。
                if (!KeepUnresolvedBackupManifest())
                    throw new IOException("无法保留损坏的代理备份记录，已停止部署以保留原文件。");
            }
            var winhttpBackup = backups?.WinhttpBackup;
            var doorstopBackup = backups?.DoorstopBackup;
            if (!manifestExists && !File.Exists(UnresolvedBackupManifestPath) && !File.Exists(LoaderStatePath))
            {
                // 只有从未完成过新版部署的旧版 Aurora 才登记固定后缀备份；
                // 完成过新版部署后即使 manifest 已删除，也不能再重新启用历史备份。
                var legacyWinhttp = WinhttpPath + ".amm-backup";
                var legacyDoorstop = DoorstopConfigPath + ".amm-backup";
                if (winhttpBackup is null && File.Exists(legacyWinhttp)) winhttpBackup = Path.GetFileName(legacyWinhttp);
                if (doorstopBackup is null && File.Exists(legacyDoorstop)) doorstopBackup = Path.GetFileName(legacyDoorstop);
            }

            if (File.Exists(WinhttpPath) && !WinhttpLooksLikeOurs())
            {
                winhttpBackup = BackupForeignFile(WinhttpPath);
                backedUp.Add(winhttpBackup);
            }

            if (File.Exists(DoorstopConfigPath) && !configIsOurs)
            {
                doorstopBackup = BackupForeignFile(DoorstopConfigPath);
                backedUp.Add(doorstopBackup);
            }

            Directory.CreateDirectory(LoaderPath);
            // 新版部署始终写 manifest（即使两个备份字段为空），避免下次卸载被误判为旧版而回退历史备份。
            WriteBackupManifest(winhttpBackup, doorstopBackup);
            File.WriteAllText(LoaderStatePath, "modern", new UTF8Encoding(false));

            foreach (var name in LoaderFiles)
            {
                var source = Path.Combine(kernelDirectory, name);
                if (File.Exists(source))
                {
                    File.Copy(source, Path.Combine(LoaderPath, name), true);
                }
            }

            // 游戏配置：已存在则不覆盖；否则用内核包里的，再退回软件内置的
            var configTarget = Path.Combine(LoaderPath, "Config.xml");
            if (!File.Exists(configTarget))
            {
                var configSource = Path.Combine(kernelDirectory, "Config.xml");
                if (File.Exists(configSource))
                {
                    File.Copy(configSource, configTarget, true);
                }
                else
                {
                    var bundledConfig = Path.Combine(AppContext.BaseDirectory, "Resources", "UmmLoader", "Config.xml");
                    if (File.Exists(bundledConfig))
                    {
                        File.Copy(bundledConfig, configTarget, true);
                    }
                }
            }

            File.Copy(winhttpSource, WinhttpPath, true);

            // 记下这次部署的 winhttp 哈希：资源站 / 本地导入的内核和内置的不是同一个文件，
            // 卸载时靠它认出"这是 Aurora 装的"
            File.WriteAllText(DeployMarkerPath, Sha256Of(WinhttpPath), new UTF8Encoding(false));

            // Doorstop 配置
            var target = $"{DataFolderName}\\Managed\\UnityModManager\\UnityModManager.dll";
            var ini = $"[General]\r\nenabled = true\r\ntarget_assembly = {target}\r\n";
            File.WriteAllText(DoorstopConfigPath, ini, new UTF8Encoding(false));

            var message = "UMM 加载器部署完成。现在可以启动游戏了。";
            if (backedUp.Count > 0)
            {
                message += $"\n检测到其它加载器（例如 BepInEx）的文件，已备份为：{string.Join("、", backedUp)}。"
                           + "卸载 UMM 加载器时会自动恢复。";
            }

            return new InstallResult(true, message);
        }
        catch (Exception ex)
        {
            return new InstallResult(false, $"部署失败：{ex.Message}");
        }
    }

    /// <summary>部署时记录 winhttp 哈希的文件（放在 UnityModManager 目录里，卸载时一起删掉）。</summary>
    private string DeployMarkerPath => Path.Combine(LoaderPath, "aurora-winhttp.sha256");

    private string BackupManifestPath => Path.Combine(LoaderPath, "aurora-loader-backups.json");

    /// <summary>记录此目录已经使用新版 manifest 管理；卸载后保留，防止重新登记旧版历史备份。</summary>
    private string LoaderStatePath => Path.Combine(GamePath, "aurora-loader.state");

    private sealed class LoaderBackups
    {
        public string? WinhttpBackup { get; set; }
        public string? DoorstopBackup { get; set; }
    }

    private (bool Exists, LoaderBackups? Data) ReadBackupManifest()
    {
        if (!File.Exists(BackupManifestPath)) return (false, null);
        try
        {
            return (true, JsonSerializer.Deserialize<LoaderBackups>(File.ReadAllText(BackupManifestPath)));
        }
        catch
        {
            return (true, null);
        }
    }

    private void WriteBackupManifest(string? winhttpBackup, string? doorstopBackup)
    {
        var temp = BackupManifestPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new LoaderBackups
            {
                WinhttpBackup = winhttpBackup,
                DoorstopBackup = doorstopBackup,
            }), new UTF8Encoding(false));
            File.Move(temp, BackupManifestPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private string UnresolvedBackupManifestPath => Path.Combine(GamePath, "aurora-loader-backups.unresolved.json");

    private bool KeepUnresolvedBackupManifest()
    {
        try
        {
            if (!File.Exists(BackupManifestPath)) return true;
            File.Copy(BackupManifestPath, UnresolvedBackupManifestPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppPaths.AppendDebugLog($"[loader] 无法保留未恢复的备份记录：{ex.Message}");
            return false;
        }
    }

    private string? ResolveBackupFile(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) ||
            !string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal))
        {
            return null;
        }

        var path = Path.Combine(GamePath, name);
        return File.Exists(path) ? path : null;
    }

    /// <summary>部署所需组件校验；导入内核缓存和真正部署前共用，避免不完整包覆盖可用缓存。</summary>
    internal static string? ValidateKernelDirectory(string kernelDirectory, bool is64Bit)
    {
        var unity = Path.Combine(kernelDirectory, "UnityModManager.dll");
        if (!File.Exists(unity) || new FileInfo(unity).Length == 0)
        {
            return "内核缺少有效的 UnityModManager.dll，不是有效的内核包。";
        }

        var winhttp = is64Bit ? "winhttp_x64.dll" : "winhttp_x86.dll";
        var proxy = Path.Combine(kernelDirectory, winhttp);
        if (!File.Exists(proxy))
        {
            return $"内核缺少注入组件：{winhttp}";
        }
        if (!IsValidNativePe(proxy, is64Bit))
        {
            return $"内核的注入组件无效：{winhttp}";
        }

        return null;
    }

    internal static bool IsValidNativePe(string path, bool is64Bit)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length < 0x40) return false;
            using var reader = new BinaryReader(stream);
            if (reader.ReadUInt16() != 0x5A4D) return false;
            stream.Position = 0x3C;
            var peOffset = reader.ReadInt32();
            if (peOffset <= 0 || peOffset + 6 > stream.Length) return false;
            stream.Position = peOffset;
            if (reader.ReadUInt32() != 0x00004550) return false;
            var machine = reader.ReadUInt16();
            return is64Bit ? machine == 0x8664 : machine == 0x14C;
        }
        catch
        {
            return false;
        }
    }

    private void CheckLoaderPaths()
    {
        // Steam 库可以是目录联接，但不允许加载器的子目录把写入或删除引向另一个实例。
        string[] paths =
        [
            Path.Combine(GamePath, DataFolderName), ManagedPath, LoaderPath, WinhttpPath, DoorstopConfigPath,
            .. LoaderFiles.Select(name => Path.Combine(LoaderPath, name)),
            Path.Combine(LoaderPath, "Config.xml"), DeployMarkerPath, BackupManifestPath, LoaderStatePath,
        ];
        foreach (var path in paths)
        {
            if (new FileInfo(path).LinkTarget != null)
                throw new IOException($"加载器路径是符号链接或目录联接，请先检查：{path}");
        }
    }

    private void RemoveManagedComponents(bool keepBackupManifest = false)
    {
        // Params.xml 包含 Mod 启停和快捷键。用户还可能在这里存放自定义配置、日志及预设。
        // 只移除部署清单中的文件，Config.xml 仅在仍与内置默认文件一致时删除。
        var config = Path.Combine(LoaderPath, "Config.xml");
        var bundled = Path.Combine(AppContext.BaseDirectory, "Resources", "UmmLoader", "Config.xml");
        if (File.Exists(config) && File.Exists(bundled) && FilesEqual(config, bundled))
            File.Delete(config);
        foreach (var name in LoaderFiles) File.Delete(Path.Combine(LoaderPath, name));
        File.Delete(DeployMarkerPath);
        if (!keepBackupManifest) File.Delete(BackupManifestPath);
        if (!Directory.EnumerateFileSystemEntries(LoaderPath).Any()) Directory.Delete(LoaderPath);
    }

    /// <summary>把不是 Aurora 装的文件备份成 *.amm-backup（已有备份时不覆盖，另起一个带时间的名字）。</summary>
    private static string BackupForeignFile(string path)
    {
        var backup = path + ".amm-backup";
        if (File.Exists(backup))
        {
            backup = $"{path}.amm-backup-{DateTime.Now:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
        }

        File.Copy(path, backup, false);
        return Path.GetFileName(backup);
    }

    private static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    /// <summary>卸载加载器。</summary>
    public InstallResult Uninstall()
    {
        if (SteamGameLocator.IsGameRunning())
        {
            return new InstallResult(false, SteamGameLocator.GameRunningMessage);
        }

        if (new NeoUmmService(this).Detect().Active)
        {
            return new InstallResult(false, "当前启用了 NeoUMM 测试版加载器，请使用「卸载 NeoUMM」或先切回之前的加载器。");
        }

        using var writeLease = LaunchGate.TryEnterWrite(out var gameRunning);
        if (writeLease is null)
        {
            return new InstallResult(false, gameRunning ? SteamGameLocator.GameRunningMessage : LaunchGate.StartingMessage);
        }
        using var criticalWork = CriticalWork.TryBegin("卸载 UMM 加载器");
        if (criticalWork is null) return new(false, CriticalWork.ExitMessage);

        try
        {
            CheckLoaderPaths();
            var removed = new List<string>();
            var kept = new List<string>();

            // 只删"确实是 Aurora 写的"文件：
            // 有用户用 BepInEx 等其它加载器，它们也用 winhttp.dll / doorstop_config.ini，
            // 一律删掉会把别人的加载器搞坏。
            // 归属要在删任何东西之前一起判断（winhttp 的判断要参考 doorstop_config，也要读 UnityModManager 目录里的哈希记录）。
            var configIsOurs = File.Exists(DoorstopConfigPath) && DoorstopConfigLooksLikeOurs();
            var winhttpIsOurs = File.Exists(WinhttpPath) && WinhttpLooksLikeOurs();
            var (manifestExists, backups) = ReadBackupManifest();
            var manifestCorrupt = manifestExists && backups is null;
            var manifestUnresolved = manifestCorrupt;

            if (File.Exists(DoorstopConfigPath))
            {
                if (configIsOurs)
                {
                    File.Delete(DoorstopConfigPath);
                    removed.Add("doorstop_config.ini");
                }
                else
                {
                    kept.Add("doorstop_config.ini（不是 Aurora 写的）");
                }
            }

            if (File.Exists(WinhttpPath))
            {
                if (winhttpIsOurs)
                {
                    File.Delete(WinhttpPath);
                    removed.Add("winhttp.dll");
                }
                else
                {
                    kept.Add("winhttp.dll（不是 Aurora 装的）");
                }
            }

            // 部署时备份的其它加载器文件：有记录时只恢复当前部署记录的备份；
            // 只有从未写过备份记录的旧版本才允许退回固定后缀 *.amm-backup。
            foreach (var original in new[] { WinhttpPath, DoorstopConfigPath })
            {
                string? backup = null;
                if (manifestCorrupt)
                {
                    kept.Add("代理备份记录损坏，未自动恢复任何历史代理");
                    continue;
                }

                if (manifestExists)
                {
                    var recorded = original == WinhttpPath ? backups!.WinhttpBackup : backups!.DoorstopBackup;
                    if (string.IsNullOrWhiteSpace(recorded))
                    {
                        continue;
                    }

                    backup = ResolveBackupFile(recorded);
                    if (backup is null)
                    {
                        manifestUnresolved = true;
                        kept.Add($"{recorded}（记录中的备份不存在，未自动恢复）");
                        continue;
                    }
                }
                else
                {
                    if (File.Exists(UnresolvedBackupManifestPath))
                    {
                        manifestUnresolved = true;
                        kept.Add("检测到先前未恢复的备份记录，未自动使用旧版备份");
                        continue;
                    }
                    var legacy = original + ".amm-backup";
                    backup = File.Exists(legacy) ? legacy : null;
                    if (backup is null) continue;
                }

                if (File.Exists(original))
                {
                    manifestUnresolved = true;
                    kept.Add($"{Path.GetFileName(backup)}（原位置已有文件，未恢复）");
                    continue;
                }

                File.Move(backup, original);
                removed.Add($"（已恢复原 {Path.GetFileName(original)}）");
            }

            var keepBackupManifest = false;
            if (manifestUnresolved)
            {
                var saved = KeepUnresolvedBackupManifest();
                if (saved) kept.Add($"未恢复的备份记录已保存为 {Path.GetFileName(UnresolvedBackupManifestPath)}");
                else
                {
                    keepBackupManifest = true;
                    kept.Add("未恢复的备份记录无法另存，已保留原备份记录文件");
                }
            }

            if (Directory.Exists(LoaderPath))
            {
                RemoveManagedComponents(keepBackupManifest);
                removed.Add("UnityModManager 组件");
                if (Directory.Exists(LoaderPath)) kept.Add("UnityModManager 目录中的配置和其它文件");
            }

            var message = removed.Count == 0
                ? "没有找到需要卸载的加载器文件。"
                : "已卸载：" + string.Join("、", removed);

            if (kept.Count > 0)
            {
                message += "\n以下文件已保留：" + string.Join("、", kept);
            }

            var status = Detect();
            if (status.LegacyBackups.Length > 0)
            {
                message += $"\n⚠ 检测到 {status.LegacyBackups.Length} 个旧版（.original_）备份文件，"
                    + "这是 UMM 早期「Assembly 方式」留下的，需要谨慎处理，暂未自动还原。";
            }

            return new InstallResult(true, message);
        }
        catch (Exception ex)
        {
            return new InstallResult(false, $"卸载失败：{ex.Message}");
        }
    }

    /// <summary>doorstop_config.ini 是不是 Aurora 写的（内容里会指向 UnityModManager）。</summary>
    private bool DoorstopConfigLooksLikeOurs()
    {
        try
        {
            // 注释、目录名和其它配置项中也可能出现 UnityModManager，只认实际的加载目标。
            foreach (var line in File.ReadLines(DoorstopConfigPath))
            {
                var separator = line.IndexOf('=');
                if (separator < 0 || !line[..separator].Trim().Equals("target_assembly", StringComparison.OrdinalIgnoreCase))
                    continue;

                var target = line[(separator + 1)..].Trim().Trim('"').Replace('\\', '/');
                return Path.GetFileName(target).Equals("UnityModManager.dll", StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }
        catch
        {
            // 读不了就当不是我们的（宁可留着）
            return false;
        }
    }

    /// <summary>
    /// Aurora 以前内置过的 UMM 官方代理（0.32.5～0.33.4 共用同一份）。
    /// 更换内置内核的 winhttp 时，把旧文件的 SHA256 加到这里。
    /// </summary>
    private static readonly HashSet<string> HistoricalProxies = new(StringComparer.OrdinalIgnoreCase)
    {
        "8c6cdbc38836dee87e3368f5de1994d7c0ccebf29e4ce7aba3c0981f9375412c", // x64
        "cc643b54484f694a8e0e6641cac79d74141009afc9e24d826f6fd7fd48fd182a", // x86
    };

    /// <summary>
    /// winhttp.dll 是不是 Aurora 部署的那份：
    /// 和内置的逐字节比较，或者和部署时记下的哈希一致（资源站 / 本地导入的内核）。
    /// </summary>
    private bool WinhttpLooksLikeOurs()
    {
        try
        {
            // 部署后其它加载器可能只换掉代理。只要有部署记录，就以实际内容为准。
            if (File.Exists(DeployMarkerPath))
            {
                return string.Equals(File.ReadAllText(DeployMarkerPath).Trim(), Sha256Of(WinhttpPath), StringComparison.OrdinalIgnoreCase);
            }

            // 没有部署记录的早期安装不再仅凭 doorstop_config 指向 UMM 就当成本身的代理：
            // 第三方只替换 winhttp.dll、保留配置时，误删代理会破坏其它加载器。未知代理按保守策略保留。
            // 内置内核升级后，旧版本部署的代理和现在内置的不同，要认得历史上内置过的那一份，
            // 否则早期安装会被误判为"不完整"，升级前也不会备份，之后无法回滚。
            if (HistoricalProxies.Contains(Sha256Of(WinhttpPath))) return true;

            foreach (var name in new[] { "winhttp_x64.dll", "winhttp_x86.dll" })
            {
                var candidate = Path.Combine(AppContext.BaseDirectory, "Resources", "UmmLoader", name);
                if (File.Exists(candidate) && FilesEqual(candidate, WinhttpPath))
                {
                    return true;
                }
            }
        }
        catch
        {
            // 判断不了就当不是我们的（宁可留着）
        }

        return false;
    }

    private static bool FilesEqual(string a, string b)
    {
        return new FileInfo(a).Length == new FileInfo(b).Length && Sha256Of(a) == Sha256Of(b);
    }

    public void LaunchGame()
    {
        try
        {
            Process.Start(new ProcessStartInfo($"steam://rungameid/{SteamGameLocator.AppId}")
            {
                UseShellExecute = true,
            });
        }
        catch
        {
            LaunchGameDirectly();
        }
    }

    /// <summary>
    /// 直接运行游戏 exe（不经过 Steam）。
    ///
    /// 优点：启动更快、不必等 Steam 界面，且加载器注入照样生效
    ///（Doorstop 是靠 winhttp.dll 代理在进程启动时注入的，与是不是 Steam 启动无关）。
    /// 注意：不走 Steam 时，成就 / 云存档 / 时长统计可能不同步，建议 Steam 已在运行时使用。
    /// </summary>
    public void LaunchGameDirectly()
    {
        Process.Start(new ProcessStartInfo(ExecutablePath)
        {
            UseShellExecute = true,
            WorkingDirectory = GamePath,
        });
    }

    private static string? ReadLoaderVersion(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            return AssemblyName.GetAssemblyName(path).Version?.ToString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读取 PE 头判断游戏主程序是不是 64 位。</summary>
    private static bool Is64BitExecutable(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var reader = new BinaryReader(fs);

            if (fs.Length < 0x40 || reader.ReadUInt16() != 0x5A4D)
            {
                return true; // 不是 MZ，默认按 64 位处理
            }

            fs.Position = 0x3C;
            var peOffset = reader.ReadInt32();
            if (peOffset <= 0 || peOffset + 6 > fs.Length)
            {
                return true;
            }

            fs.Position = peOffset + 4;
            var machine = reader.ReadUInt16();
            return machine == 0x8664;
        }
        catch
        {
            return true;
        }
    }
}
