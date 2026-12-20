using System.IO;
using System.Text;
using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;

namespace AdofaiModManager.Views;

/// <summary>WIC 只认识 PNG 的默认图。先索引压缩块，在需要显示一帧时才把该帧还原为独立 PNG。</summary>
internal sealed class ApngFrames
{
    private sealed record Frame(int Width, int Height, int X, int Y, TimeSpan Delay,
        bool Blend, FrameDisposal Disposal, bool UsesIdat)
    {
        internal List<ReadOnlyMemory<byte>> Data { get; } = [];
    }

    private readonly List<Frame> _frames = [];
    private readonly byte[] _file;
    private ReadOnlyMemory<byte> _palette, _transparency;

    internal int Width { get; }
    internal int Height { get; }
    internal int Count => _frames.Count;

    private ApngFrames(byte[] bytes)
    {
        _file = bytes;
        Width = ReadInt32BigEndian(bytes.AsSpan(16));
        Height = ReadInt32BigEndian(bytes.AsSpan(20));
        if (Width <= 0 || Height <= 0) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("APNG 数据损坏或帧信息无效。");

    internal static ApngFrames? TryRead(byte[] bytes)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!bytes.AsSpan().StartsWith(signature)) return null;
        if (bytes.Length < 33 || ReadInt32BigEndian(bytes.AsSpan(8)) != 13 ||
            !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8)) throw Invalid();

        var animation = new ApngFrames(bytes);
        Frame? frame = null;
        int expected = 0, sequence = 0;
        bool hasIdat = false, lastWasIdat = false;
        Span<char> type = stackalloc char[4];
        for (int offset = 8; offset <= bytes.Length - 12;)
        {
            int length = ReadInt32BigEndian(bytes.AsSpan(offset));
            if (length < 0 || length > bytes.Length - offset - 12) throw Invalid();
            Encoding.ASCII.GetChars(bytes.AsSpan(offset + 4, 4), type);
            if (type is "IDAT" && expected == 0) return null;
            var chunk = bytes.AsMemory(offset, length + 12);
            var data = chunk.Span.Slice(8, length);
            if (Crc32(chunk.Span[4..^4]) != ReadUInt32BigEndian(chunk.Span[^4..])) throw Invalid();

            switch (type)
            {
                case "IHDR" when offset == 8:
                    break;
                case "PLTE" when !hasIdat && animation._palette.IsEmpty && length is > 0 and <= 768 && length % 3 == 0:
                    animation._palette = chunk;
                    break;
                case "tRNS" when !hasIdat && animation._transparency.IsEmpty && length <= 256:
                    animation._transparency = chunk;
                    break;
                case "acTL":
                    if (length != 8 || expected != 0) throw Invalid();
                    expected = ReadInt32BigEndian(data);
                    if (expected is <= 0 or > 10_000) throw Invalid();
                    break;
                case "fcTL":
                    if (length != 26 || ReadInt32BigEndian(data) != sequence++ ||
                        (expected > 0 && animation.Count >= expected) || frame?.Data.Count == 0) throw Invalid();
                    frame = animation.ReadControl(data, !hasIdat);
                    animation._frames.Add(frame);
                    break;
                case "IDAT":
                    // 若首个 fcTL 出现在 IDAT 之后，默认图仅供静态查看，不能混入动画。
                    if (hasIdat && !lastWasIdat) throw Invalid();
                    hasIdat = true;
                    if (length > 0) frame?.Data.Add(chunk.Slice(8, length));
                    break;
                case "fdAT":
                    if (!hasIdat || frame == null || frame.UsesIdat || length < 4 ||
                        ReadInt32BigEndian(data) != sequence++) throw Invalid();
                    if (length > 4) frame.Data.Add(chunk.Slice(12, length - 4));
                    break;
                case "IEND":
                    if (length != 0 || frame == null || frame.Data.Count == 0 ||
                        animation.Count != expected || offset != bytes.Length - 12) throw Invalid();
                    return animation;
                default:
                    // 忽略与像素无关的辅助块；未知或顺序错误的关键块不能跳过。
                    if (!char.IsAsciiLetterLower(type[0]) || type is "tRNS") throw Invalid();
                    break;
            }
            lastWasIdat = type is "IDAT";
            offset += chunk.Length;
        }
        throw Invalid();
    }

    private Frame ReadControl(ReadOnlySpan<byte> data, bool usesIdat)
    {
        int width = ReadInt32BigEndian(data[4..]), height = ReadInt32BigEndian(data[8..]);
        int x = ReadInt32BigEndian(data[12..]), y = ReadInt32BigEndian(data[16..]);
        if (width <= 0 || height <= 0 || x < 0 || y < 0 || x > Width - width || y > Height - height ||
            (usesIdat && (width != Width || height != Height)) || data[25] > 1) throw Invalid();

        int numerator = ReadUInt16BigEndian(data[20..]), denominator = ReadUInt16BigEndian(data[22..]);
        var delay = TimeSpan.FromSeconds((double)numerator / (denominator == 0 ? 100 : denominator));
        var disposal = data[24] switch
        {
            0 => FrameDisposal.Keep,
            1 => FrameDisposal.Background,
            2 => Count == 0 ? FrameDisposal.Background : FrameDisposal.Previous,
            _ => throw Invalid()
        };
        return new Frame(width, height, x, y, delay, data[25] == 1, disposal, usesIdat);
    }

    internal ImagePatch Decode(int index)
    {
        var frame = _frames[index];
        // 多个 fdAT 去掉序号后恰好拼成一条 zlib 流。尺寸和块类型变化后必须重算 CRC。
        int size = frame.Data.Sum(block => block.Length);
        int start = 33 + _palette.Length + _transparency.Length;
        var bytes = new byte[start + size + 12 + 12]; // 签名和 IHDR、调色板和透明度、IDAT、IEND
        var header = bytes.AsSpan(0, 33);
        _file.AsSpan(0, 33).CopyTo(header);
        WriteInt32BigEndian(header[16..], frame.Width);
        WriteInt32BigEndian(header[20..], frame.Height);
        WriteUInt32BigEndian(header[29..], Crc32(header[12..29]));
        _palette.Span.CopyTo(bytes.AsSpan(33));
        _transparency.Span.CopyTo(bytes.AsSpan(33 + _palette.Length));
        _file.AsSpan(^12).CopyTo(bytes.AsSpan(^12));

        var idat = bytes.AsSpan(start, size + 12);
        WriteInt32BigEndian(idat, size);
        "IDAT"u8.CopyTo(idat[4..]);
        int offset = 8;
        foreach (var block in frame.Data)
        {
            block.Span.CopyTo(idat[offset..]);
            offset += block.Length;
        }
        // WIC 可能把损坏的 zlib 头静默解码为全透明图。
        if (size < 8 || (idat[8] & 15) != 8 || ReadUInt16BigEndian(idat[8..]) % 31 != 0) throw Invalid();
        WriteUInt32BigEndian(idat[^4..], Crc32(idat[4..^4]));

        using var png = new MemoryStream(bytes, writable: false);
        var decoder = new PngBitmapDecoder(png, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        var image = decoder.Frames[0];
        image.Freeze();
        return new ImagePatch(image, frame.X, frame.Y, frame.Delay, frame.Blend, frame.Disposal);
    }

    private static readonly uint[] CrcTable = CreateCrcTable();

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
                value = (value >> 1) ^ ((value & 1) == 0 ? 0 : 0xedb88320u);
            table[i] = value;
        }
        return table;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte b in data) crc = (crc >> 8) ^ CrcTable[(byte)(crc ^ b)];
        return ~crc;
    }
}
