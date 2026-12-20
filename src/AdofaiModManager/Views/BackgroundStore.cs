using System.IO;
using System.Windows.Media.Imaging;
using AdofaiModManager.Services;

namespace AdofaiModManager.Views;

internal sealed record BackgroundAsset(BitmapSource Poster, string? MotionPath);

/// <summary>沿用旧版静态 PNG 作为预览和回退图。动态原件用独立文件名，最后原子替换 PNG 才生效。</summary>
internal sealed class BackgroundStore(string directory)
{
    private const string MotionKey = "/tEXt/{str=AuroraMotion}";
    private const string Prefix = "launch-background-";
    private string PosterPath => Path.Combine(directory, "launch-background.png");

    internal BackgroundAsset? Load()
    {
        if (!File.Exists(PosterPath)) return null;
        using var stream = File.OpenRead(PosterPath);
        var bitmap = DecodeStill(stream, out var name);
        // 元数据来自可编辑的 PNG，既不能指向目录外，也不能在恢复默认时误删其他文件。
        if (name == null) return new(bitmap, null);
        if (name.Length != Prefix.Length + 32 + 4 || !name.StartsWith(Prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name.AsSpan(Prefix.Length, 32), "N", out _))
            throw new InvalidDataException("动态背景文件名无效。");
        return Path.GetExtension(name) switch
        {
            ".img" => new(bitmap, Path.Combine(directory, name)),
            // 旧测试版的视频背景只保留静态预览，不打开或删除视频文件。
            ".mp4" => new(bitmap, null),
            _ => throw new InvalidDataException("动态背景文件名无效。")
        };
    }

    internal async Task<BackgroundAsset> ImportAsync(string source)
    {
        if (Path.GetExtension(source).ToLowerInvariant() is not (".png" or ".apng" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp"))
            throw new InvalidDataException("请选择 PNG、JPEG、BMP、GIF、APNG 或 WebP 图片。");
        var path = Path.Combine(directory, $"{Prefix}{Guid.NewGuid():N}.img");
        Directory.CreateDirectory(directory);
        try
        {
            var asset = await Task.Run(() => ImportImage(source, path));
            await Task.Run(() => SavePoster(asset));
            return asset;
        }
        catch
        {
            await DeleteMotionAsync(path);
            throw;
        }
    }

    private static BackgroundAsset ImportImage(string source, string path)
    {
        using var stream = File.OpenRead(source);
        Span<byte> header = stackalloc byte[12];
        stream.ReadExactly(header);
        stream.Position = 0;
        if (header.StartsWith("BM"u8) || (header[0] == 0xff && header[1] == 0xd8))
            return new(DecodeStill(stream, out _), null);
        var frames = BackgroundFrames.Open(stream);
        if (frames == null)
        {
            // BitmapImage 会保留 StreamSource，避免让静态背景长期引用压缩文件的整个字节数组。
            stream.Position = 0;
            return new(DecodeStill(stream, out _), null);
        }
        var first = frames.First();
        if (first.Animated)
        {
            stream.Position = 0;
            using var output = File.Create(path);
            stream.CopyTo(output);
        }
        return new(first.Snapshot(), first.Animated ? path : null);
    }

    private void SavePoster(BackgroundAsset asset)
    {
        var temp = PosterPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            var metadata = new BitmapMetadata("png");
            if (asset.MotionPath != null) metadata.SetQuery(MotionKey, Path.GetFileName(asset.MotionPath));
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(asset.Poster, null, metadata, null));
            using (var stream = File.Create(temp)) encoder.Save(stream);
            File.Move(temp, PosterPath, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    internal void Reset() => File.Delete(PosterPath);

    internal static async Task DeleteMotionAsync(string? path)
    {
        if (path == null) return;
        // 解码线程可能还在退出。清理失败不能撤销已经生效的新背景。
        for (int attempt = 0; ; attempt++)
        {
            try { File.Delete(path); return; }
            catch (IOException) when (attempt < 4) { await Task.Delay(75); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppPaths.AppendDebugLog($"清理旧背景失败：{ex}");
                return;
            }
        }
    }

    private static void CheckImageSize(Stream stream)
    {
        if (stream.Length > 48 * 1024 * 1024) throw new InvalidDataException("请选择不超过 48 MB 的图片。");
    }

    internal static byte[] ReadImage(Stream stream)
    {
        CheckImageSize(stream);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static BitmapImage DecodeStill(Stream stream, out string? motionName)
    {
        CheckImageSize(stream);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.None);
        if (decoder is not (PngBitmapDecoder or JpegBitmapDecoder or BmpBitmapDecoder))
            throw new InvalidDataException("请选择 PNG、JPEG、BMP、GIF、APNG 或 WebP 图片。");
        var frame = decoder.Frames[0];
        motionName = decoder is PngBitmapDecoder && frame.Metadata is BitmapMetadata metadata
            ? metadata.GetQuery(MotionKey) as string : null;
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
}
