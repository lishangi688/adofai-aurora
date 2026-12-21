using System.IO;
using AdofaiModManager.Models;
using AdofaiModManager.Services;

namespace AdofaiModManager.Views;

internal sealed record BackgroundAsset(PixelImage Poster, string? MotionPath);

/// <summary>沿用旧版静态 PNG 作为预览和回退图。动态原件用独立文件名，最后原子替换 PNG 才生效。</summary>
internal sealed class BackgroundStore(string directory)
{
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
            // 静态图单独解码，避免让背景长期引用压缩文件的整个字节数组。
            stream.Position = 0;
            return new(DecodeStill(stream, out _), null);
        }
        // GIF 解码器持有源流，复制动态原件之后才释放枚举器。
        using var reader = frames.GetEnumerator();
        if (!reader.MoveNext()) throw new InvalidDataException("没有可读取的图片帧。");
        var first = reader.Current;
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
            using (var stream = File.Create(temp))
                ImageCodec.WritePosterAsync(stream, asset.Poster, Path.GetFileName(asset.MotionPath)).GetAwaiter().GetResult();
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

    private static PixelImage DecodeStill(Stream stream, out string? motionName)
    {
        CheckImageSize(stream);
        var result = ImageCodec.ReadPosterAsync(stream).GetAwaiter().GetResult();
        motionName = result.MotionName;
        return result.Image;
    }
}
