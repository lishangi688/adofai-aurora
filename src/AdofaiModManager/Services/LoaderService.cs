using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Xml.Linq;

namespace AdofaiModManager.Services;

/// <summary>加载器当前状态。</summary>
public sealed class LoaderStatus
{
    public bool GameExists { get; init; }

    public bool LoaderFolderExists { get; init; }

    public bool LoaderDllExists { get; init; }

    internal bool HasManagedComponents { get; init; }

    public bool DependenciesExist { get; init; } = true;

    public string? LoaderVersion { get; init; }

    public bool WinhttpExists { get; init; }

    public bool NativeLibraryExists { get; init; }

    public bool DoorstopConfigExists { get; init; }

    public bool Is64BitGame { get; init; }

    public string[] LegacyBackups { get; init; } = [];

    /// <summary>DoorstopProxy 方式是否已完整安装。</summary>
    public bool IsInstalled => GameExists && LoaderDllExists && DependenciesExist &&
                               (WinhttpExists || NativeLibraryExists) && DoorstopConfigExists;

    /// <summary>卸载时保留用户的 Params.xml，只有空目录或设置文件不算安装残留。</summary>
    public bool IsPartial =>
        GameExists && !IsInstalled && (LoaderDllExists || WinhttpExists || NativeLibraryExists || DoorstopConfigExists ||
                                       HasManagedComponents);
}

/// <summary>
/// 接管 UMM 游戏加载器：检测 / 安装(DoorstopProxy) / 卸载。
/// </summary>
public sealed class LoaderService
{
    private const string NativeScript = "aurora-umm.sh";
    private const string NativeLibrary = "libdoorstop.so";
    private static readonly string BundledPath = Path.Combine(AppContext.BaseDirectory, "Resources", "UmmLoader");

    private static readonly string[] ManagedDependencies = ["0Harmony.dll", "dnlib.dll"];
    private static readonly string[] LoaderFiles =
    [
        "UnityModManager.dll",
        .. ManagedDependencies,
        "UnityModManager.xml",
    ];

    public string GamePath { get; }

    public string ExecutablePath { get; }

    public string DataFolderName { get; }

    public string ManagedPath { get; }

    public string LoaderPath { get; }

    public string WinhttpPath { get; }

    public bool IsNativeLinux { get; }

    public string NativeLibraryPath => Path.Combine(LoaderPath, NativeLibrary);

    public string DoorstopConfigPath { get; }

    /// <summary>Steam 已经运行时不会继承 Aurora 的环境变量，需要在游戏属性里单独设置。</summary>
    public string SteamLaunchOptions => IsNativeLinux
        ? $"sh ./{NativeScript} %command%"
        : OperatingSystem.IsLinux() ? "WINEDLLOVERRIDES=\"winhttp=n,b\" %command%" : "";

    internal string SteamHint => OperatingSystem.IsLinux()
        ? $"\n使用 Steam 时，请在游戏属性中设置启动选项：\n{SteamLaunchOptions}"
        : "";

