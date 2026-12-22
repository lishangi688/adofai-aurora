namespace AdofaiModManager.Services;

/// <summary>游戏启动请求与文件写入之间的互斥状态；不依赖 UI 或服务容器，供冒烟测试共用。</summary>
internal static class LaunchGate
{
    private static readonly object Sync = new();
    private static bool _starting;
    private static long _pendingUntil;
    private static int _writes;

    internal static bool IsPending(bool running)
    {
        lock (Sync)
        {
            if (running) _pendingUntil = 0;
            return _starting || Environment.TickCount64 < _pendingUntil;
        }
    }

    /// <summary>在同一个锁内检查并登记启动；已有文件写入或游戏已运行时拒绝。</summary>
    internal static bool TryBeginStart(out bool running)
    {
        lock (Sync)
        {
            running = SteamGameLocator.IsGameRunning();
            if (running)
            {
                _pendingUntil = 0;
                return false;
            }

            if (_starting || Environment.TickCount64 < _pendingUntil)
                throw new InvalidOperationException("游戏正在启动，请稍候。");
            if (_writes > 0)
                throw new InvalidOperationException("请等待当前文件操作完成后再启动游戏。");

            _starting = true;
            return true;
        }
    }

    internal static void SetStarting(bool starting)
    {
        lock (Sync) _starting = starting;
    }

    internal static void MarkPending(TimeSpan delay)
    {
        lock (Sync) _pendingUntil = Environment.TickCount64 + (long)delay.TotalMilliseconds;
    }

    /// <summary>在同一个锁内检查并登记文件写入；成功时返回必须释放的租约。</summary>
    internal static IDisposable? TryEnterWrite(out bool running)
    {
        lock (Sync)
        {
            running = SteamGameLocator.IsGameRunning();
            if (running)
            {
                _pendingUntil = 0;
                return null;
            }

            if (_starting || Environment.TickCount64 < _pendingUntil)
                return null;

            _writes++;
            return new WriteLease();
        }
    }

    internal const string StartingMessage = "游戏正在启动，请稍候再操作。";

    private sealed class WriteLease : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            lock (Sync)
            {
                if (_disposed) return;
                _disposed = true;
                if (_writes > 0) _writes--;
            }
        }
    }
}
