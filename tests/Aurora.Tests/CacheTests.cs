using System.IO;
using AdofaiModManager.Models;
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
    public async Task DecodePreservesAspectAndDoesNotUpscale(int w, int h, int edge, int expectedWidth, int expectedHeight)
    {
        var image = new PixelImage(w, h, new byte[w * h * 4]);
        using var stream = new MemoryStream();
        await ImageCodec.WritePosterAsync(stream, image, null);
        var encoded = stream.ToArray();
        var decoded = await ImageLoader.DecodeAsync(encoded, edge);
        Assert.NotNull(decoded);
        // 缓存只保存独立的只读像素，清除压缩输入后仍可从另一线程读取。
        Array.Clear(encoded);
        var pixels = await Task.Run(() => decoded.Pixels.ToArray(), TestContext.Current.CancellationToken);
        Assert.Equal(new byte[expectedWidth * expectedHeight * 4], pixels);
        Assert.Equal(expectedWidth, decoded.PixelWidth);
        Assert.Equal(expectedHeight, decoded.PixelHeight);
    }

    [Fact]
    public async Task InvalidImageDoesNotBreakList() => Assert.Null(await ImageLoader.DecodeAsync([1, 2, 3], 192));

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
