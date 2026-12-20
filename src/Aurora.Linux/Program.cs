using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using AdofaiModManager.Services;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AdofaiModManager.Linux;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            using var single = new DesktopInstance(AppPaths.DataDirectory);
            if (!single.IsPrimary) return single.Activate();
            AppServices.Initialize();
            AppPaths.StartSession(AppUpdateService.DescribeEnvironment());
            return AppBuilder.Configure(() => new AuroraApp(single))
                .UsePlatformDetect().LogToTrace().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            AppPaths.AppendCrashLog(AppUpdateService.DescribeEnvironment(), ex);
            Console.Error.WriteLine(AppPaths.Redact(ex.ToString()));
            return 1;
        }
    }
}

// 文件锁保护同一配置目录的写操作。进程意外退出时内核会释放锁，不需要按 PID 清理旧文件。
internal sealed class DesktopInstance(string directory) : IDisposable
{
    private readonly string _pipe = "aurora-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory)))[..24];
    private readonly FileStream _lock = File.Open(Path.Combine(directory, ".instance"),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
    private readonly CancellationTokenSource _shutdown = new();

    internal bool IsPrimary
    {
        get
        {
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("请在 Linux 中运行此版本。");
            try { _lock.Lock(0, 1); return true; }
            catch (IOException) { return false; }
        }
    }

    internal int Activate()
    {
        using var client = new NamedPipeClientStream(".", _pipe, PipeDirection.Out, PipeOptions.CurrentUserOnly);
        client.Connect(5000);
        return 0;
    }

    internal async Task ListenAsync(Action activate)
    {
        var token = _shutdown.Token;
        try
        {
            using var server = new NamedPipeServerStream(_pipe, PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            while (!token.IsCancellationRequested)
            {
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                server.Disconnect();
                Dispatcher.UIThread.Post(activate);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException ex) { AppPaths.AppendDebugLog($"[instance] {ex}"); }
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _shutdown.Dispose();
        _lock.Dispose();
    }
}

internal sealed partial class AuroraApp(DesktopInstance single) : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    internal static void SetTheme(string theme) => Current!.RequestedThemeVariant = theme switch
    {
        "Light" => ThemeVariant.Light,
        "Dark" => ThemeVariant.Dark,
        _ => ThemeVariant.Default,
    };

    public override void OnFrameworkInitializationCompleted()
    {
        SetTheme(AppServices.Settings.Settings.Theme);
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            desktop.MainWindow = window;
            _ = single.ListenAsync(() =>
            {
                if (window.WindowState == Avalonia.Controls.WindowState.Minimized)
                    window.WindowState = Avalonia.Controls.WindowState.Normal;
                window.Activate();
            });
        }
        base.OnFrameworkInitializationCompleted();
    }
}