    public LoaderService(string gamePath)
    {
        GamePath = gamePath;
        ExecutablePath = SteamGameLocator.ExecutablePath(gamePath);
        IsNativeLinux = OperatingSystem.IsLinux() && !SteamGameLocator.IsProton(gamePath);
        var dataPath = SteamGameLocator.DataPath(gamePath);
        DataFolderName = Path.GetFileName(dataPath);
        ManagedPath = Path.Combine(dataPath, "Managed");
        LoaderPath = Path.Combine(ManagedPath, "UnityModManager");
        WinhttpPath = Path.Combine(gamePath, "winhttp.dll");
        DoorstopConfigPath = Path.Combine(gamePath, IsNativeLinux ? NativeScript : "doorstop_config.ini");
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
        var configIsOurs = IsNativeLinux ? HasNativeScript() :
            File.Exists(DoorstopConfigPath) && DoorstopConfigLooksLikeOurs();
        return new LoaderStatus
        {
            GameExists = File.Exists(ExecutablePath),
            LoaderFolderExists = Directory.Exists(LoaderPath),
            LoaderDllExists = File.Exists(loaderDll),
            HasManagedComponents = LoaderFiles.Any(name => File.Exists(Path.Combine(LoaderPath, name))),
            DependenciesExist = !OperatingSystem.IsLinux() ||
                (File.Exists(Path.Combine(LoaderPath, "Config.xml")) &&
                 ManagedDependencies.All(name => File.Exists(Path.Combine(LoaderPath, name)))),
            LoaderVersion = ReadLoaderVersion(loaderDll),
            WinhttpExists = !IsNativeLinux && File.Exists(WinhttpPath) && WinhttpLooksLikeOurs(configIsOurs),
            NativeLibraryExists = IsNativeLinux && File.Exists(NativeLibraryPath),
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

        // 游戏运行时 winhttp.dll / UnityModManager.dll 都被占用，复制到一半失败会留下新旧混杂的加载器
        if (SteamGameLocator.IsGameRunning())
        {
            return new InstallResult(false, SteamGameLocator.GameRunningMessage);
        }

        // 所有前置检查都要在第一次写入之前做完：以前先复制了 UnityModManager.dll 才发现缺注入组件，
        // 游戏里会留下"新的 UMM + 旧的注入器"
        if (!File.Exists(Path.Combine(kernelDirectory, "UnityModManager.dll")))
        {
            return new InstallResult(false, "内核缺少 UnityModManager.dll，不是有效的内核包。");
        }

        // 资源站和旧版备份常只打包 Windows 代理。原生游戏使用和启动脚本同一版的 Linux 共享库。
        var proxyName = IsNativeLinux
            ? "libdoorstop_x64.so"
            : Is64BitExecutable(ExecutablePath) ? "winhttp_x64.dll" : "winhttp_x86.dll";
        var proxySource = Path.Combine(kernelDirectory, proxyName);
        if (IsNativeLinux || (OperatingSystem.IsLinux() && !File.Exists(proxySource)))
        {
            // 同一份内核缓存可在原生和 Proton 实例间共用。原生快照没有 winhttp，回滚到它时使用内置代理。
            proxySource = Path.Combine(BundledPath, proxyName);
        }

        if (!File.Exists(proxySource))
        {
            return new InstallResult(false, $"内核缺少注入组件：{Path.GetFileName(proxySource)}");
        }

        using var criticalWork = CriticalWork.Begin("安装或修复 UMM 加载器");

        try
        {
            CheckLoaderPaths();
            if (OperatingSystem.IsLinux())
            {
                var missing = ManagedDependencies.FirstOrDefault(name => !File.Exists(Path.Combine(kernelDirectory, name)));
                if (missing is not null)
                {
                    return new InstallResult(false, $"内核缺少托管组件：{missing}");
                }

                if (!Directory.Exists(ManagedPath) || File.Exists(Path.Combine(GamePath, IsNativeLinux ? "libil2cpp.so" : "GameAssembly.dll")))
                {
                    return new InstallResult(false, "未检测到可用的 Unity Mono 游戏目录。请检查游戏文件，UMM 不支持 IL2CPP 版本。");
                }
            }

            if (IsNativeLinux)
            {
                return DeployNative(kernelDirectory, proxySource);
            }

            // 其它加载器（BepInEx 等）同样用 winhttp.dll + doorstop_config.ini：
            // 不是 Aurora 装的就先备份，卸载 UMM 加载器时再恢复。必须在任何写入之前判断。
            var backedUp = new List<string>();
            var configIsOurs = File.Exists(DoorstopConfigPath) && DoorstopConfigLooksLikeOurs();

            if (File.Exists(WinhttpPath) && !WinhttpLooksLikeOurs(configIsOurs))
            {
                backedUp.Add(BackupForeignFile(WinhttpPath));
            }

            if (File.Exists(DoorstopConfigPath) && !configIsOurs)
            {
                backedUp.Add(BackupForeignFile(DoorstopConfigPath));
            }

            CopyLoaderFiles(kernelDirectory);
            File.Copy(proxySource, WinhttpPath, true);

            // 记下这次部署的 winhttp 哈希：资源站 / 本地导入的内核和内置的不是同一个文件，
            // 卸载时靠它认出"这是 Aurora 装的"
            File.WriteAllText(DeployMarkerPath, Sha256Of(WinhttpPath), new UTF8Encoding(false));

            // Doorstop 配置
            var target = $"{DataFolderName}\\Managed\\UnityModManager\\UnityModManager.dll";
            var ini = $"[General]\r\nenabled = true\r\ntarget_assembly = {target}\r\n";
            File.WriteAllText(DoorstopConfigPath, ini, new UTF8Encoding(false));

            var message = "UMM 加载器部署完成。" + (OperatingSystem.IsLinux() ? SteamHint : "现在可以启动游戏了。");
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

    // Steam 库本身可以是符号链接。进入游戏目录后不能再跟随链接写入或递归删除其他目录。
    private void CheckLoaderPaths()
    {
        string[] paths =
        [
            Path.Combine(GamePath, DataFolderName), ManagedPath, LoaderPath, DoorstopConfigPath,
            IsNativeLinux ? NativeLibraryPath : WinhttpPath,
            .. LoaderFiles.Select(name => Path.Combine(LoaderPath, name)),
            Path.Combine(LoaderPath, "Config.xml"), DeployMarkerPath,
        ];
        foreach (var path in paths)
        {
            if (new FileInfo(path).LinkTarget is not null)
            {
                throw new IOException($"加载器路径是符号链接或目录联接，请先检查：{path}");
            }
        }
    }

    private void CopyLoaderFiles(string kernelDirectory)
    {
        // Linux 内核缓存可跨实例共用。首次写入时修正文件名，已有配置保持原样。
        var target = Path.Combine(LoaderPath, "Config.xml");
        var config = Path.Combine(kernelDirectory, "Config.xml");
        if (!File.Exists(config)) config = Path.Combine(BundledPath, "Config.xml");
        var linuxConfig = OperatingSystem.IsLinux() && !File.Exists(target) ? LinuxConfig(config) : null;

        Directory.CreateDirectory(LoaderPath);
        foreach (var name in LoaderFiles)
        {
            var source = Path.Combine(kernelDirectory, name);
            if (File.Exists(source))
            {
                File.Copy(source, Path.Combine(LoaderPath, name), true);
            }
        }

        if (linuxConfig is not null)
        {
            File.WriteAllBytes(target, linuxConfig);
        }
        else if (!File.Exists(target) && File.Exists(config))
        {
            File.Copy(config, target);
        }
    }

    private byte[] LinuxConfig(string config)
    {
        var doc = XDocument.Load(config);
        // 官方安装器有时包含面向多款游戏的配置列表，不能把这种列表直接写进游戏。
        if (doc.Root?.Name != "Config" || (string?)doc.Root.Attribute("Name") != SteamGameLocator.GameFolderName)
        {
            doc = XDocument.Load(Path.Combine(BundledPath, "Config.xml"));
        }

        doc.Root!.SetElementValue("GameExe", Path.GetFileName(ExecutablePath));
        using var stream = new MemoryStream();
        doc.Save(stream);
        return stream.ToArray();
    }

    // 只移除部署的组件和未经修改的默认配置。保留 Params.xml、日志及用户自备文件。
    private void RemoveManagedComponents()
    {
        if (!Directory.Exists(LoaderPath)) return;
        var config = Path.Combine(LoaderPath, "Config.xml");
        var bundled = Path.Combine(BundledPath, "Config.xml");
        if (File.Exists(config) && File.Exists(bundled))
        {
            var defaults = OperatingSystem.IsLinux() ? LinuxConfig(bundled) : File.ReadAllBytes(bundled);
            if (new FileInfo(config).Length == defaults.Length && File.ReadAllBytes(config).AsSpan().SequenceEqual(defaults))
            {
                File.Delete(config);
            }
        }

        foreach (var name in LoaderFiles)
        {
            File.Delete(Path.Combine(LoaderPath, name));
        }
        File.Delete(IsNativeLinux ? NativeLibraryPath : DeployMarkerPath);
        if (!Directory.EnumerateFileSystemEntries(LoaderPath).Any())
        {
            Directory.Delete(LoaderPath);
        }
    }

    // Windows 开发机可能把脚本检出为 CRLF。部署前统一成 LF，并在直接启动时只用已知的脚本。
    private static string NativeScriptText => File.ReadAllText(Path.Combine(BundledPath, NativeScript)).ReplaceLineEndings("\n");

    private bool HasNativeScript()
    {
        try
        {
            var file = new FileInfo(DoorstopConfigPath);
            return file.Exists && file.LinkTarget is null && file.Length < 64 * 1024 &&
                   File.ReadAllText(DoorstopConfigPath) == NativeScriptText;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppPaths.AppendDebugLog($"[loader] 无法读取启动脚本：{ex.Message}");
            return false;
        }
    }

    private InstallResult DeployNative(string kernelDirectory, string proxySource)
    {
        if (Directory.Exists(DoorstopConfigPath) || (File.Exists(DoorstopConfigPath) && !HasNativeScript()))
        {
            return new InstallResult(false, $"{NativeScript} 已被修改或不属于 Aurora，请先备份并移开该文件。");
        }

        var script = NativeScriptText;
        // 其他加载器也使用游戏根目录的 libdoorstop.so / run.sh。Aurora 的库放入 UMM 自己的目录。
        CopyLoaderFiles(kernelDirectory);
        File.Copy(proxySource, NativeLibraryPath, true);
        AppPaths.WriteAllTextAtomic(DoorstopConfigPath, script);
        return new InstallResult(true, $"UMM 加载器部署完成。直接启动时自动加载。{SteamHint}");
    }

    /// <summary>部署时记录 winhttp 哈希的文件（放在 UnityModManager 目录里，卸载时一起删掉）。</summary>
    private string DeployMarkerPath => Path.Combine(LoaderPath, "aurora-winhttp.sha256");

    /// <summary>把不是 Aurora 装的文件备份成 *.amm-backup（已有备份时不覆盖，另起一个带时间的名字）。</summary>
    private static string BackupForeignFile(string path)
    {
        var backup = path + ".amm-backup";
        if (File.Exists(backup))
        {
            backup = $"{path}.amm-backup-{DateTime.Now:yyyyMMddHHmmss}";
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

        using var criticalWork = CriticalWork.Begin("卸载 UMM 加载器");

        try
        {
            CheckLoaderPaths();
            if (IsNativeLinux)
            {
                // 不碰根目录中 BepInEx 或其他 UMM 安装程序的代理和配置。
                var hasScript = HasNativeScript();
                if (File.Exists(DoorstopConfigPath) && !hasScript)
                {
                    return new InstallResult(false, $"{NativeScript} 已修改，未卸载。请先备份并移开该文件。");
                }

                if (!hasScript && !File.Exists(NativeLibraryPath))
                {
                    return new InstallResult(false, "未检测到 Aurora 为原生 Linux 版部署的加载器。");
                }

                File.Delete(DoorstopConfigPath);
                RemoveManagedComponents();
                return new InstallResult(true, $"已卸载 UMM。若已设置 Steam 启动选项，请移除：\n{SteamLaunchOptions}");
            }

            var removed = new List<string>();
            var kept = new List<string>();

            // 只删"确实是 Aurora 写的"文件：
            // 有用户用 BepInEx 等其它加载器，它们也用 winhttp.dll / doorstop_config.ini，
            // 一律删掉会把别人的加载器搞坏。
            // 归属要在删任何东西之前一起判断（winhttp 的判断要参考 doorstop_config，也要读 UnityModManager 目录里的哈希记录）。
            var configIsOurs = File.Exists(DoorstopConfigPath) && DoorstopConfigLooksLikeOurs();
            var winhttpIsOurs = File.Exists(WinhttpPath) && WinhttpLooksLikeOurs(configIsOurs);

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

            // 部署时备份的其它加载器文件：只在原位置已经空出来时恢复，不覆盖上面保留下来的文件
            foreach (var original in new[] { WinhttpPath, DoorstopConfigPath })
            {
                var backup = original + ".amm-backup";
                if (!File.Exists(backup))
                {
                    continue;
                }

                if (File.Exists(original))
                {
                    kept.Add($"{Path.GetFileName(backup)}（原位置已有文件，未恢复）");
                    continue;
                }

                File.Move(backup, original);
                removed.Add($"（已恢复原 {Path.GetFileName(original)}）");
            }

            if (Directory.Exists(LoaderPath))
            {
                RemoveManagedComponents();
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

            if (OperatingSystem.IsLinux())
            {
                message += $"\n若已设置 Steam 启动选项，请移除：\n{SteamLaunchOptions}";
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
    /// winhttp.dll 是不是 Aurora 部署的那份：
    /// 和内置的逐字节比较，或者和部署时记下的哈希一致（资源站 / 本地导入的内核）。
    /// </summary>
    private bool WinhttpLooksLikeOurs(bool configIsOurs)
    {
        try
        {
            // 部署后其它加载器可能只换掉代理。只要有部署记录，就以实际内容为准。
            if (File.Exists(DeployMarkerPath))
            {
                return string.Equals(File.ReadAllText(DeployMarkerPath).Trim(), Sha256Of(WinhttpPath), StringComparison.OrdinalIgnoreCase);
            }
            // 早期 Aurora 没有记录哈希，仍需兼容当时安装的资源站内核。
            if (configIsOurs)
            {
                return true;
            }

            foreach (var name in new[] { "winhttp_x64.dll", "winhttp_x86.dll" })
            {
                var candidate = Path.Combine(BundledPath, name);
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
        catch when (!OperatingSystem.IsLinux())
        {
            LaunchGameDirectly();
        }
    }

    /// <summary>
    /// 直接运行游戏。Proton 必须由 Steam 建立兼容层和游戏专属环境。
    /// </summary>
    public void LaunchGameDirectly()
    {
        Process.Start(DirectStartInfo());
    }

    internal ProcessStartInfo DirectStartInfo()
    {
        if (OperatingSystem.IsLinux())
        {
            if (!IsNativeLinux)
            {
                throw new InvalidOperationException("这是 Windows 版游戏，请通过 Steam 使用 Proton 启动。");
            }

            const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            if ((File.GetUnixFileMode(ExecutablePath) & execute) == 0)
            {
                throw new IOException($"游戏主程序没有执行权限：{ExecutablePath}");
            }

            if (Detect().IsInstalled)
            {
                return new ProcessStartInfo("/bin/sh")
                {
                    WorkingDirectory = GamePath,
                    ArgumentList = { "./" + NativeScript, "./" + Path.GetFileName(ExecutablePath) },
                };
            }
        }

        return new ProcessStartInfo(Path.GetFullPath(ExecutablePath))
        {
            UseShellExecute = !OperatingSystem.IsLinux(),
            WorkingDirectory = GamePath,
        };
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
            return machine is 0x8664 or 0xAA64;
        }
        catch
        {
            return true;
        }
    }
}
