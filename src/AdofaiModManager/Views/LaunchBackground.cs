using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AdofaiModManager.Services;

namespace AdofaiModManager.Views;

/// <summary>启动页和外观设置共享同一份已解码图片，不在切页时重新读盘。</summary>
internal static class LaunchBackground
{
    private static string FilePath => Path.Combine(AppServices.Settings.ConfigDirectory, "launch-background.png");
    private static Task? _initialization;
    internal static ImageBrush Default { get; } = BrushFor(new BitmapImage(
        new Uri("pack://application:,,,/Aurora;component/Assets/aurora.jpg")));
    internal static ImageBrush Current { get; private set; } = Default;
    internal static bool IsCustom => Current != Default;
    internal static bool InvalidFile { get; private set; }
    internal static event Action? Changed;

    internal static Task InitializeAsync() => _initialization ??= LoadAsync();

    private static async Task LoadAsync()
    {
        var path = FilePath;
        try
        {
            Current = await Task.Run(() => File.Exists(path) ? BrushFor(Decode(path)) : null) ?? Default;
        }
        catch (Exception)
        {
            InvalidFile = true;
            Current = Default;
        }
    }

    internal static async Task SetAsync(string? source)
    {
        await InitializeAsync();
        var target = FilePath;
        var brush = await Task.Run(() =>
        {
            if (source == null)
            {
                File.Delete(target);
                return Default;
            }

            var bitmap = Decode(source);
            var result = BrushFor(bitmap);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temp = target + $".{Guid.NewGuid():N}.tmp";
            try
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = File.Create(temp)) encoder.Save(stream);
                File.Move(temp, target, overwrite: true);
            }
            finally { File.Delete(temp); }
            return result;
        });
        Current = brush;
        InvalidFile = false;
        Changed?.Invoke();
    }

    private static BitmapImage Decode(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 48 * 1024 * 1024) throw new InvalidDataException("请选择小于 48 MB 的图片。");
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.None);
        if (decoder is not (PngBitmapDecoder or JpegBitmapDecoder or BmpBitmapDecoder))
            throw new InvalidDataException("请选择 PNG、JPEG 或 BMP 图片。");
        var frame = decoder.Frames[0];
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;
        if (width <= 0 || height <= 0 || (long)width * height > 64_000_000)
            throw new InvalidDataException("图片尺寸无效或超过 6400 万像素。");
        stream.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        image.StreamSource = stream;
        if (width >= height && width > 2560) image.DecodePixelWidth = 2560;
        else if (height > 2560) image.DecodePixelHeight = 2560;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static ImageBrush BrushFor(ImageSource image)
    {
        var brush = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
        brush.Freeze();
        return brush;
    }
}
