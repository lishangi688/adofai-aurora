using System.IO;
using System.Text.Json;
using AdofaiModManager.Models;

namespace AdofaiModManager.Services;

/// <summary>
/// 读写本地配置。
/// </summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        WriteIndented = true,
    };

    public string ConfigDirectory { get; }

    public string ConfigFilePath { get; }

    public AppSettings Settings { get; private set; } = new();

    public SettingsService()
    {
        ConfigDirectory = AppPaths.DataDirectory;
        ConfigFilePath = Path.Combine(ConfigDirectory, "settings.json");
    }

    public void Load()
    {
        try
        {
            if (File.Exists(ConfigFilePath))
            {
                var json = File.ReadAllText(ConfigFilePath);
                Settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch (Exception ex)
        {
            Settings = new AppSettings();

            // 读不出来的配置先留一份备份再说：下一次 Save 会用默认值覆盖它，
            // 不备份的话用户填过的 API key、游戏目录就彻底找不回来了
            AppPaths.BackupBrokenFile(ConfigFilePath, ex);
        }

        // 旧版本可能存过 "c:/program files (x86)/steam\steamapps\..." 这种混合写法的游戏目录
        //（来自 Steam 注册表），读进来时顺手纠正，下次保存就写回规范写法
        if (!string.IsNullOrWhiteSpace(Settings.GamePath))
        {
            Settings.GamePath = SteamGameLocator.NormalizePath(Settings.GamePath);
        }

        // 诊断日志开关跟设置走（默认开）
        AppPaths.DiagnosticLogEnabled = Settings.DiagnosticLogging;
    }

    public void Save()
    {
        try
        {
            AppPaths.WriteAllTextAtomic(ConfigFilePath, JsonSerializer.Serialize(Settings, JsonWriteOptions));
        }
        catch (Exception ex) when (!OperatingSystem.IsLinux())
        {
            // WPF 沿用原本的非阻塞逻辑。Linux 窗口有统一的错误提示，交给调用方说明保存失败。
            AppPaths.AppendDebugLog($"[settings] 保存失败：{ex.Message}");
        }
    }
}
