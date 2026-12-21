using AdofaiModManager.Models;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace AdofaiModManager.Services;

/// <summary>通过 Windows 图像编解码器在后台解码。任何代码都无需在工作线程创建 XAML 对象。</summary>
internal static class ImageCodec
{
    internal const string MotionKey = "/tEXt/{str=AuroraMotion}";

    internal static async Task<PixelImage> DecodeAsync(Stream stream, int edge)
    {
        using var input = stream.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(input);
        return await PixelsAsync(await decoder.GetFrameAsync(0), edge);
    }

    internal static async Task<PixelImage> PixelsAsync(BitmapFrame frame, int edge, long maxPixels = 64_000_000)
    {
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;
        if (width == 0 || height == 0 || (ulong)width * height > (ulong)maxPixels)
            throw new InvalidDataException("图片尺寸无效或像素过多。");

        // 缩略图在解码阶段缩放，避免把原图拷贝到托管堆。背景帧以原始大小合成。
        var scale = Math.Min(1, (double)edge / Math.Max(width, height));
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, Math.Round(width * scale)),
            ScaledHeight = (uint)Math.Max(1, Math.Round(height * scale)),
            InterpolationMode = BitmapInterpolationMode.Fant
        };
        var data = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        return new((int)transform.ScaledWidth, (int)transform.ScaledHeight, data.DetachPixelData());
    }

    internal static async Task<(PixelImage Image, string? MotionName)> ReadPosterAsync(Stream stream)
    {
        using var input = stream.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(input);
        var codec = decoder.DecoderInformation.CodecId;
        if (codec != BitmapDecoder.PngDecoderId && codec != BitmapDecoder.JpegDecoderId && codec != BitmapDecoder.BmpDecoderId)
            throw new InvalidDataException("请选择 PNG、JPEG、BMP、GIF、APNG 或 WebP 图片。");
        string? name = null;
        if (codec == BitmapDecoder.PngDecoderId)
        {
            var properties = await decoder.BitmapProperties.GetPropertiesAsync((string[])[MotionKey]);
            if (properties.TryGetValue(MotionKey, out var value)) name = value.Value as string;
        }
        return (await PixelsAsync(await decoder.GetFrameAsync(0), 2560), name);
    }

    internal static async Task WritePosterAsync(Stream stream, PixelImage image, string? motionName)
    {
        using var output = stream.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)image.PixelWidth, (uint)image.PixelHeight, 96, 96, image.Pixels.ToArray());
        if (motionName != null)
        {
            await encoder.BitmapProperties.SetPropertiesAsync(new BitmapPropertySet
            {
                [MotionKey] = new BitmapTypedValue(motionName, PropertyType.String)
            });
        }
        await encoder.FlushAsync();
    }
}
