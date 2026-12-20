using AdofaiModManager.Services;
using Avalonia.Skia;
using SkiaSharp;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class ImageLoaderTests
{
    // 只初始化位图解码所需的渲染后端，测试不要求连接图形桌面。
    static ImageLoaderTests() => SkiaPlatform.Initialize();

    [Theory]
    [InlineData(1024, 512, 192, 192, 96)]
    [InlineData(512, 1024, 192, 96, 192)]
    [InlineData(32, 32, 192, 32, 32)]
    [InlineData(1024, 512, 1520, 1024, 512)]
    public void DecodedIconPreservesAspectRatioAndNeverUpscales(int width, int height, int edge, int resultWidth, int resultHeight)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.Red);
        using var bytes = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var image = ImageLoader.Decode(bytes.ToArray(), edge);
        Assert.NotNull(image);
        Assert.Equal(resultWidth, image.PixelSize.Width);
        Assert.Equal(resultHeight, image.PixelSize.Height);
    }

    [Fact]
    public void InvalidIconReturnsNull() => Assert.Null(ImageLoader.Decode([1, 2, 3], 192));
}
