using System.IO;
using System.Text;
#if WINDOWS
using System.Windows.Media.Imaging;
#endif
using static System.Buffers.Binary.BinaryPrimitives;

namespace AdofaiModManager.Views;

/// <summary>WIC 只认识 PNG 的默认图。先索引压缩块，在需要显示一帧时才把该帧还原为独立 PNG。</summary>
internal sealed class ApngFrames
{
    private sealed record Frame(int Width, int Height, int X, int Y, TimeSpan Delay,
        bool Blend, FrameDisposal Disposal, bool UsesIdat)
    {
        internal List<(long Offset, int Length)> Data { get; } = [];
        internal uint? IdatCrc { get; set; }
    }

    private readonly List<Frame> _frames = [];
    private readonly Stream _file;
    private readonly byte[] _header;
    private readonly byte[] _end = new byte[12];
    private byte[] _scratch = [];
    private ReadOnlyMemory<byte> _palette, _transparency;

    internal int Width { get; }
    internal int Height { get; }
    internal int Count => _frames.Count;

    private ApngFrames(Stream file, byte[] bytes)
    {
        _file = file;
        _header = bytes;
        Width = ReadInt32BigEndian(bytes.AsSpan(16));
        Height = ReadInt32BigEndian(bytes.AsSpan(20));
        if (Width <= 0 || Height <= 0) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("APNG 数据损坏或帧信息无效。");

    internal static ApngFrames? TryRead(byte[] bytes) => TryRead(new MemoryStream(bytes, false));

    internal static ApngFrames? TryRead(Stream file, CancellationToken token = default)
    {
        file.Position = 0;
        var bytes = new byte[Math.Min(33, file.Length)];
        file.ReadExactly(bytes);
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!bytes.AsSpan().StartsWith(signature)) return null;
        if (bytes.Length < 33 || ReadInt32BigEndian(bytes.AsSpan(8)) != 13 ||
            !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8)) throw Invalid();

        var animation = new ApngFrames(file, bytes);
        Frame? frame = null;
        int expected = 0, sequence = 0;
        bool hasIdat = false, lastWasIdat = false;
        Span<char> type = stackalloc char[4];
        file.Position = 8;
        var buffer = new byte[65536];
        Span<byte> prefix = stackalloc byte[8];
        Span<byte> checksum = stackalloc byte[4];
        while (file.Position <= file.Length - 12)
        {
            long offset = file.Position;
            file.ReadExactly(prefix);
            int length = ReadInt32BigEndian(prefix);
            if (length < 0 || length > file.Length - offset - 12) throw Invalid();
            Encoding.ASCII.GetChars(prefix[4..], type);
            if (type is "IDAT" && expected == 0) return null;
            // 仅保留控制信息和偏移量，分块校验压缩数据。
            int keep = type is "PLTE" or "tRNS" ? Math.Min(768, length) : Math.Min(26, length);
            var chunk = new byte[keep + 12];
            prefix.CopyTo(chunk);
            var data = chunk.AsSpan(8, keep);
            uint crc = UpdateCrc(uint.MaxValue, prefix[4..]);
            for (int remaining = length; remaining > 0;)
            {
                token.ThrowIfCancellationRequested();
                var block = buffer.AsSpan(0, Math.Min(remaining, buffer.Length));
                file.ReadExactly(block);
                if (remaining == length) block[..keep].CopyTo(data);
                crc = UpdateCrc(crc, block);
                remaining -= block.Length;
            }
            file.ReadExactly(checksum);
            if (~crc != ReadUInt32BigEndian(checksum)) throw Invalid();
            checksum.CopyTo(chunk.AsSpan(8 + keep));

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
                    if (length > 0) frame?.Data.Add((offset + 8, length));
                    break;
                case "fdAT":
                    if (!hasIdat || frame == null || frame.UsesIdat || length < 4 ||
                        ReadInt32BigEndian(data) != sequence++) throw Invalid();
                    if (length > 4) frame.Data.Add((offset + 12, length - 4));
                    break;
                case "IEND":
                    if (length != 0 || frame == null || frame.Data.Count == 0 ||
                        animation.Count != expected || offset != file.Length - 12) throw Invalid();
                    chunk.CopyTo(animation._end, 0);
                    return animation;
                default:
                    // 忽略与像素无关的辅助块；未知或顺序错误的关键块不能跳过。
                    if (!char.IsAsciiLetterLower(type[0]) || type is "tRNS") throw Invalid();
                    break;
            }
            lastWasIdat = type is "IDAT";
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
        int length = checked(start + size + 24);
        // OnLoad 在返回前已读完本帧。按 64 KiB 取整，复用大对象堆上的压缩缓冲区。
        if (_scratch.Length < length)
            _scratch = GC.AllocateUninitializedArray<byte>(checked((length + 65535) & ~65535));
        var bytes = _scratch;
        var header = bytes.AsSpan(0, 33);
        _header.AsSpan().CopyTo(header);
        WriteInt32BigEndian(header[16..], frame.Width);
        WriteInt32BigEndian(header[20..], frame.Height);
        WriteUInt32BigEndian(header[29..], Crc32(header[12..29]));
        _palette.Span.CopyTo(bytes.AsSpan(33));
        _transparency.Span.CopyTo(bytes.AsSpan(33 + _palette.Length));
        _end.AsSpan().CopyTo(bytes.AsSpan(length - 12, 12));

        var idat = bytes.AsSpan(start, size + 12);
        WriteInt32BigEndian(idat, size);
        "IDAT"u8.CopyTo(idat[4..]);
        int offset = 8;
        foreach (var block in frame.Data)
        {
            _file.Position = block.Offset;
            _file.ReadExactly(idat.Slice(offset, block.Length));
            offset += block.Length;
        }
        // WIC 可能把损坏的 zlib 头静默解码为全透明图。
        if (size < 8 || (idat[8] & 15) != 8 || ReadUInt16BigEndian(idat[8..]) % 31 != 0) throw Invalid();
        // 播放期间文件只读，第二轮起复用合并 IDAT 后的校验值。
        WriteUInt32BigEndian(idat[^4..], frame.IdatCrc ??= Crc32(idat[4..^4]));

#if WINDOWS
        using var png = new MemoryStream(bytes, 0, length, writable: false);
        var decoder = new PngBitmapDecoder(png, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        var image = decoder.Frames[0];
        image.Freeze();
#else
        // 合成器在下一次 Decode 前就会复制像素，可直接借用压缩缓冲区。
        var image = new PngPatch(bytes, length, frame.Width, frame.Height);
#endif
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

    private static uint Crc32(ReadOnlySpan<byte> data) => ~UpdateCrc(uint.MaxValue, data);

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data) crc = (crc >> 8) ^ CrcTable[(byte)(crc ^ b)];
        return crc;
    }
}
