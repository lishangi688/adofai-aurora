using System.Runtime.InteropServices;
using SkiaSharp;

namespace AdofaiModManager.Views;

/// <summary>把 APNG 的单帧还原为预乘 BGRA，局部合成与处置规则由两端共用。</summary>
internal readonly record struct PngPatch(byte[] Bytes, int Length, int PixelWidth, int PixelHeight)
{
    internal void CopyPixels(byte[] buffer, int stride, int offset)
    {
        using var stream = new MemoryStream(Bytes, 0, Length, writable: false);
        using var codec = SKCodec.Create(stream);
        if (codec == null || codec.Info.Width != PixelWidth || codec.Info.Height != PixelHeight ||
            stride != PixelWidth * 4 || offset != 0 || buffer.Length < stride * PixelHeight)
            throw new InvalidDataException("APNG 帧尺寸无效。");
        SkiaFrames.Decode(codec, buffer);
    }
}

/// <summary>使用 Avalonia 自带的 Skia 解码静态图片、GIF 和 WebP。</summary>
internal static class SkiaFrames
{
    private static SKImageInfo Format(int width, int height) =>
        new(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);

    private static void CheckFileSize(Stream stream)
    {
        if (stream.Length > 48 * 1024 * 1024)
            throw new InvalidDataException("请选择不超过 48 MB 的图片。");
    }

    internal static void Decode(SKCodec codec, byte[] pixels)
    {
        if (codec.GetPixels(Format(codec.Info.Width, codec.Info.Height), pixels) != SKCodecResult.Success)
            throw new InvalidDataException("图片数据损坏，无法解码。");
    }

    internal static BackgroundFrame ReadStill(Stream stream)
    {
        CheckFileSize(stream);
        stream.Position = 0;
        using var codec = SKCodec.Create(stream);
        if (codec == null || codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Bmp))
            throw new InvalidDataException("请选择 PNG、JPEG、BMP、GIF、APNG 或 WebP 图片。");

        int width = codec.Info.Width, height = codec.Info.Height;
        if (width <= 0 || height <= 0 || (long)width * height > 64_000_000)
            throw new InvalidDataException("图片尺寸无效或超过 6400 万像素。");
        var longest = Math.Max(width, height);
        if (longest <= 2560)
        {
            var pixels = new byte[width * height * 4];
            Decode(codec, pixels);
            return new(width, height, pixels, TimeSpan.Zero, false);
        }

        // 让支持缩放解码的 JPEG 优先减小原始画布，其他图片也只保留长边 2560 的预览。
        var dimensions = codec.GetScaledDimensions(2560f / longest);
        using var source = new SKBitmap(Format(dimensions.Width, dimensions.Height));
        if (codec.GetPixels(source.Info, source.GetPixels()) != SKCodecResult.Success)
            throw new InvalidDataException("无法读取静态图片。");
        width = Math.Max(1, (int)(width * 2560L / longest));
        height = Math.Max(1, (int)(height * 2560L / longest));
        using var scaled = new SKBitmap(Format(width, height));
        if (!source.ScalePixels(scaled, SKFilterQuality.Medium))
            throw new InvalidDataException("无法缩放静态图片。");
        return new(width, height, scaled.Bytes, TimeSpan.Zero, false);
    }

    internal static IEnumerable<BackgroundFrame> Read(Stream stream, bool webp)
    {
        if (webp) CheckFileSize(stream);
        using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException("无法读取 GIF 或 WebP。");
        int width = codec.Info.Width, height = codec.Info.Height;
        BackgroundFrames.CheckSize(width, height);
        int count = codec.FrameCount;
        if (count is < 0 or > 10000) throw new InvalidDataException("动图帧数无效或超过 10000 帧。");
        var pixels = new byte[width * height * 4];
        if (count <= 1)
        {
            Decode(codec, pixels);
            yield return new(width, height, pixels, TimeSpan.Zero, false);
            yield break;
        }

        // Skia 的局部帧解码需要知道画布上已有哪一帧。遇到「还原到上一帧」时，
        // 上次显示的像素不能重复使用，交给解码器从依赖帧恢复。
        var frames = codec.FrameInfo;
        var format = Format(width, height);
        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            while (true)
            {
                for (int i = 0; i < count; i++)
                {
                    var options = SKCodecOptions.Default;
                    options.FrameIndex = i;
                    options.PriorFrame = i > 0 && frames[i].RequiredFrame >= 0 &&
                        frames[i - 1].DisposalMethod != SKCodecAnimationDisposalMethod.RestorePrevious ? i - 1 : -1;
                    if (codec.GetPixels(format, pinned.AddrOfPinnedObject(), options) != SKCodecResult.Success)
                        throw new InvalidDataException($"第 {i + 1} 帧解码失败。");
                    yield return new(width, height, pixels, TimeSpan.FromMilliseconds(frames[i].Duration), true);
                }
            }
        }
        finally { pinned.Free(); }
    }
}
