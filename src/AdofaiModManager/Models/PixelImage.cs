namespace AdofaiModManager.Models;

/// <summary>跨线程传递的预乘 BGRA 像素。构造时接管解码器的独立缓冲区，只提供只读访问。</summary>
public sealed class PixelImage
{
    private readonly byte[] _pixels;
    public int PixelWidth { get; }
    public int PixelHeight { get; }
    internal ReadOnlySpan<byte> Pixels => _pixels;

    internal PixelImage(int width, int height, byte[] pixels)
    {
        if (width < 1 || height < 1 || pixels.Length != checked(width * height * 4))
            throw new InvalidDataException("图像尺寸和像素数据不匹配。");
        PixelWidth = width;
        PixelHeight = height;
        _pixels = pixels;
    }
}
