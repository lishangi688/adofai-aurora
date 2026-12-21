using System.Runtime.InteropServices;
using AdofaiModManager.Services;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace AdofaiModManager;

public partial class App : Application
{
    private SingleInstance? _instance;
    internal static MainWindow Shell { get; private set; } = null!;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) =>
        {
            LogFailure(args.Exception);
            if (Shell?.Content is not FrameworkElement { IsLoaded: true }) return;
            args.Handled = true;
            ShowFailure($"操作失败，详细信息已写入 {AppPaths.CrashLogPath}。\n\n{args.Exception.Message}");
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => LogFailure(args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogFailure(args.Exception);
            args.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            // 继续使用旧版的会话标记，避免升级期间两个进程同时修改游戏文件。
            _instance = new SingleInstance("Aurora.B7E4C1D2-9A3F-4E58-8C11-2F6D7A9B0C34");
            if (!_instance.IsPrimary)
            {
                _instance.Dispose();
                Exit();
                return;
            }

            AppServices.Initialize();
            AppPaths.StartSession(AppUpdateService.DescribeEnvironment());
            Shell = new MainWindow();
            Shell.Closed += (_, _) => _instance.Dispose();
            var queue = Shell.DispatcherQueue;
            _instance.Listen(() => queue.TryEnqueue(ActivateExistingWindow));
            Shell.Activate();
        }
        catch (Exception ex)
        {
            LogFailure(ex);
            _instance?.Dispose();
            ShowFailure($"无法启动 Aurora，请检查文件和运行权限。\n\n{ex.Message}");
            Exit();
        }
    }

    private static void ActivateExistingWindow()
    {
        var handle = WindowNative.GetWindowHandle(Shell);
        if (IsIconic(handle)) ShowWindow(handle, 9);
        var popup = GetWindow(handle, 6);
        SetForegroundWindow(popup != 0 ? popup : handle);
    }

    private static void LogFailure(Exception? ex)
    {
        if (ex != null) AppPaths.AppendCrashLog(AppUpdateService.DescribeEnvironment(), ex);
    }

    // 启动失败时还没有 XamlRoot，此时不能显示 ContentDialog。
    private static void ShowFailure(string message) =>
        MessageBox(Shell == null ? 0 : WindowNative.GetWindowHandle(Shell), message, "Aurora", 0x30);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(nint handle, string text, string title, uint type);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint handle);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint handle, int command);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint handle, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint handle);
}
