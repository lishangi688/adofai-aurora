using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AdofaiModManager.Services;
using AdofaiModManager.Services.Sources;
using Xunit;

namespace AdofaiModManager.Tests;

public class CacheTests
{
    [Theory]
    [InlineData(1024, 512, 192, 192, 96)]
    [InlineData(512, 1024, 192, 96, 192)]
    [InlineData(32, 32, 192, 32, 32)]
    [InlineData(1024, 512, 1520, 1024, 512)]
    public void DecodePreservesAspectAndDoesNotUpscale(int w, int h, int edge, int expectedWidth, int expectedHeight)
    {
        var image = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, new byte[w * h * 4], w * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        var decoded = ImageLoader.Decode(stream.ToArray(), edge);
        Assert.NotNull(decoded);
        Assert.True(decoded.IsFrozen);
        Assert.Equal(expectedWidth, decoded.PixelWidth);
        Assert.Equal(expectedHeight, decoded.PixelHeight);
    }

    [Fact]
    public void InvalidImageDoesNotBreakList() => Assert.Null(ImageLoader.Decode([1, 2, 3], 192));

    [Fact]
    public void ExpiredResponsesAreAvailableUntilEvicted()
    {
        SourceCache.Clear();
        try
        {
            SourceCache.Set("old", "cached", TimeSpan.FromMinutes(-1));
            Assert.True(SourceCache.TryGetStale("old", out _));
            for (var i = 0; i < 400; i++) SourceCache.Set($"fresh{i}", "fresh", TimeSpan.FromHours(1));
            Assert.False(SourceCache.TryGetStale("old", out _));
            Assert.True(SourceCache.TryGetStale("fresh399", out _));
        }
        finally { SourceCache.Clear(); }
    }
}
