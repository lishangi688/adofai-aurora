using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Aurora.Motion;

namespace AdofaiModManager.Views;

/// <summary>只让当前可见的背景占用解码器。切页、最小化或游戏启动时释放原件，恢复时重新打开。</summary>
internal sealed class BackgroundPlayback
{
    private static readonly SemaphoreSlim ImageDecoder = new(1, 1);
    private readonly Border _target;
    private Window? _window;
    private CancellationTokenSource? _session;
    private VideoBackground? _video;
    private bool _enabled;

    internal BackgroundPlayback(Border target)
    {
        _target = target;
        target.Background = LaunchBackground.Current;
        target.Loaded += (_, _) =>
        {
            _window = Window.GetWindow(target);
            if (_window != null) _window.StateChanged += StateChanged;
            SystemParameters.StaticPropertyChanged += SystemChanged;
            LaunchBackground.Changed += Refresh;
            Refresh();
        };
        target.IsVisibleChanged += (_, _) => Update();
        target.Unloaded += (_, _) =>
        {
            if (_window != null) _window.StateChanged -= StateChanged;
            _window = null;
            SystemParameters.StaticPropertyChanged -= SystemChanged;
            LaunchBackground.Changed -= Refresh;
            Enabled = false;
        };
    }

    internal bool Enabled
    {
        get => _enabled;
        set { _enabled = value; Update(); }
    }

    private void StateChanged(object? sender, EventArgs e) => Update();
    private void SystemChanged(object? sender, PropertyChangedEventArgs e) => Update();

    private void Refresh()
    {
        Stop();
        Update();
    }

    private void Update()
    {
        var asset = LaunchBackground.Asset;
        if (!Enabled || _window == null || !_target.IsVisible || _window.WindowState == WindowState.Minimized ||
            !SpringMotion.Enabled || LaunchBackground.PlaybackFailed || asset?.MotionPath == null)
        {
            Stop();
            return;
        }
        if (_session == null && _video == null) _ = StartAsync(asset.MotionPath, asset.IsVideo);
    }

    private void Stop()
    {
        _session?.Cancel();
        _session = null;
        _target.Background = LaunchBackground.Current;
        _video?.Dispose();
        _video = null;
    }

    private async Task StartAsync(string path, bool video)
    {
        using var session = _session = new CancellationTokenSource();
        var token = session.Token;
        try
        {
            if (video)
            {
                await Task.Run(() =>
                {
                    using var stream = File.OpenRead(path);
                    BackgroundStore.CheckVideo(stream);
                }, token);
                if (!token.IsCancellationRequested)
                    _video = new VideoBackground(path, brush => _target.Background = brush, LaunchBackground.FallBack);
            }
            else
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
            _target.Dispatcher.Invoke(() =>
            {
                if (token.IsCancellationRequested) return;
                if (surface == null)
                {
                    surface = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Pbgra32, null);
                    _target.Background = new ImageBrush(surface) { Stretch = Stretch.UniformToFill };
                }
                surface.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Pixels, frame.Width * 4, 0);
            }, DispatcherPriority.Background, token);
            clock.Start();
        }
    }
}

internal sealed class FrameTiming
{
    private TimeSpan _due, _nextDisplay;

    internal TimeSpan? WaitForFrame(TimeSpan elapsed, TimeSpan delay)
    {
        // 保留文件的时间轴。60 Hz 刷新窗口内完全过去的短帧只合成、不显示，
        // 否则例如 10 ms 后跟 500 ms 的两帧动画会永远跳过第二帧。
        if (elapsed - _due > TimeSpan.FromMilliseconds(100)) _due = elapsed;
        var displayAt = _due > _nextDisplay ? _due : _nextDisplay;
        _due += delay > TimeSpan.Zero ? delay : TimeSpan.FromMilliseconds(100);
        if (_due <= displayAt) return null;
        _nextDisplay = displayAt + TimeSpan.FromSeconds(1d / 60);
        return displayAt - elapsed;
    }
}
