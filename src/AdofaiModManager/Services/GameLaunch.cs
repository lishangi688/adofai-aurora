using System.IO;

namespace AdofaiModManager.Services;

/// <summary>首页和 UMM 页共用启动状态；在 UI 线程发起请求，后台核对目录和进程。</summary>
internal static class GameLaunch
{
    internal static bool IsSteamInstall(string path)
    {
        try
        {
            return AppServices.GameLocator.IsSteamInstall(path);
        }
        catch { return false; }
    }

    internal static bool IsPending(bool running) => LaunchGate.IsPending(running);

    /// <returns>已发出启动请求时为 true；游戏已经运行时为 false。</returns>
    internal static async Task<bool> StartAsync(LoaderService loader, bool steam)
    {
        if (!LaunchGate.TryBeginStart(out var running)) return false;
        try
        {
            if (AppServices.InstanceBusy)
            {
                LaunchGate.SetStarting(false);
                throw new InvalidOperationException("请等待当前文件操作完成后再启动游戏。");
            }
            using var lease = AppServices.HoldInstance();
            var started = await Task.Run(() =>
            {
                if (SteamGameLocator.IsGameRunning()) return false;
                if (!File.Exists(loader.ExecutablePath)) throw new FileNotFoundException("找不到游戏主程序");
                if (steam && !IsSteamInstall(loader.GamePath)) throw new IOException("未确认此目录为 Steam 安装位置，请使用直接启动。");
                if (steam) loader.LaunchGame(); else loader.LaunchGameDirectly();
                return true;
            });
            if (started) LaunchGate.MarkPending(TimeSpan.FromSeconds(12));
            return started;
        }
        finally { LaunchGate.SetStarting(false); }
    }
}
