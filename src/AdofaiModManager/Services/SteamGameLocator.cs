using System.Diagnostics;
using System.IO;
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
    public const string GameExeName = "A Dance of Fire and Ice.exe";

    internal static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    internal static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly IEnumerable<string?> _steamRoots;

    public SteamGameLocator() : this(DefaultSteamRoots()) { }

    internal SteamGameLocator(IEnumerable<string?> steamRoots) => _steamRoots = steamRoots;

    public const string GameRunningMessage =
        "游戏正在运行，请先关闭《冰与火之舞》再操作（运行中文件被占用，改动也可能在游戏退出时被覆盖）。";

    /// <summary>游戏进程是否在运行（装/卸 mod、部署加载器之前检查，避免改到一半被文件占用卡住）。</summary>
    public static bool IsGameRunning()
    {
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

    /// <summary>返回所有可能的游戏目录（去重）。</summary>
    public IReadOnlyList<string> FindCandidates() =>
        EnumerateCandidates().DistinctBy(DirectoryIdentity, PathComparer).ToList();

    private IEnumerable<string> EnumerateCandidates()
    {
        foreach (var libraryRoot in FindSteamLibraries())
        {
            var candidate = Path.Combine(libraryRoot, "steamapps", "common", GameFolderName);
            if (File.Exists(Path.Combine(candidate, GameExeName)))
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
            .ThenBy(c => c, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    /// <summary>给一个游戏目录打分（越高越像"常玩的那个真安装"）。</summary>
    public int Score(string path)
    {
        var score = 0;

        if (File.Exists(Path.Combine(path, GameExeName)))
        {
            score += 100; // 有游戏主程序最重要
        }

        if (Directory.Exists(Path.Combine(path, "Mods")))
        {
            score += 10;
        }

        if (File.Exists(Path.Combine(path, "winhttp.dll")) ||
            File.Exists(Path.Combine(path, "doorstop_config.ini")))
        {
            score += 5; // 已经装过加载器，多半就是常玩的那个
        }

        return score;
    }

    /// <summary>
    /// 统一路径写法：去掉首尾空白，"/" 换成 "\"，去掉结尾的分隔符（盘符根目录除外）。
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
        var normalized = path.Trim().Replace('/', '\\');

        while (normalized.Length > 3 && normalized.EndsWith('\\'))
        {
            normalized = normalized[..^1];
        }

        return normalized;
    }

    // 多个 Steam 库可能通过目录联接指向同一安装目录。解析所有上级链接，避免将同一份游戏登记两次。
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
        yield return GetSteamInstallPathFromRegistry();
        yield return @"C:\Program Files (x86)\Steam";
        yield return @"C:\Program Files\Steam";
        yield return @"D:\Steam";
        yield return @"D:\SteamLibrary";
    }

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
