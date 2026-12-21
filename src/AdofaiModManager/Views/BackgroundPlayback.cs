using System.Runtime.InteropServices.WindowsRuntime;
using AdofaiModManager.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using System.Diagnostics;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Aurora.Motion;

namespace AdofaiModManager.Views;

/// <summary>只让当前可见的背景占用解码器。切页、最小化或游戏启动时释放原件，恢复时重新打开。</summary>
internal sealed class BackgroundPlayback
{
    private static readonly SemaphoreSlim ImageDecoder = new(1, 1);
    private readonly Border _target;
    private AppWindow? _window;
    private readonly DispatcherQueue _queue;
    private readonly DispatcherQueueTimer? _motionPoll;
    private CancellationTokenSource? _session;
    private bool _enabled;

    internal BackgroundPlayback(Border target)
    {
        _target = target;
        _queue = target.DispatcherQueue;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            // 1809 和 1909 支持读取动画开关，但没有变更事件。仅在动图可见时检查，
            // 缩到任务栏、离开页面或启动游戏后都停止计时。
            _motionPoll = _queue.CreateTimer();
            _motionPoll.Interval = TimeSpan.FromSeconds(1);
            _motionPoll.Tick += (_, _) => Update();
        }
        target.Background = LaunchBackground.Current;
        target.Loaded += (_, _) =>
        {
            _window = App.Shell.AppWindow;
            _window.Changed += StateChanged;
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                SpringMotion.Settings.AnimationsEnabledChanged += SystemChanged;
            SpringMotion.Accessibility.Changed += SystemChanged;
            LaunchBackground.Changed += Refresh;
            Refresh();
        };
        target.Unloaded += (_, _) =>
        {
            if (_window != null) _window.Changed -= StateChanged;
            _window = null;
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                SpringMotion.Settings.AnimationsEnabledChanged -= SystemChanged;
            SpringMotion.Accessibility.Changed -= SystemChanged;
            LaunchBackground.Changed -= Refresh;
            Enabled = false;
        };
    }

    internal bool Enabled
    {
        get => _enabled;
        set { _enabled = value; Update(); }
    }

    private void StateChanged(AppWindow sender, AppWindowChangedEventArgs e) => Update();
    private void SystemChanged(object sender, object e) => _queue.TryEnqueue(Update);

    private void Refresh()
    {
        Stop();
        Update();
    }

    private void Update()
    {
        var asset = LaunchBackground.Asset;
        if (!Enabled || _window == null || !_target.IsLoaded ||
            _window.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } ||
            LaunchBackground.PlaybackFailed || asset?.MotionPath == null)
        {
            _motionPoll?.Stop();
            Stop();
            return;
        }
        if (_motionPoll is { IsRunning: false }) _motionPoll.Start();
        if (!SpringMotion.Enabled) Stop();
        else if (_session == null) _ = StartAsync(asset.MotionPath);
    }

    private void Stop()
    {
        _session?.Cancel();
        _session = null;
        _target.Background = LaunchBackground.Current;
    }

    private async Task StartAsync(string path)
    {
        using var session = _session = new CancellationTokenSource();
        var token = session.Token;
        try
        {
            // 切页时上一次解码可能还未退出，避免同时为多个大图分配画布。
            await ImageDecoder.WaitAsync(token);
            try
            {
                // WIC 帧对象只能在创建它的线程访问。UI 消费完才复用画布。
                await Task.Factory.StartNew(() => PlayFrames(path, token), token,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            finally { ImageDecoder.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) LaunchBackground.FallBack(ex);
        }
        finally
        {
            if (_session == session) _session = null;
        }
    }

    private void PlayFrames(string path, CancellationToken token)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        token.ThrowIfCancellationRequested();
        var frames = BackgroundFrames.Open(stream, token)
            ?? throw new InvalidDataException("无法读取动态背景。");
        WriteableBitmap? surface = null;
        var clock = new Stopwatch();
        var timing = new FrameTiming();
        using var reader = frames.GetEnumerator();
        while (!token.IsCancellationRequested && reader.MoveNext())
        {
            var frame = reader.Current;
            if (!frame.Animated) throw new InvalidDataException("动态背景缺少后续帧。");
            if (timing.WaitForFrame(clock.Elapsed, frame.Delay) is not { } wait) continue;
            if (wait > TimeSpan.Zero && token.WaitHandle.WaitOne((int)Math.Ceiling(wait.TotalMilliseconds))) return;
            _queue.InvokeOnUI(() =>
            {
                if (token.IsCancellationRequested) return;
                if (surface == null)
                {
                    surface = new WriteableBitmap(frame.Width, frame.Height);
                    _target.Background = new ImageBrush { ImageSource = surface, Stretch = Stretch.UniformToFill };
                }
                using var output = surface.PixelBuffer.AsStream();
                output.Write(frame.Pixels);
                surface.Invalidate();
            }, token);
            clock.Start();
        }
    }
}
