using System.Buffers.Binary;
using System.IO;
using AdofaiModManager.Models;
using AdofaiModManager.Services;
using Windows.Graphics.Imaging;

namespace AdofaiModManager.Views;

internal enum FrameDisposal { Keep, Background, Previous }

internal readonly record struct ImagePatch(PixelImage Image, int X, int Y, TimeSpan Delay, bool Blend, FrameDisposal Disposal);

// Pixels 由解码器复用，下一次 MoveNext 前必须完成显示或复制。
internal readonly record struct BackgroundFrame(int Width, int Height, byte[] Pixels, TimeSpan Delay, bool Animated)
{
    internal PixelImage Snapshot() => new(Width, Height, Pixels.ToArray());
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
        if (bytes.AsSpan().StartsWith("GIF8"u8)) return Gif(stream, bytes);
        if (bytes.AsSpan().StartsWith("RIFF"u8) && bytes.AsSpan(8).StartsWith("WEBP"u8)) return WebpFrames.Read(BackgroundStore.ReadImage(stream));
        var png = ApngFrames.TryRead(stream, token);
        return png == null ? null : Compose(png.Width, png.Height, png.Count, png.Decode);
    }

    private static IEnumerable<BackgroundFrame> Gif(Stream stream, byte[] bytes)
    {
        // 局部帧可能比画布小，必须读逻辑屏幕大小。WIC 只按需取像素，不缓存解码后的所有帧。
        int width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8));
        CheckSize(width, height);
        using var input = stream.AsRandomAccessStream();
        var decoder = BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, input).AsTask().GetAwaiter().GetResult();
        ImagePatch Decode(int index)
        {
            var frame = decoder.GetFrameAsync((uint)index).AsTask().GetAwaiter().GetResult();
            var metadata = frame.BitmapProperties.GetPropertiesAsync(
                (string[])["/imgdesc/Left", "/imgdesc/Top", "/grctlext/Disposal", "/grctlext/Delay"])
                .AsTask().GetAwaiter().GetResult();
            int Read(string key) => metadata.TryGetValue(key, out var value) ? Convert.ToInt32(value.Value) : 0;
            var disposal = Read("/grctlext/Disposal") switch
            {
                2 => FrameDisposal.Background,
                3 => FrameDisposal.Previous,
                _ => FrameDisposal.Keep
            };
            var pixels = ImageCodec.PixelsAsync(frame, int.MaxValue, (long)width * height).GetAwaiter().GetResult();
            return new(pixels, Read("/imgdesc/Left"), Read("/imgdesc/Top"),
                TimeSpan.FromMilliseconds(10 * Read("/grctlext/Delay")), true, disposal);
        }

        foreach (var frame in Compose(width, height, checked((int)decoder.FrameCount), Decode))
            yield return frame;
    }

    private static IEnumerable<BackgroundFrame> Compose(int width, int height, int count, Func<int, ImagePatch> decode)
    {
        CheckSize(width, height);
        if (count is < 1 or > 10000) throw new InvalidDataException("动图帧数无效或超过 10000 帧。");
        var canvas = new byte[width * height * 4];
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
                if (frame.Disposal == FrameDisposal.Previous)
                    canvas.CopyTo(previous ??= new byte[canvas.Length], 0);

                int offset = (frame.Y * width + frame.X) * 4;
                if ((!frame.Blend || i == 0) && w == width && h == height)
                {
                    image.Pixels.CopyTo(canvas);
                }
                else
                {
                    for (int y = 0; y < h; y++)
                    {
                        var src = image.Pixels.Slice(y * w * 4, w * 4);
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
