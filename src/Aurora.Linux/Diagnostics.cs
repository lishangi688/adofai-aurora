using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AdofaiModManager.Models;
using AdofaiModManager.Services;

namespace AdofaiModManager.Linux;

internal static class Diagnostics
{
    private const int MaxLogBytes = 4 * 1024 * 1024;

    internal static string Export(string directory)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Export(directory, AppServices.Settings.Settings, AppPaths.LogDirectory,
        [
            Path.GetDirectoryName(AppPaths.DataDirectory)!,
            Path.Combine(home, ".config"),
            Path.Combine(home, ".var/app/com.valvesoftware.Steam/config"),
            Path.Combine(home, "snap/steam/common/.config"),
        ]);
    }

    internal static string Export(string directory, AppSettings settings, string logDirectory, string[] configRoots)
    {
        var target = Directory.CreateDirectory(directory);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var path = Path.Combine(target.FullName, $"Aurora-诊断-{DateTime.Now:yyyyMMdd-HHmmss}-{suffix}.zip");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (OperatingSystem.IsLinux())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        // 先独占创建新文件，避免导出失败时误删用户先前的诊断包。
        var output = new FileStream(path, options);
        try
        {
            using (output)
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
            {
                WriteReport(zip, settings, logDirectory, configRoots);
            }
            return path;
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    private static void WriteReport(ZipArchive zip, AppSettings settings, string logDirectory, string[] configRoots)
    {
        var game = settings.GamePath;
        var loader = Directory.Exists(game) ? new LoaderService(game) : null;
        var player = loader == null ? null : PlayerDirectories(loader, configRoots)
            .Where(dir => File.Exists(Path.Combine(dir, "Player.log")) || File.Exists(Path.Combine(dir, "Player-prev.log")))
            .OrderByDescending(dir => File.GetLastWriteTimeUtc(Path.Combine(dir, "Player.log")))
            .FirstOrDefault();

        // 限定导出字段，避免将 API key、含鉴权参数的站点 URL、其他实例路径等写入诊断包。
        var summary = new
        {
            settings.HasCompletedSetup,
            settings.CheckUpdatesOnStartup,
            settings.CheckGitHubUpdates,
            settings.DiagnosticLogging,
            Theme = settings.Theme is "Dark" or "Light" ? settings.Theme : "System",
            InstanceCount = settings.GameInstances?.Count ?? 0,
            CustomSiteConfigured = !string.IsNullOrWhiteSpace(settings.CustomSiteUrl),
            DisabledSources = (settings.DisabledSources ?? []).Where(id => id is "site" or "modrift" or "tuf" or "modlist" or "custom"),
        };
        AddText(zip, "settings.json", JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        AddText(zip, "system.txt", $"""
            {AppUpdateService.DescribeEnvironment()}
            导出时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}
            游戏目录存在：{loader != null}
            游戏主程序存在：{File.Exists(loader?.ExecutablePath)}
            游戏平台：{(loader == null ? "未知" : loader.IsNativeLinux ? "Linux" : "Proton")}
            UMM 已安装：{loader?.Detect().IsInstalled == true}
            """);

        // 非标准站点的密钥可能不符合通用脱敏规则，同时移除原文及 URL、JSON 中的转义形式。
        var secrets = new[] { settings.ApiKey, settings.CustomSiteApiKey }
            .OfType<string>().Where(value => !string.IsNullOrWhiteSpace(value))
            .SelectMany(value => new[] { value, Uri.EscapeDataString(value), JsonSerializer.Serialize(value)[1..^1] })
            .Distinct().OrderByDescending(value => value.Length).ToArray();

        void AddLog(string from, string name)
        {
            if (!File.Exists(from)) return;
            string text;
            try
            {
                if (new FileInfo(from).LinkTarget != null)
                {
                    AddText(zip, name + ".error.txt", "日志文件是符号链接，未导出。");
                    return;
                }
                text = ReadLog(from);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AddText(zip, name + ".error.txt", $"读取日志失败：{ex.GetType().Name}");
                return;
            }

            foreach (var secret in secrets) text = text.Replace(secret, "***", StringComparison.Ordinal);
            const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
            text = Regex.Replace(text, @"(https?://)[^/\s]+@", "$1***@", flags);
            text = Regex.Replace(text, @"(https?://[^\s?]+)\?[^\s]+", "$1?***", flags);
            text = Regex.Replace(text, @"(\b(?:authorization|x-api-key|cookie|set-cookie)[ \t]*:)[^\r\n]*", "$1 ***", flags);
            AddText(zip, name, AppPaths.Redact(text));
        }

        foreach (var name in new[] { "debug.log", "debug.1.log", "crash.log", "crash.1.log" })
            AddLog(Path.Combine(logDirectory, name), "logs/" + name);
        if (loader != null) AddLog(Path.Combine(loader.LoaderPath, "Log.txt"), "game/UMM-Log.txt");
        if (player != null)
        {
            AddLog(Path.Combine(player, "Player.log"), "game/Player.log");
            AddLog(Path.Combine(player, "Player-prev.log"), "game/Player-prev.log");
        }
    }

    private static IEnumerable<string> PlayerDirectories(LoaderService loader, string[] configRoots)
    {
        if (loader.IsNativeLinux)
        {
            foreach (var root in configRoots.Distinct())
            {
                var company = Path.Combine(root, "unity3d", "7th Beat Games");
                yield return Path.Combine(company, "A Dance Of Fire And Ice");
                yield return Path.Combine(company, SteamGameLocator.GameFolderName);
            }
            yield break;
        }

        // 只检查当前游戏所在 Steam 库的 Proton 前缀，不混入其他游戏或其他安装实例的日志。
        foreach (var path in new[] { loader.GamePath, SteamGameLocator.DirectoryIdentity(loader.GamePath) }.Distinct())
        {
            if (Directory.GetParent(path) is { Name: "common", Parent: { Name: "steamapps" } apps })
                yield return Path.Combine(apps.FullName, "compatdata", SteamGameLocator.AppId.ToString(),
                    "pfx/drive_c/users/steamuser/AppData/LocalLow", "7th Beat Games", SteamGameLocator.GameFolderName);
        }
    }

    private static string ReadLog(string path)
    {
        // 游戏运行中日志仍在增长，只读打开时末尾的 4 MiB。丢掉截断的首行，避免泄漏半截密钥。
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = file.Length;
        var bytes = new byte[Math.Min(length, MaxLogBytes)];
        file.Position = length - bytes.Length;
        int read = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        var text = Encoding.UTF8.GetString(bytes, 0, read);
        if (length <= MaxLogBytes) return text;
        int firstBreak = text.IndexOf('\n');
        return "[日志过长，已省略较早部分]\n" + (firstBreak < 0 ? "" : text[(firstBreak + 1)..]);
    }

    private static void AddText(ZipArchive zip, string name, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open());
        writer.Write(text);
    }
}
