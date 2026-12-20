using System.Diagnostics;
using System.Runtime.InteropServices;
using AdofaiModManager.Services;
using AdofaiModManager.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace AdofaiModManager.Linux;

/// <summary>只保存一份原图，按内容识别格式。验证临时副本后原子替换，导入失败时保留旧背景。</summary>
internal sealed class LaunchArtStore(string directory)
{
    internal string FilePath { get; } = Path.Combine(directory, "launch-background.img");

    internal void Import(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".png" or ".apng" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp"))
            throw new InvalidDataException("请选择 PNG、JPEG、BMP、GIF、APNG 或 WebP 图片。");
        Directory.CreateDirectory(directory);
        var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var input = File.OpenRead(path))
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                input.CopyTo(output);
            ReadPoster(temporary);
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal static BackgroundFrame ReadPoster(string path, CancellationToken token = default)
    {
        using var stream = File.OpenRead(path);
        return BackgroundFrames.Open(stream, token)?.First() ?? SkiaFrames.ReadStill(stream);
    }

    internal void Reset()
    {
        if (File.Exists(FilePath)) File.Delete(FilePath);
    }
}

internal sealed class LaunchArt : IDisposable
{
    private static readonly LaunchArtStore Store = new(AppPaths.DataDirectory);
    private static readonly SemaphoreSlim Decoder = new(1, 1);
    private static event Action? Changed;
    private readonly Image _target;
    private readonly Bitmap _default;
    private WriteableBitmap? _poster, _surface;
    private CancellationTokenSource? _loading, _playing;
    private bool _enabled, _animated, _disposed;

    internal LaunchArt(Image target)
    {
        _target = target;
        using var stream = AssetLoader.Open(new Uri("avares://Aurora/Assets/aurora.jpg"));
        _default = new Bitmap(stream);
        Changed += Reload;
        Reload();
    }

    internal static async Task ImportAsync(string path)
    {
        await Task.Run(() => Store.Import(path));
        Changed?.Invoke();
    }

    internal static void Reset()
    {
        Store.Reset();
        Changed?.Invoke();
    }

    private void Reload()
    {
        _loading?.Cancel();
        Stop();
        _animated = false;
        _target.Source = _default;
        _poster?.Dispose();
        _poster = null;
        if (File.Exists(Store.FilePath)) _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        using var session = _loading = new CancellationTokenSource();
        var token = session.Token;
        try
        {
            var first = await Task.Run(() => LaunchArtStore.ReadPoster(Store.FilePath, token), token);
            token.ThrowIfCancellationRequested();
            _poster = NewBitmap(first);
            Copy(first, _poster);
            _target.Source = _poster;
            _animated = first.Animated;
            SetPlaying(_enabled);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { AppPaths.AppendDebugLog($"读取启动页背景失败，使用默认图片：{ex}"); }
        finally { if (_loading == session) _loading = null; }
    }

    internal void SetPlaying(bool play)
    {
        if (_disposed) return;
        _enabled = play;
        if (!play) Stop();
        else if (_animated && _playing == null) _ = StartAsync();
    }

    private void Stop()
    {
        _playing?.Cancel();
        _playing = null;
        if (_surface == null) return;
        _target.Source = _poster ?? _default;
        _surface.Dispose();
        _surface = null;
    }

    private async Task StartAsync()
    {
        using var session = _playing = new CancellationTokenSource();
        var token = session.Token;
        try
        {
            // 切页时旧会话可能尚在完成一帧，避免两个解码线程同时占用大画布。
            await Decoder.WaitAsync(token);
            try
            {
                await Task.Factory.StartNew(() => PlayFrames(token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            finally { Decoder.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_playing == session)
            {
                _animated = false;
                Stop();
                AppPaths.AppendDebugLog($"动态背景播放失败，使用静态预览：{ex}");
            }
        }
        finally { if (_playing == session) _playing = null; }
    }

    private void PlayFrames(CancellationToken token)
    {
        using var stream = File.OpenRead(Store.FilePath);
        var frames = BackgroundFrames.Open(stream, token) ?? throw new InvalidDataException("无法读取动态背景。");
        var clock = new Stopwatch();
        var timing = new FrameTiming();
        using var reader = frames.GetEnumerator();
        while (!token.IsCancellationRequested && reader.MoveNext())
        {
            var frame = reader.Current;
            if (!frame.Animated) throw new InvalidDataException("动态背景缺少后续帧。");
            if (timing.WaitForFrame(clock.Elapsed, frame.Delay) is not { } wait) continue;
            if (wait > TimeSpan.Zero && token.WaitHandle.WaitOne((int)Math.Ceiling(wait.TotalMilliseconds))) return;

            // 画布由解码器反复使用。等待 UI 完成复制再解码下一帧，避免积压或显示撕裂。
            Dispatcher.UIThread.Invoke(() =>
            {
                if (token.IsCancellationRequested) return;
                _surface ??= NewBitmap(frame);
                Copy(frame, _surface);
                _target.Source = _surface;
                _target.InvalidateVisual();
            }, DispatcherPriority.Background, token);
            clock.Start();
        }
    }

    private static WriteableBitmap NewBitmap(BackgroundFrame frame) =>
        new(new PixelSize(frame.Width, frame.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);

    private static void Copy(BackgroundFrame frame, WriteableBitmap bitmap)
    {
        using var pixels = bitmap.Lock();
        int stride = frame.Width * 4;
        if (pixels.RowBytes == stride) Marshal.Copy(frame.Pixels, 0, pixels.Address, frame.Pixels.Length);
        else
            for (int row = 0; row < frame.Height; row++)
                Marshal.Copy(frame.Pixels, row * stride, pixels.Address + row * pixels.RowBytes, stride);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Changed -= Reload;
        _loading?.Cancel();
        Stop();
        _target.Source = null;
        _poster?.Dispose();
        _default.Dispose();
    }
}
