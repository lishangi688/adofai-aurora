using System.IO;
using System.Runtime.InteropServices;

namespace AdofaiModManager.Views;

/// <summary>直接按 libwebp 的 demux.h 调用顺序解码接口，静态 WebP 也走同一条路径。</summary>
internal static class WebpFrames
{
    private const int DemuxAbi = 0x0107;

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct WebPData(nint bytes, nuint size)
    {
        public readonly nint Bytes = bytes;
        public readonly nuint Size = size;
    }

    // 原生结构各占 9 个 32 位字段，末尾的保留字段也必须留足空间。
    [StructLayout(LayoutKind.Sequential, Size = 36)]
    private struct Options { public int ColorMode; }

    [StructLayout(LayoutKind.Sequential, Size = 36)]
    private struct Info { public int Width, Height, LoopCount, Background, FrameCount; }

    [DllImport("libwebp")]
    private static extern int WebPGetInfo(byte[] bytes, nuint size, out int width, out int height);

    [DllImport("libwebpdemux")]
    private static extern int WebPAnimDecoderOptionsInitInternal(out Options options, int version);

    [DllImport("libwebpdemux")]
    private static extern nint WebPAnimDecoderNewInternal(in WebPData data, in Options options, int version);

    [DllImport("libwebpdemux")]
    private static extern int WebPAnimDecoderGetInfo(nint decoder, out Info info);

    [DllImport("libwebpdemux")]
    private static extern int WebPAnimDecoderGetNext(nint decoder, out nint pixels, out int timestamp);

    [DllImport("libwebpdemux")]
    private static extern void WebPAnimDecoderReset(nint decoder);

    [DllImport("libwebpdemux")]
    private static extern void WebPAnimDecoderDelete(nint decoder);

    internal static IEnumerable<BackgroundFrame> Read(byte[] bytes)
    {
        // 创建解码器时就会分配两张画布，必须先限制尺寸。
        int width, height;
        Options options;
        try
        {
            if (WebPGetInfo(bytes, (nuint)bytes.Length, out width, out height) == 0 ||
                WebPAnimDecoderOptionsInitInternal(out options, DemuxAbi) == 0)
                throw new InvalidDataException("无法读取 WebP 文件。");
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new InvalidDataException("无法加载 WebP 解码器，请检查 Aurora 文件及 Visual C++ x64 运行库。", ex);
        }
        BackgroundFrames.CheckSize(width, height);
        options.ColorMode = 8; // MODE_bgrA，与 WinUI 位图的预乘 BGRA 一致。

        // 解码器借用输入指针直至销毁。迭代器被提前释放（例如只取首帧）时也要解除固定。
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        nint decoder = 0;
        try
        {
            var data = new WebPData(pinned.AddrOfPinnedObject(), (nuint)bytes.Length);
            decoder = WebPAnimDecoderNewInternal(data, options, DemuxAbi);
            if (decoder == 0 || WebPAnimDecoderGetInfo(decoder, out var info) == 0 ||
                info.Width != width || info.Height != height || info.FrameCount is < 1 or > 10000)
                throw new InvalidDataException("无效的 WebP 画布或帧数。");

            var pixels = new byte[width * height * 4];
            do
            {
                int start = 0;
                for (int i = 0; i < info.FrameCount; i++)
                {
                    if (WebPAnimDecoderGetNext(decoder, out var buffer, out var end) == 0)
                        throw new InvalidDataException("WebP 帧解码失败。");
                    Marshal.Copy(buffer, pixels, 0, pixels.Length);
                    yield return new(width, height, pixels, TimeSpan.FromMilliseconds(end - start), info.FrameCount > 1);
                    start = end;
                }
                WebPAnimDecoderReset(decoder);
            } while (info.FrameCount > 1);
        }
        finally
        {
            if (decoder != 0) WebPAnimDecoderDelete(decoder);
            pinned.Free();
        }
    }
}
