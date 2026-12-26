namespace AdofaiModManager.Services;

/// <summary>
/// 标记"正在写入游戏目录"的关键操作（安装 / 更新 / 卸载 Mod、部署或卸载加载器）。
///
/// 主窗口和首次向导在关闭前会查这个状态：误关窗口时先确认，
/// 避免写到一半留下半个 Mod 或半个加载器。计数是可嵌套的：
/// 外层（例如"下载并安装 Mod"）决定提示文案，内层复用同一个描述。
/// </summary>
public static class CriticalWork
{
    private static readonly object Gate = new();

    // 与 installer/setup.iss 保持一致。安装器只检查对象是否存在，不等待锁；
    // 异步操作可能在另一线程结束，因此不取得需要原线程释放的互斥体所有权。
    internal const string InstallerMutexName = @"Local\Aurora.B7E4C1D2-9A3F-4E58-8C11-2F6D7A9B0C34.CriticalWork";
    private static Mutex? _installerMarker;

    private static int _count;
    private static bool _exiting;
    internal const string ExitMessage = "Aurora 即将重启更新，请重启后再操作。";
    internal static bool Exiting { get { lock (Gate) return _exiting; } }

    // 交给外部脚本后，它会一直等待进程结束。检查和禁止新写入必须在同一个锁内完成。
    internal static IDisposable? TryReserveExit()
    {
        lock (Gate)
        {
            if (_count != 0 || _exiting) return null;
            _exiting = true;
            return new ExitReservation();
        }
    }

    private sealed class ExitReservation : IDisposable
    {
        private bool _released;
        public void Dispose()
        {
            lock (Gate)
            {
                if (_released) return;
                _released = true;
                _exiting = false;
            }
        }
    }

    private static string? _description;

    public static bool IsActive
    {
        get
        {
            lock (Gate)
            {
                return _count > 0;
            }
        }
    }

    /// <summary>当前操作的简短描述（不含"正在"），没有操作时返回“执行关键操作”。</summary>
    public static string Description
    {
        get
        {
            lock (Gate)
            {
                return _description ?? "执行关键操作";
            }
        }
    }

    /// <summary>开始一段关键操作；用 using 包住，结束后自动清除标记。</summary>
    public static IDisposable Begin(string description) => TryBegin(description) ?? throw new InvalidOperationException(ExitMessage);

    internal static IDisposable? TryBegin(string description)
    {
        lock (Gate)
        {
            if (_exiting) return null;
            if (_count == 0)
            {
                if (OperatingSystem.IsWindows())
                {
                    _installerMarker = new Mutex(false, InstallerMutexName);
                }

                _description = description;
            }

            _count++;
        }

        return new Scope();
    }

    private sealed class Scope : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            lock (Gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (--_count == 0)
                {
                    _installerMarker?.Dispose();
                    _installerMarker = null;
                    _description = null;
                }
            }
        }
    }
}
