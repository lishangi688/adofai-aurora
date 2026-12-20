using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AdofaiModManager.Views;
using Xunit;

namespace AdofaiModManager.Tests;

public class BackgroundStoreTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("AuroraBackground").FullName;

    [Theory]
    [InlineData("image.png", BackgroundFrameTests.Png)]
    [InlineData("image.apng", BackgroundFrameTests.Png)]
    [InlineData("image.gif", BackgroundFrameTests.Gif)]
    [InlineData("image.webp", BackgroundFrameTests.Webp)]
    public async Task OriginalCanMoveAndPosterSurvivesMissingMedia(string name, string encoded)
    {
        var store = new BackgroundStore(_directory);
        var path = Path.Combine(_directory, name);
        byte[] bytes = Convert.FromBase64String(encoded);
        File.WriteAllBytes(path, bytes);
        var saved = await store.ImportAsync(path);
        File.Delete(path);
        Assert.NotNull(saved.MotionPath);
        Assert.Equal(bytes, File.ReadAllBytes(saved.MotionPath));
        var loaded = store.Load()!;
        Assert.Equal(saved.MotionPath, loaded.MotionPath);
        Assert.True(loaded.Poster.IsFrozen);
        Assert.False(loaded.IsVideo);
        await BackgroundStore.DeleteMotionAsync(saved.MotionPath);
        Assert.False(File.Exists(saved.MotionPath));
        Assert.Equal(3, store.Load()!.Poster.PixelWidth);
        store.Reset();
        Assert.Null(store.Load());
        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    [Theory]
    [InlineData("png")]
    [InlineData("bmp")]
    [InlineData("jpg")]
    [InlineData("webp")]
    public async Task StillImagesAndLegacyPngNeedNoMotionFile(string format)
    {
        var path = Path.Combine(_directory, "launch-background." + format);
        var store = new BackgroundStore(_directory);
        if (format == "webp") File.WriteAllBytes(path, Convert.FromBase64String(BackgroundFrameTests.Still));
        else
        {
            BitmapEncoder encoder = format switch
            {
                "bmp" => new BmpBitmapEncoder(),
                "jpg" => new JpegBitmapEncoder(),
                _ => new PngBitmapEncoder()
            };
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgr24, null,
                new byte[] { 0, 0, 255, 0, 255, 0 }, 6)));
            using (var output = File.Create(path)) encoder.Save(output);
        }
        if (format == "png") Assert.Null(store.Load()!.MotionPath);
        Assert.Null((await store.ImportAsync(path)).MotionPath);
        Assert.Null(store.Load()!.MotionPath);
        Assert.Equal(format == "webp" ? 3 : 2, store.Load()!.Poster.PixelWidth);
    }

    [Fact]
    public async Task GifAboveOldSizeLimitCanBeImportedAndReopened()
    {
        var store = new BackgroundStore(_directory);
        var path = Path.Combine(_directory, "large.gif");
        File.WriteAllBytes(path, Convert.FromBase64String(BackgroundFrameTests.Gif));
        using (var file = File.OpenWrite(path)) file.SetLength(48 * 1024 * 1024 + 1);
        await store.ImportAsync(path);
        using var saved = File.OpenRead(store.Load()!.MotionPath!);
        Assert.True(BackgroundFrames.Open(saved, TestContext.Current.CancellationToken)!.First().Animated);
    }

    [Fact]
    public async Task FailedImportLeavesPriorBackgroundIntact()
    {
        var store = new BackgroundStore(_directory);
        var path = Path.Combine(_directory, "source.gif");
        File.WriteAllBytes(path, Convert.FromBase64String(BackgroundFrameTests.Gif));
        var saved = await store.ImportAsync(path);
        var invalid = Path.Combine(_directory, "bad.mp4");
        File.WriteAllBytes(invalid, "invalid file contents"u8.ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ImportAsync(invalid));
        using (var stream = File.Create(path)) stream.SetLength(48 * 1024 * 1024 + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ImportAsync(path));
        Assert.Equal(saved.MotionPath, store.Load()!.MotionPath);
        Assert.Single(Directory.EnumerateFiles(_directory, "launch-background-*"));
    }

    [Theory]
    [InlineData("settings.json")]
    [InlineData("launch-background-00000000000000000000000000000000.exe")]
    [InlineData("launch-background-../other.mp4")]
    public void PosterMetadataCannotSelectUnrelatedFiles(string name)
    {
        var metadata = new BitmapMetadata("png");
        metadata.SetQuery("/tEXt/{str=AuroraMotion}", name);
        var encoder = new PngBitmapEncoder();
        var poster = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr24, null, new byte[3], 3);
        encoder.Frames.Add(BitmapFrame.Create(poster, null, metadata, null));
        using (var output = File.Create(Path.Combine(_directory, "launch-background.png"))) encoder.Save(output);
        Assert.Throws<InvalidDataException>(() => new BackgroundStore(_directory).Load());
    }

    [Fact]
    public async Task OversizedVideoIsRejectedBeforeCopyOrPlayback()
    {
        var path = Path.Combine(_directory, "large.mp4");
        using (var stream = File.Create(path)) stream.SetLength(256 * 1024 * 1024 + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => new BackgroundStore(_directory).ImportAsync(path));
        Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(_directory)));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
