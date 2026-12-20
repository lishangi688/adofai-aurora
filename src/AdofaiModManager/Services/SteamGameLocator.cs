using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AdofaiModManager.Services;

/// <summary>
/// 通过 Steam 的 libraryfolders.vdf 定位《冰与火之舞》安装目录。
/// </summary>
public sealed class SteamGameLocator
{
    public const int AppId = 977950;
    public const string GameFolderName = "A Dance of Fire and Ice";
    private const string WindowsExeName = GameFolderName + ".exe";
    private const string LinuxExeName = "ADanceOfFireAndIce";

    public static string GameExeName => OperatingSystem.IsLinux() ? LinuxExeName : WindowsExeName;
    internal static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    internal static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly IEnumerable<string?> _steamRoots;

    public SteamGameLocator() : this(DefaultSteamRoots()) { }

    internal SteamGameLocator(IEnumerable<string?> steamRoots) => _steamRoots = steamRoots;

    // Steam 的 Linux 原生包（977954）使用不带空格和扩展名的文件名。
    // 强制使用 Proton 时，同一库目录下安装的是 Windows 包，不能混用两个 _Data 目录。
    public static bool IsProton(string gamePath) => OperatingSystem.IsLinux()
        && !File.Exists(Path.Combine(gamePath, LinuxExeName))
        && File.Exists(Path.Combine(gamePath, WindowsExeName));

    public static string ExecutablePath(string gamePath) =>
        Path.Combine(gamePath, IsProton(gamePath) ? WindowsExeName : GameExeName);

    public static string DataPath(string gamePath) =>
        Path.Combine(gamePath, Path.GetFileNameWithoutExtension(ExecutablePath(gamePath)) + "_Data");

    public const string GameRunningMessage =
        "游戏正在运行，请先关闭《冰与火之舞》再操作（运行中文件被占用，改动也可能在游戏退出时被覆盖）。";

