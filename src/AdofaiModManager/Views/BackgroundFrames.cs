using System.Buffers.Binary;
using System.IO;
#if WINDOWS
using System.Windows.Media;
using System.Windows.Media.Imaging;
#else
using BitmapSource = AdofaiModManager.Views.PngPatch;
#endif

namespace AdofaiModManager.Views;

internal enum FrameDisposal { Keep, Background, Previous }

internal readonly record struct ImagePatch(BitmapSource Image, int X, int Y, TimeSpan Delay, bool Blend, FrameDisposal Disposal);

// Pixels 由解码器复用，下一次 MoveNext 前必须完成显示或复制。
internal readonly record struct BackgroundFrame(int Width, int Height, byte[] Pixels, TimeSpan Delay, bool Animated)
{
#if WINDOWS
    internal BitmapSource Snapshot()
    {
        var bitmap = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Pbgra32, null, Pixels, Width * 4);
        bitmap.Freeze();
        return bitmap;
    }
#endif
}

internal static class BackgroundFrames
{
    internal static void CheckSize(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 4096 * 2160)
            throw new InvalidDataException("动图或 WebP 尺寸无效，或超过 4096 × 2160 像素的总面积。");
    }

    internal static IEnumerable<BackgroundFrame>? Open(byte[] bytes) => Open(new MemoryStream(bytes, false));

    internal static IEnumerable<BackgroundFrame>? Open(Stream stream, CancellationToken token = default)
    {
        if (stream.Length < 12) throw new InvalidDataException("图片文件不完整。");
        var bytes = new byte[12];
        stream.Position = 0;
        stream.ReadExactly(bytes);
        stream.Position = 0;
        bool gif = bytes.AsSpan().StartsWith("GIF8"u8);
        bool webp = bytes.AsSpan().StartsWith("RIFF"u8) && bytes.AsSpan(8).StartsWith("WEBP"u8);
#if WINDOWS
        if (gif) return Gif(stream, bytes);
        if (webp) return WebpFrames.Read(BackgroundStore.ReadImage(stream));
#else
        if (gif || webp) return SkiaFrames.Read(stream, webp);
#endif
        var png = ApngFrames.TryRead(stream, token);
        return png == null ? null : Compose(png.Width, png.Height, png.Count, png.Decode);
    }

#if WINDOWS
    private static IEnumerable<BackgroundFrame> Gif(Stream stream, byte[] bytes)
    {
        // 局部帧可能比画布小，必须读逻辑屏幕大小。WIC 只按需取像素，不缓存解码后的所有帧。
        int width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8));
        CheckSize(width, height);
        var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
        ImagePatch Decode(int index)
        {
            var frame = decoder.Frames[index];
            var metadata = (BitmapMetadata)frame.Metadata;
            int Read(string key) => Convert.ToInt32(metadata.GetQuery(key));
            var disposal = Read("/grctlext/Disposal") switch
            {
                2 => FrameDisposal.Background,
                3 => FrameDisposal.Previous,
                _ => FrameDisposal.Keep
            };
            return new(frame, Read("/imgdesc/Left"), Read("/imgdesc/Top"),
                TimeSpan.FromMilliseconds(10 * Read("/grctlext/Delay")), true, disposal);
        }

        foreach (var frame in Compose(width, height, decoder.Frames.Count, Decode))
            yield return frame;
    }
#endif

    private static IEnumerable<BackgroundFrame> Compose(int width, int height, int count, Func<int, ImagePatch> decode)
    {
        CheckSize(width, height);
        if (count is < 1 or > 10000) throw new InvalidDataException("动图帧数无效或超过 10000 帧。");
        var canvas = new byte[width * height * 4];
        byte[]? patch = null;
        byte[]? previous = null;
        do
        {
            Array.Clear(canvas);
            for (int i = 0; i < count; i++)
            {
                var frame = decode(i);
                var image = frame.Image;
                int w = image.PixelWidth, h = image.PixelHeight;
                if (w <= 0 || h <= 0 || frame.X < 0 || frame.Y < 0 || frame.X > width - w || frame.Y > height - h)
                    throw new InvalidDataException("动图帧超出画布范围。");
#if WINDOWS
                if (image.Format != PixelFormats.Pbgra32)
                    image = new FormatConvertedBitmap(image, PixelFormats.Pbgra32, null, 0);
#endif
                if (frame.Disposal == FrameDisposal.Previous)
                    canvas.CopyTo(previous ??= new byte[canvas.Length], 0);

                int offset = (frame.Y * width + frame.X) * 4;
                if ((!frame.Blend || i == 0) && w == width && h == height)
                {
                    image.CopyPixels(canvas, width * 4, 0);
                }
                else
                {
                    patch ??= new byte[canvas.Length];
                    image.CopyPixels(patch, w * 4, 0);
                    for (int y = 0; y < h; y++)
                    {
                        var src = patch.AsSpan(y * w * 4, w * 4);
                        var dst = canvas.AsSpan(offset + y * width * 4, w * 4);
                        if (frame.Blend && i != 0) BlendOver(src, dst);
                        else src.CopyTo(dst);
                    }
                }
                yield return new(width, height, canvas, frame.Delay, count > 1);

                // 当前帧完整显示后，再按其处置方式恢复画布，供下一帧合成。
                if (frame.Disposal == FrameDisposal.Previous) previous!.CopyTo(canvas, 0);
                if (frame.Disposal == FrameDisposal.Background)
                    for (int y = 0; y < h; y++) canvas.AsSpan(offset + y * width * 4, w * 4).Clear();
            }
        } while (count > 1);
    }

    private static void BlendOver(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        // 预乘颜色与透明度都使用 source + destination × (1 - sourceAlpha)。
        for (int p = 0; p < src.Length; p += 4)
        {
            int alpha = src[p + 3];
            if (alpha == 0) continue;
            if (alpha == 255) src.Slice(p, 4).CopyTo(dst.Slice(p, 4));
            else
                for (int c = p; c < p + 4; c++)
                    dst[c] = (byte)(src[c] + (dst[c] * (255 - alpha) + 127) / 255);
        }
    }
}
