using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace AdofaiModManager.Services;

/// <summary>同一 Windows 用户、同一登录会话内，安装版和绿色版共享配置，也共享启动入口。</summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly EventWaitHandle _activation;
    private readonly MemoryMappedFile _process;
    private Thread? _listener;
    private volatile bool _stopping;

    internal bool IsPrimary { get; }

    internal SingleInstance(string name)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var key = $"{name}.{identity.User!.Value}";
        // 用事件本身选出首个实例。即使此时向导还没有创建，信号也会保留到开始监听。
        _activation = new EventWaitHandle(false, EventResetMode.AutoReset, key,
            new NamedWaitHandleOptions { CurrentSessionOnly = true, CurrentUserOnly = true }, out var first);
        IsPrimary = first;

        // 只有刚被用户启动的进程可能有设置前台窗口的权限。把它授给准确的进程，
        // 避免按进程名或窗口标题猜测，尤其是安装版与绿色版并存时。
        _process = MemoryMappedFile.CreateOrOpen($@"Local\{key}.pid", sizeof(int));
        using var view = _process.CreateViewAccessor(0, sizeof(int));
        if (first)
        {
            view.Write(0, Environment.ProcessId);
        }
        else
        {
            var pid = view.ReadInt32(0);
            // 两次启动极近时首进程可能还未写入 PID，此时正常显示首个窗口即可。
            if (pid > 0) AllowSetForegroundWindow(pid);
            _activation.Set();
        }
    }

    internal void Listen(Action activate)
    {
        if (!IsPrimary || _listener != null) throw new InvalidOperationException("只能由首个实例监听一次。");
        // 线程池注销回调完成后，等待线程仍可能短暂持有命名事件的句柄。
        // 由可等待退出的后台线程持有监听，确保立即重启时首实例判定已释放。
        _listener = new Thread(() =>
        {
            while (!_stopping)
            {
                _activation.WaitOne();
                if (!_stopping) activate(); // 仅向 UI 线程投递消息
            }
        }) { IsBackground = true, Name = "Aurora.Activation" };
        _listener.Start();
    }

    public void Dispose()
    {
        if (_listener is not null)
        {
            _stopping = true;
            _activation.Set();
            if (Thread.CurrentThread != _listener) _listener.Join();
            _listener = null;
        }
        _process.Dispose();
        _activation.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
