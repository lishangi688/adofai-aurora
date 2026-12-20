using AdofaiModManager.Linux;
using SkiaSharp;
using Xunit;

namespace AdofaiModManager.Tests;

public sealed class LaunchArtTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("aurora-art-");

    public void Dispose() => _root.Delete(true);

    [Theory]
    [InlineData("source.gif", BackgroundFrameTests.Gif, true)]
    [InlineData("source.png", BackgroundFrameTests.Png, true)]
    [InlineData("source.apng", BackgroundFrameTests.Png, true)]
    [InlineData("source.webp", BackgroundFrameTests.Webp, true)]
    [InlineData("source.webp", BackgroundFrameTests.Still, false)]
    public void ImportSurvivesSourceRemovalAndResetDeletesOnlyCopy(string name, string encoded, bool animated)
    {
        var source = Path.Combine(_root.FullName, name);
        File.WriteAllBytes(source, Convert.FromBase64String(encoded));
        var store = new LaunchArtStore(_root.FullName);
        store.Import(source);
        File.Delete(source);

        var poster = LaunchArtStore.ReadPoster(store.FilePath, TestContext.Current.CancellationToken);
        Assert.Equal(animated, poster.Animated);
        Assert.Equal((3, 1), (poster.Width, poster.Height));
        Assert.Equal(0xffff0000u, BitConverter.ToUInt32(poster.Pixels));
        store.Reset();
        Assert.Empty(_root.GetFiles());
    }

    [Theory]
    [InlineData("image.png", SKEncodedImageFormat.Png)]
    [InlineData("image.jpg", SKEncodedImageFormat.Jpeg)]
    public void LargeStillKeepsAspectRatio(string name, SKEncodedImageFormat format)
    {
        var path = Path.Combine(_root.FullName, name);
        using var bitmap = new SKBitmap(3200, 30);
        bitmap.Erase(SKColors.Red);
        using (var output = File.Create(path)) Assert.True(bitmap.Encode(output, format, 95));
        var poster = LaunchArtStore.ReadPoster(path, TestContext.Current.CancellationToken);
        Assert.False(poster.Animated);
        Assert.Equal((2560, 24), (poster.Width, poster.Height));
        Assert.Equal(2560 * 24 * 4, poster.Pixels.Length);
    }

    [Fact]
    public void InvalidFileDoesNotReplacePriorBackgroundOrLeaveTemporaryFiles()
    {
        var store = new LaunchArtStore(_root.FullName);
        var path = Path.Combine(_root.FullName, "image.gif");
        var bytes = Convert.FromBase64String(BackgroundFrameTests.Gif);
        File.WriteAllBytes(path, bytes);
        store.Import(path);
        File.WriteAllText(path, "not an image");
        Assert.Throws<InvalidDataException>(() => store.Import(path));
        Assert.Equal(bytes, File.ReadAllBytes(store.FilePath));
        Assert.Empty(_root.GetFiles("*.tmp"));
        store.Reset();
        Assert.Equal("not an image", File.ReadAllText(path));
    }
}