    /// <summary>游戏进程是否在运行（装/卸 mod、部署加载器之前检查，避免改到一半被文件占用卡住）。</summary>
    public static bool IsGameRunning()
    {
        if (OperatingSystem.IsLinux()) return IsLinuxGameRunning();

        try
        {
            var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(GameExeName));
            foreach (var process in processes)
            {
                process.Dispose();
            }

            return processes.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsLinuxGameRunning()
    {
        // Linux 的 comm 只能保留 15 个字节，两个平台的文件名都会被截断。
        // 原生版直接查可执行文件；Proton 的 exe 链接指向 Wine，需要再核对游戏进程名。
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out _)) continue;
            try
            {
                var executable = Path.GetFileName(new FileInfo(Path.Combine(directory, "exe")).LinkTarget);
                if (executable is LinuxExeName or WindowsExeName) return true;
                if (executable?.StartsWith("wine", StringComparison.Ordinal) != true) continue;

                var name = File.ReadAllText(Path.Combine(directory, "comm")).TrimEnd('\n');
                if (name == WindowsExeName[..15] || name == WindowsExeName) return true;

                // 部分 Wine 版本保留了 wine64 进程名，需要从命令行确认实际执行的程序。
                if (IsWineGameCommand(File.ReadAllText(Path.Combine(directory, "cmdline")))) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 枚举后进程可能已退出，其他用户的进程也可能不可读。
                continue;
            }
        }
        return false;
    }

    internal static bool IsWineGameCommand(ReadOnlySpan<char> command)
    {
        var end = command.IndexOf('\0');
        var first = end < 0 ? command : command[..end];
        var name = first[(first.LastIndexOfAny('/', '\\') + 1)..];
        // 只允许明确的 Wine 启动器占据首项。编辑器打开游戏文件或命令行提到游戏名都不算运行中。
        if (end >= 0 && name is "wine" or "wine64" or "wine-preloader" or "wine64-preloader")
        {
            var rest = command[(end + 1)..];
            var next = rest.IndexOf('\0');
            var program = next < 0 ? rest : rest[..next];
            name = program[(program.LastIndexOfAny('/', '\\') + 1)..];
        }
        return name.Equals(WindowsExeName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>返回所有可能的游戏目录（去重）。</summary>
    public IReadOnlyList<string> FindCandidates() =>
        EnumerateCandidates().DistinctBy(DirectoryIdentity, PathComparer).ToList();

    private IEnumerable<string> EnumerateCandidates()
    {
        foreach (var libraryRoot in FindSteamLibraries())
        {
            var candidate = Path.Combine(libraryRoot, "steamapps", "common", GameFolderName);
            if (Directory.Exists(candidate) && (!OperatingSystem.IsLinux() || File.Exists(ExecutablePath(candidate))))
            {
                yield return candidate;
            }
        }
    }

    internal bool IsSteamInstall(string path)
    {
        // 多个 Steam 根目录可能只共享 steamapps 或 common。先检查各自的清单，再按游戏实际路径去重。
        var candidates = EnumerateCandidates()
            .Where(p => File.Exists(Path.Combine(p, "..", "..", $"appmanifest_{AppId}.acf")))
            .Select(DirectoryIdentity).Distinct(PathComparer).Take(2).ToList();
        return candidates.Count == 1 && PathComparer.Equals(DirectoryIdentity(path), candidates[0]);
    }

    /// <summary>
    /// 返回最合适的游戏目录。
    /// 用打分而不是"取第一个"：机器上可能存在旧的游戏副本
    /// （例如 xxx old 备份），靠主程序 / Mods / 加载器文件来区分。
    /// </summary>
    public string? FindBest()
    {
        var candidates = FindCandidates();
        if (candidates.Count == 0)
        {
            return null;
        }

        return candidates
            .OrderByDescending(Score)
            .ThenBy(c => c, PathComparer)
            .First();
    }

    /// <summary>给一个游戏目录打分（越高越像"常玩的那个真安装"）。</summary>
    public int Score(string path)
    {
        var score = 0;

        if (File.Exists(ExecutablePath(path)))
        {
            score += 100; // 有游戏主程序最重要
        }

        if (Directory.Exists(Path.Combine(path, "Mods")))
        {
            score += 10;
        }

        if (File.Exists(Path.Combine(path, "winhttp.dll")) ||
            File.Exists(Path.Combine(path, "aurora-umm.sh")) ||
            File.Exists(Path.Combine(path, "doorstop_config.ini")))
        {
            score += 5; // 已经装过加载器，多半就是常玩的那个
        }

        return score;
    }

    /// <summary>
    /// 统一路径写法：去掉首尾空白和多余的结尾分隔符，仅在 Windows 上转换斜杠。
    ///
    /// Steam 注册表里的 SteamPath 本身就是 "c:/program files (x86)/steam" 这种正斜杠写法，
    /// 不处理的话拼出来的游戏目录会变成 "c:/program files (x86)/steam\steamapps\..."：
    /// 既和 "C:\Program Files (x86)\Steam" 去不了重，还会被存进设置，
    /// Explorer 不认这种混合写法，会直接打开「文档」文件夹。
    ///
    /// 故意不用 Path.GetFullPath：设置页里边输入边保存，"D:" 这种半截输入会被解析成 D 盘的当前目录。
    /// </summary>
    public static string NormalizePath(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            // 反斜杠在 Linux 上是合法的文件名字符。
            var linuxPath = path.Trim();
            if (linuxPath.Length == 0) return "";
            var trimmed = linuxPath.TrimEnd('/');
            return trimmed.Length == 0 ? "/" : trimmed;
        }

        var normalized = path.Trim().Replace('/', '\\');

        while (normalized.Length > 3 && normalized.EndsWith('\\'))
        {
            normalized = normalized[..^1];
        }

        return normalized;
    }

    // Steam 常用 ~/.steam/steam 指向实际安装目录。解析所有上级链接，避免将同一份游戏登记两次。
    internal static string DirectoryIdentity(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var current = Path.GetPathRoot(full)!;
            foreach (var segment in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                current = Directory.ResolveLinkTarget(current, true)?.FullName ?? current;
            }
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // 已移走的游戏可能无法解析链接，仍保留原路径以允许用户重新定位。
            return NormalizePath(path);
        }
    }

    /// <summary>枚举所有 Steam 库目录（含 Steam 安装目录本身）。</summary>
    public IReadOnlyList<string> FindSteamLibraries()
    {
        var libraries = new List<string>();
        var seen = new HashSet<string>(PathComparer);

        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            var normalized = NormalizePath(path);
            if (Path.IsPathFullyQualified(normalized) && Directory.Exists(normalized) && seen.Add(DirectoryIdentity(normalized)))
            {
                libraries.Add(normalized);
            }
        }

        foreach (var root in _steamRoots) Add(root);

        // 解析每个候选 Steam 根目录下的 libraryfolders.vdf
        foreach (var root in libraries.ToList())
        {
            foreach (var vdf in new[]
            {
                Path.Combine(root, "steamapps", "libraryfolders.vdf"),
                Path.Combine(root, "config", "libraryfolders.vdf"),
            })
            {
                if (File.Exists(vdf))
                {
                    foreach (var lib in ParseLibraryFolders(vdf))
                    {
                        Add(lib);
                    }
                }
            }
        }

        return libraries;
    }

    private static IEnumerable<string?> DefaultSteamRoots()
    {
        yield return Environment.GetEnvironmentVariable("SteamPath");
        if (OperatingSystem.IsWindows())
        {
            yield return GetSteamInstallPathFromRegistry();
            yield return @"C:\Program Files (x86)\Steam";
            yield return @"C:\Program Files\Steam";
            yield return @"D:\Steam";
            yield return @"D:\SteamLibrary";
            yield break;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (data != null && Path.IsPathFullyQualified(data)) yield return Path.Combine(data, "Steam");
        yield return Path.Combine(home, ".local/share/Steam");
        yield return Path.Combine(home, ".steam/steam");
        yield return Path.Combine(home, ".steam/root");
        yield return Path.Combine(home, ".var/app/com.valvesoftware.Steam/.local/share/Steam");
        yield return Path.Combine(home, "snap/steam/common/.local/share/Steam");
    }

    [SupportedOSPlatform("windows")]
    private static string? GetSteamInstallPathFromRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (key?.GetValue("SteamPath") is string currentUserPath && !string.IsNullOrWhiteSpace(currentUserPath))
            {
                return currentUserPath;
            }
        }
        catch
        {
            // 忽略
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam")
                ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Valve\Steam");
            if (key?.GetValue("InstallPath") is string installPath && !string.IsNullOrWhiteSpace(installPath))
            {
                return installPath;
            }
        }
        catch
        {
            // 忽略
        }

        return null;
    }

    private static IEnumerable<string> ParseLibraryFolders(string vdfPath)
    {
        string text;
        try
        {
            text = File.ReadAllText(vdfPath);
        }
        catch
        {
            yield break;
        }

        foreach (Match match in Regex.Matches(text, "\"path\"\\s+\"([^\"]+)\""))
        {
            var raw = match.Groups[1].Value.Replace("\\\\", "\\");
            if (!string.IsNullOrWhiteSpace(raw))
            {
                yield return raw;
            }
        }
    }
}
