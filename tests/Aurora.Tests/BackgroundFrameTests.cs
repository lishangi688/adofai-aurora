using System.IO;
using AdofaiModManager.Views;
using Xunit;

namespace AdofaiModManager.Tests;

public class BackgroundFrameTests
{
    // 自制的 3×1 测试图，局部帧只改一个像素。三个格式的画面、延时和处置结果应一致。
    internal const string Gif = "R0lGODlhAwABAPEAAAAAAP8AAAD/AAAA/yH/C05FVFNDQVBFMi4wAwEAAAAh+QQFCgAAACwAAAAAAwABAAACAwxDFAAh+QQJFwAAACwAAAAAAQABAAACAlQBACH5BAUHAAAALAIAAAABAAEAAAICXAEAOw==";
    internal const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAMAAAABCAYAAAAb4BS0AAAACGFjVEwAAAADAAAAAM7tusAAAAAaZmNUTAAAAAAAAAADAAAAAQAAAAAAAAAAAAoAZAAAG1LhGgAAABFJREFUeJxj+M/A8B+EGYAAACHrA/1X+I3OAAAAGmZjVEwAAAABAAAAAQAAAAEAAAAAAAAAAAAXAGQBAQL5X9sAAAARZmRBVAAAAAJ4nGNg+M/wHwAEAQH/YufpnAAAABpmY1RMAAAAAwAAAAEAAAABAAAAAgAAAAAABwBkAAC5/6OmAAAAEWZkQVQAAAAEeJxjYGD4/x8AAwIB/w257mEAAAAASUVORK5CYII=";
    internal const string Webp = "UklGRroAAABXRUJQVlA4WAoAAAASAAAAAgAAAAAAQU5JTQYAAAAAAAAAAABBTk1GLgAAAAAAAAAAAAIAAAAAAGQAAAJWUDhMFQAAAC8CAAAQDxDzH/MfDIUAAqCgieh/DABBTk1GKAAAAAAAAAAAAAAAAAAAAOYAAAFWUDhMDwAAAC8AAAAAB9D/iP4HIqL/AQBBTk1GKAAAAAEAAAAAAAAAAAAAAEYAAAJWUDhMDwAAAC8AAAAABxDR//4HIqL/AQA=";
    internal const string Still = "UklGRiIAAABXRUJQVlA4TBUAAAAvAgAAEA8Q8x/zHwyFAAKgoInofwwA";
    private const string SeparatePoster = "iVBORw0KGgoAAAANSUhEUgAAAAMAAAABCAYAAAAb4BS0AAAACGFjVEwAAAADAAAAAM7tusAAAAAOSURBVHicY2Bg+P8fhgEg7AX7Pp60KQAAABpmY1RMAAAAAAAAAAMAAAABAAAAAAAAAAAACgBkAAAbUuEaAAAAFWZkQVQAAAABeJxj+M/A8B+EGYAAACHrA/1QpMECAAAAGmZjVEwAAAACAAAAAQAAAAEAAAAAAAAAAAAXAGQCAV8xNSUAAAARZmRBVAAAAAN4nGNg+M/QAAADggGAfMtw9QAAABpmY1RMAAAABAAAAAEAAAABAAAAAgAAAAAABwBkAADPRjsIAAAAEWZkQVQAAAAFeJxjYGD4/x8AAwIB/5C2DxcAAAAASUVORK5CYII=";

    private const uint Red = 0xffff0000, Green = 0xff00ff00, Blue = 0xff0000ff;

    [Fact]
    public void DisplayLimitDoesNotDiscardLongFrameFollowingShortFrame()
    {
        var timing = new FrameTiming();
        Assert.Equal(TimeSpan.Zero, timing.WaitForFrame(TimeSpan.Zero, TimeSpan.FromMilliseconds(10)));
        Assert.Equal(TimeSpan.FromSeconds(1d / 60), timing.WaitForFrame(TimeSpan.Zero, TimeSpan.FromMilliseconds(500)));
        Assert.Equal(TimeSpan.FromMilliseconds(510), timing.WaitForFrame(TimeSpan.Zero, TimeSpan.FromMilliseconds(10)));
    }

    [Fact]
    public void VeryShortFramesAreCoalescedWithoutExtendingTheLoop()
    {
        var timing = new FrameTiming();
        var delay = TimeSpan.FromMilliseconds(5);
        Assert.Equal(TimeSpan.Zero, timing.WaitForFrame(TimeSpan.Zero, delay));
        Assert.Null(timing.WaitForFrame(TimeSpan.Zero, delay));
        Assert.Null(timing.WaitForFrame(TimeSpan.Zero, delay));
        Assert.Equal(TimeSpan.FromSeconds(1d / 60), timing.WaitForFrame(TimeSpan.Zero, delay));
        Assert.Equal(TimeSpan.Zero, timing.WaitForFrame(TimeSpan.FromSeconds(2), delay));
    }

    [Theory]
    [InlineData(Gif)]
    [InlineData(Png)]
    [InlineData(Webp)]
    public void PartialFramesKeepTimingAndClearOnlyTheirOwnArea(string encoded)
    {
        using var frames = BackgroundFrames.Open(Convert.FromBase64String(encoded))!.GetEnumerator();
        for (int cycle = 0; cycle < 2; cycle++)
        {
            Check(frames, 100, Red, Red, 0);
            Check(frames, 230, Green, Red, 0);
            Check(frames, 70, 0, Red, Blue);
        }
    }

    [Fact]
    public void ApngExcludesSeparatePosterBlendsAlphaAndRestoresPrevious()
    {
        using var frames = BackgroundFrames.Open(Convert.FromBase64String(SeparatePoster))!.GetEnumerator();
        Check(frames, 100, Red, Red, 0);
        Check(frames, 230, 0xff7f8000, Red, 0);
        Check(frames, 70, Red, Red, Blue);
    }

    [Fact]
    public void SingleWebpDoesNotLoop()
    {
        var frame = Assert.Single(BackgroundFrames.Open(Convert.FromBase64String(Still))!);
        Assert.False(frame.Animated);
        Assert.Equal(Red, BitConverter.ToUInt32(frame.Pixels));
        Assert.Equal(0, frame.Pixels[11]);
    }

    [Fact]
    public void DamagedOrOversizedAnimationsAreRejected()
    {
        var png = Convert.FromBase64String(Png);
        png[100] ^= 1;
        Assert.Throws<InvalidDataException>(() => ApngFrames.TryRead(png));
        Assert.Throws<InvalidDataException>(() => ApngFrames.TryRead(png[..64]));
        var gif = Convert.FromBase64String(Gif);
        gif.AsSpan(6, 4).Fill(255);
        Assert.Throws<InvalidDataException>(() => BackgroundFrames.Open(gif)!.First());
        var webp = Convert.FromBase64String(Webp);
        Assert.Throws<InvalidDataException>(() => BackgroundFrames.Open(webp[..28])!.First());
    }

    private static void Check(IEnumerator<BackgroundFrame> frames, int ms, params uint[] colors)
    {
        Assert.True(frames.MoveNext());
        var frame = frames.Current;
        Assert.True(frame.Animated);
        Assert.Equal((3, 1), (frame.Width, frame.Height));
        Assert.Equal(TimeSpan.FromMilliseconds(ms), frame.Delay);
        for (int i = 0; i < colors.Length; i++)
            Assert.Equal(colors[i], BitConverter.ToUInt32(frame.Pixels, i * 4));
    }
}
