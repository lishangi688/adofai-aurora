using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AdofaiModManager.Services;

namespace AdofaiModManager.Views;

/// <summary>只在导入时截取海报，或启动页需要播放时打开 Windows 媒体组件。</summary>
internal sealed class VideoBackground : IDisposable
{
    private readonly MediaPlayer _player = new() { IsMuted = true, Volume = 0 };
    private readonly DispatcherTimer _timeout = new() { Interval = TimeSpan.FromSeconds(8) };
    private readonly Action<MediaPlayer> _opened;
    private readonly Action<Exception> _failed;
    private bool _disposed;

    internal VideoBackground(string path, Action<Brush> present, Action<Exception> failed)
        : this(path, false, player =>
        {
            var drawing = new VideoDrawing
            {
                Player = player,
                Rect = new Rect(0, 0, player.NaturalVideoWidth, player.NaturalVideoHeight)
            };
            player.Play();
            present(new DrawingBrush(drawing) { Stretch = Stretch.UniformToFill });
        }, failed) { }

    internal static async Task<BitmapSource> ReadPosterAsync(string path)
    {
        var ready = new TaskCompletionSource<BitmapSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var video = new VideoBackground(path, true,
            player => ready.TrySetResult(Capture(player)), ex => ready.TrySetException(ex));
        return await ready.Task;
    }

    private VideoBackground(string path, bool preview, Action<MediaPlayer> opened, Action<Exception> failed)
    {
        _opened = opened;
        _failed = failed;
        _player.ScrubbingEnabled = preview;
        _player.MediaOpened += Opened;
        _player.MediaFailed += Failed;
        if (!preview) _player.MediaEnded += Repeat;
        _timeout.Tick += TimedOut;
        try
        {
            _timeout.Start();
            _player.Open(new Uri(path, UriKind.Absolute));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Opened(object? sender, EventArgs e)
    {
        if (_disposed) return;
        _timeout.Stop();
        try
        {
            var width = _player.NaturalVideoWidth;
            var height = _player.NaturalVideoHeight;
            if (!_player.HasVideo || width <= 0 || height <= 0 ||
                !_player.NaturalDuration.HasTimeSpan || _player.NaturalDuration.TimeSpan <= TimeSpan.Zero)
                throw new InvalidDataException("未检测到可播放的视频轨道，请尝试 H.264 编码的 MP4。");
            if (Math.Max(width, height) > 4096 || Math.Min(width, height) > 2160)
                throw new InvalidDataException("视频长边不能超过 4096 像素，短边不能超过 2160 像素。");
            _opened(_player);
        }
        catch (Exception ex) { Fail(ex); }
    }

    private static BitmapSource Capture(MediaPlayer player)
    {
        // 开启 ScrubbingEnabled 后，暂停状态下也能解码定位到的帧，无需实际播放预览。
        player.Pause();
        player.Position = TimeSpan.FromMilliseconds(1);
        var scale = Math.Min(1, 1920d / Math.Max(player.NaturalVideoWidth, player.NaturalVideoHeight));
        var width = Math.Max(1, (int)Math.Round(player.NaturalVideoWidth * scale));
        var height = Math.Max(1, (int)Math.Round(player.NaturalVideoHeight * scale));
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen()) context.DrawVideo(player, new Rect(0, 0, width, height));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private void Repeat(object? sender, EventArgs e)
    {
        if (_disposed) return;
        try
        {
            _player.Position = TimeSpan.Zero;
            _player.Play();
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void TimedOut(object? sender, EventArgs e) => Fail(new TimeoutException("打开视频超时。"));

    private void Failed(object? sender, ExceptionEventArgs e) =>
        Fail(new InvalidDataException("系统无法解码视频，请检查媒体组件或改用 H.264 编码的 MP4。", e.ErrorException));

    private void Fail(Exception ex)
    {
        if (_disposed) return;
        Dispose();
        _failed(ex);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timeout.Stop();
        _timeout.Tick -= TimedOut;
        _player.MediaOpened -= Opened;
        _player.MediaFailed -= Failed;
        _player.MediaEnded -= Repeat;
        // 暂停仍会占用本地副本，切页或更换背景时必须关闭播放器。
        try { _player.Close(); }
        catch (Exception ex) { AppPaths.AppendDebugLog($"关闭背景视频失败：{ex}"); }
    }
}
