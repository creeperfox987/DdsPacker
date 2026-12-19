using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace DdsPacker;

/// <summary>
/// 零依赖 PNG 编解码器（只支持非隔行扫描）。
/// 支持 color type 0/2/3/4/6、位深 1/2/4/8/16，含 tRNS 透明色。
/// 游戏里的 Spine 图集都是 8bit 非隔行 PNG，这个覆盖面足够；
/// 遇到 Adam7 隔行图会给出明确报错而不是悄悄产出错图。
/// </summary>
internal static class PngCodec
{
    // 分阶段耗时剖析（pack --profile 用）：Profile=false 时完全不写，默认零影响。
    internal static bool Profile;
    internal static double LastInflateMs, LastUnfilterMs, LastExpandMs;

    private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    // ---------------------------------------------------------------- 解码

    public static RgbaImage Decode(string path) => Decode(File.ReadAllBytes(path));

    /// <summary>只读 PNG 头部拿宽高（供清单记录“已存在跳过”的页，不整图解码）。</summary>
    public static bool TryReadSize(string path, out int width, out int height)
    {
        width = 0;
        height = 0;
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> head = stackalloc byte[24];
            int read = 0;
            while (read < head.Length)
            {
                int n = fs.Read(head[read..]);
                if (n <= 0) break;
                read += n;
            }
            if (read < head.Length) return false;
            if (!head[..8].SequenceEqual(Signature)) return false;
            if (head[12] != (byte)'I' || head[13] != (byte)'H' || head[14] != (byte)'D' || head[15] != (byte)'R') return false;
            uint w = BinaryPrimitives.ReadUInt32BigEndian(head.Slice(16, 4));
            uint h = BinaryPrimitives.ReadUInt32BigEndian(head.Slice(20, 4));
            if (w == 0 || h == 0 || w > int.MaxValue || h > int.MaxValue) return false;
            width = (int)w;
            height = (int)h;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static RgbaImage Decode(byte[] data)
    {
        if (data.Length < 8 || !data.AsSpan(0, 8).SequenceEqual(Signature))
            throw new InvalidDataException("不是合法的 PNG（文件头不匹配）");

        int width = 0, height = 0, bitDepth = 0, colorType = -1, interlace = -1;
        byte[] palette = null;
        byte[] trns = null;
        bool sawIhdr = false;

        using var idat = new MemoryStream();
        int pos = 8;
        bool sawIend = false;

        while (pos + 8 <= data.Length && !sawIend)
        {
            uint lenU = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
            pos += 4;
            if (lenU > int.MaxValue) throw new InvalidDataException("PNG 数据块长度非法");
            int len = (int)lenU;

            string type = Encoding.ASCII.GetString(data, pos, 4);
            pos += 4;

            if (pos + len + 4 > data.Length)
                throw new InvalidDataException($"PNG 数据块 {type} 越界（文件可能被截断）");

            var chunkData = data.AsSpan(pos, len);
            uint crcStored = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + len, 4));
            uint crcActual = Crc32.Compute(data.AsSpan(pos - 4, len + 4)); // type + data
            if (crcStored != crcActual)
                throw new InvalidDataException($"PNG 数据块 {type} CRC 校验失败（文件已损坏）");

            switch (type)
            {
                case "IHDR":
                    if (len != 13) throw new InvalidDataException("IHDR 长度非法");
                    width = (int)BinaryPrimitives.ReadUInt32BigEndian(chunkData);
                    height = (int)BinaryPrimitives.ReadUInt32BigEndian(chunkData[4..]);
                    bitDepth = chunkData[8];
                    colorType = chunkData[9];
                    if (chunkData[10] != 0) throw new InvalidDataException("不支持的 PNG 压缩方式");
                    if (chunkData[11] != 0) throw new InvalidDataException("不支持的 PNG 滤波方式");
                    interlace = chunkData[12];
                    sawIhdr = true;
                    break;

                case "PLTE":
                    palette = chunkData.ToArray();
                    break;

                case "tRNS":
                    trns = chunkData.ToArray();
                    break;

                case "IDAT":
                    idat.Write(chunkData);
                    break;

                case "IEND":
                    sawIend = true;
                    break;
            }

            pos += len + 4;
        }

        if (!sawIhdr) throw new InvalidDataException("PNG 缺少 IHDR");
        if (width <= 0 || height <= 0) throw new InvalidDataException($"PNG 尺寸非法: {width}x{height}");
        if (interlace != 0) throw new InvalidDataException("不支持隔行扫描（Adam7）的 PNG，请另存为非隔行 PNG 后再打包");
        if (idat.Length == 0) throw new InvalidDataException("PNG 缺少 IDAT 图像数据");

        int channels = colorType switch
        {
            0 => 1,
            2 => 3,
            3 => 1,
            4 => 2,
            6 => 4,
            _ => throw new InvalidDataException($"不支持的 PNG 颜色类型: {colorType}")
        };
        if (bitDepth != 1 && bitDepth != 2 && bitDepth != 4 && bitDepth != 8 && bitDepth != 16)
            throw new InvalidDataException($"不支持的 PNG 位深: {bitDepth}");
        if (bitDepth < 8 && colorType != 0 && colorType != 3)
            throw new InvalidDataException($"颜色类型 {colorType} 不允许位深 {bitDepth}");
        if (colorType == 3 && palette == null)
            throw new InvalidDataException("调色板 PNG 缺少 PLTE");

        int bitsPerPixel = channels * bitDepth;
        int bpp = Math.Max(1, bitsPerPixel / 8);
        int rowBytes = (width * bitsPerPixel + 7) / 8;
        long expected = (long)(rowBytes + 1) * height;

        Stopwatch swPng = null;
        if (Profile)
        {
            LastInflateMs = LastUnfilterMs = LastExpandMs = 0;
            swPng = Stopwatch.StartNew();
        }

        byte[] raw = Inflate(idat.ToArray(), expected);
        if (Profile) { LastInflateMs = swPng.Elapsed.TotalMilliseconds; swPng.Restart(); }
        if (raw.LongLength < expected)
            throw new InvalidDataException($"PNG 像素数据不足（需要 {expected} 字节，实际 {raw.LongLength}）");

        byte[] prev0 = new byte[rowBytes];         // 第 0 行的 prev 全零；之后直接引用 raw 上一行
        int rowStride = rowBytes + 1;              // raw 每行 = 1 字节 filter + rowBytes

        for (int y = 0; y < height; y++)
        {
            // 原地去滤波：直接改写 raw 的当前行（去掉 raw→cur→scan/prev 的整行拷贝）。
            // 偏移用 long 计算，避免大图乘法溢出；raw.LongLength 已在前面保证 >= expected。
            long rowStart = (long)y * rowStride;
            int filter = raw[(int)rowStart];
            int dataStart = (int)(rowStart + 1);
            Span<byte> cur = raw.AsSpan(dataStart, rowBytes);
            ReadOnlySpan<byte> prev = y == 0
                ? prev0
                : raw.AsSpan((int)((long)(y - 1) * rowStride + 1), rowBytes);

            Unfilter(filter, cur, prev, bpp);
        }

        if (Profile) { LastUnfilterMs = swPng.Elapsed.TotalMilliseconds; swPng.Restart(); }
        var decoded = Expand(raw, rowStride, width, height, bitDepth, colorType, palette, trns);
        if (Profile) LastExpandMs = swPng.Elapsed.TotalMilliseconds;
        return decoded;
    }

    private static byte[] Inflate(byte[] zlib, long expected)
    {
        using var input = new MemoryStream(zlib, writable: false);
        using var z = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] buf = new byte[81920];
        // 正常解压结果应恰好等于 expected；允许少量尾部余量，但必须设上限防止畸形流无限膨胀。
        long limit = expected + 65536;
        int n;
        while ((n = z.Read(buf, 0, buf.Length)) > 0)
        {
            if (output.Length + n > limit)
                throw new InvalidDataException($"PNG 解压数据超过预期尺寸上限（{limit} 字节）");
            output.Write(buf, 0, n);
        }
        return output.ToArray();
    }

    private static void Unfilter(int filter, Span<byte> cur, ReadOnlySpan<byte> prev, int bpp)
    {
        int n = cur.Length;
        switch (filter)
        {
            case 0: // None
                break;

            case 1: // Sub
                for (int i = bpp; i < n; i++)
                    cur[i] = (byte)(cur[i] + cur[i - bpp]);
                break;

            case 2: // Up
            {
                int i = 0;
                int vc = Vector<byte>.Count;
                if (Vector.IsHardwareAccelerated && n >= vc)
                {
                    for (; i <= n - vc; i += vc)
                    {
                        var a = new Vector<byte>(cur.Slice(i, vc));
                        var b = new Vector<byte>(prev.Slice(i, vc));
                        (a + b).CopyTo(cur.Slice(i, vc));
                    }
                }
                for (; i < n; i++)
                    cur[i] = (byte)(cur[i] + prev[i]);
                break;
            }

            case 3: // Average
                for (int i = 0; i < bpp && i < n; i++)
                    cur[i] = (byte)(cur[i] + (prev[i] >> 1));
                for (int i = bpp; i < n; i++)
                {
                    int left = cur[i - bpp];
                    cur[i] = (byte)(cur[i] + ((left + prev[i]) >> 1));
                }
                break;

            case 4: // Paeth
                // 首 bpp 字节 left=0、upLeft=0，Paeth(0, up, 0) 恒等于 up
                for (int i = 0; i < bpp && i < n; i++)
                    cur[i] = (byte)(cur[i] + prev[i]);
                for (int i = bpp; i < n; i++)
                {
                    int left = cur[i - bpp];
                    int up = prev[i];
                    int upLeft = prev[i - bpp];
                    cur[i] = (byte)(cur[i] + Paeth(left, up, upLeft));
                }
                break;

            default:
                throw new InvalidDataException($"未知的 PNG 行滤波类型: {filter}");
        }
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    private static RgbaImage Expand(byte[] scan, int rowStride, int width, int height, int bitDepth, int colorType, byte[] palette, byte[] trns)
    {
        var img = new RgbaImage(width, height);

        int trnsGray = -1, trnsR = -1, trnsG = -1, trnsB = -1;
        if (trns != null)
        {
            if (colorType == 0 && trns.Length >= 2)
                trnsGray = (trns[0] << 8) | trns[1];
            else if (colorType == 2 && trns.Length >= 6)
            {
                trnsR = (trns[0] << 8) | trns[1];
                trnsG = (trns[2] << 8) | trns[3];
                trnsB = (trns[4] << 8) | trns[5];
            }
        }

        byte PaletteR(int i) => palette != null && i * 3 + 2 < palette.Length ? palette[i * 3] : (byte)0;
        byte PaletteG(int i) => palette != null && i * 3 + 2 < palette.Length ? palette[i * 3 + 1] : (byte)0;
        byte PaletteB(int i) => palette != null && i * 3 + 2 < palette.Length ? palette[i * 3 + 2] : (byte)0;
        byte PaletteA(int i) => trns != null && i < trns.Length ? trns[i] : (byte)255;

        // 8bit 常见格式的标量快速路径（行为与下面通用路径逐字节一致）：
        //  · ct6：整行直接拷贝
        //  · ct2 无 tRNS：逐像素写 RGB + 255
        //  · ct0 无 tRNS：灰度复制到 RGB + 255
        //  · ct4：灰度 + Alpha（忽略 tRNS）
        if (bitDepth == 8 && colorType == 6)
        {
            int rowBytes = width * 4;
            for (int y = 0; y < height; y++)
            {
                int rowStart = (int)((long)y * rowStride + 1);
                Buffer.BlockCopy(scan, rowStart, img.Pixels, y * rowBytes, rowBytes);
            }
            return img;
        }
        if (bitDepth == 8 && colorType == 2 && trnsR < 0)
        {
            byte[] src = scan, dst = img.Pixels;
            for (int y = 0; y < height; y++)
            {
                int s = (int)((long)y * rowStride + 1);
                int d = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    dst[d] = src[s];
                    dst[d + 1] = src[s + 1];
                    dst[d + 2] = src[s + 2];
                    dst[d + 3] = 255;
                    s += 3; d += 4;
                }
            }
            return img;
        }
        if (bitDepth == 8 && colorType == 0 && trnsGray < 0)
        {
            byte[] src = scan, dst = img.Pixels;
            for (int y = 0; y < height; y++)
            {
                int s = (int)((long)y * rowStride + 1);
                int d = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    byte g = src[s++];
                    dst[d] = dst[d + 1] = dst[d + 2] = g;
                    dst[d + 3] = 255;
                    d += 4;
                }
            }
            return img;
        }
        if (bitDepth == 8 && colorType == 4)
        {
            byte[] src = scan, dst = img.Pixels;
            for (int y = 0; y < height; y++)
            {
                int s = (int)((long)y * rowStride + 1);
                int d = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    byte g = src[s], a = src[s + 1];
                    s += 2;
                    dst[d] = dst[d + 1] = dst[d + 2] = g;
                    dst[d + 3] = a;
                    d += 4;
                }
            }
            return img;
        }

        for (int y = 0; y < height; y++)
        {
            int rowStart = (int)((long)y * rowStride + 1);
            int outBase = y * width * 4;

            for (int x = 0; x < width; x++)
            {
                int o = outBase + x * 4;
                switch (colorType)
                {
                    case 0: // 灰度
                    {
                        int g = Sample(scan, rowStart, x, bitDepth);
                        byte g8 = ScaleTo8(g, bitDepth);
                        img.Pixels[o] = img.Pixels[o + 1] = img.Pixels[o + 2] = g8;
                        img.Pixels[o + 3] = (trnsGray >= 0 && g == trnsGray) ? (byte)0 : (byte)255;
                        break;
                    }
                    case 2: // RGB
                    {
                        int r = Sample(scan, rowStart, x * 3 + 0, bitDepth);
                        int g = Sample(scan, rowStart, x * 3 + 1, bitDepth);
                        int b = Sample(scan, rowStart, x * 3 + 2, bitDepth);
                        img.Pixels[o] = ScaleTo8(r, bitDepth);
                        img.Pixels[o + 1] = ScaleTo8(g, bitDepth);
                        img.Pixels[o + 2] = ScaleTo8(b, bitDepth);
                        bool match = trnsR >= 0 && r == trnsR && g == trnsG && b == trnsB;
                        img.Pixels[o + 3] = match ? (byte)0 : (byte)255;
                        break;
                    }
                    case 3: // 调色板
                    {
                        int idx = Sample(scan, rowStart, x, bitDepth);
                        int paletteEntries = palette != null ? palette.Length / 3 : 0;
                        if (idx >= paletteEntries)
                            throw new InvalidDataException($"调色板索引 {idx} 越界（PLTE 只有 {paletteEntries} 项）");
                        img.Pixels[o] = PaletteR(idx);
                        img.Pixels[o + 1] = PaletteG(idx);
                        img.Pixels[o + 2] = PaletteB(idx);
                        img.Pixels[o + 3] = PaletteA(idx);
                        break;
                    }
                    case 4: // 灰度 + Alpha
                    {
                        int g = Sample(scan, rowStart, x * 2 + 0, bitDepth);
                        int a = Sample(scan, rowStart, x * 2 + 1, bitDepth);
                        byte g8 = ScaleTo8(g, bitDepth);
                        img.Pixels[o] = img.Pixels[o + 1] = img.Pixels[o + 2] = g8;
                        img.Pixels[o + 3] = ScaleTo8(a, bitDepth);
                        break;
                    }
                    case 6: // RGBA
                    {
                        img.Pixels[o] = ScaleTo8(Sample(scan, rowStart, x * 4 + 0, bitDepth), bitDepth);
                        img.Pixels[o + 1] = ScaleTo8(Sample(scan, rowStart, x * 4 + 1, bitDepth), bitDepth);
                        img.Pixels[o + 2] = ScaleTo8(Sample(scan, rowStart, x * 4 + 2, bitDepth), bitDepth);
                        img.Pixels[o + 3] = ScaleTo8(Sample(scan, rowStart, x * 4 + 3, bitDepth), bitDepth);
                        break;
                    }
                }
            }
        }
        return img;
    }

    /// <summary>按样本序号读取一个样本值（多通道时 sampleIndex = x*channels + c）。</summary>
    private static int Sample(byte[] row, int rowStart, int sampleIndex, int bitDepth)
    {
        switch (bitDepth)
        {
            case 8:
                return row[rowStart + sampleIndex];
            case 16:
                // 返回完整 16bit 值：tRNS 透明色需要按原值比较，输出时再 >>8
                return (row[rowStart + sampleIndex * 2] << 8) | row[rowStart + sampleIndex * 2 + 1];
            default:
            {
                int bitPos = sampleIndex * bitDepth;
                int byteIndex = rowStart + (bitPos >> 3);
                int shift = 8 - bitDepth - (bitPos & 7);
                int mask = (1 << bitDepth) - 1;
                return (row[byteIndex] >> shift) & mask;
            }
        }
    }

    private static byte ScaleTo8(int value, int bitDepth)
    {
        if (bitDepth == 8) return (byte)value;
        if (bitDepth == 16) return (byte)(value >> 8);
        int max = (1 << bitDepth) - 1;
        return (byte)((value * 255 + max / 2) / max);
    }

    // ---------------------------------------------------------------- 编码

    /// <summary>写出 8bit RGBA PNG（仅用于自检样本和 Mod 图标）。</summary>
    public static void Write(string path, RgbaImage img)
    {
        using var fs = File.Create(path);
        Write(fs, img);
    }

    public static void Write(Stream output, RgbaImage img)
    {
        output.Write(Signature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)img.Width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..], (uint)img.Height);
        ihdr[8] = 8;   // bit depth
        ihdr[9] = 6;   // RGBA
        ihdr[10] = 0;  // compression
        ihdr[11] = 0;  // filter
        ihdr[12] = 0;  // no interlace
        WriteChunk(output, "IHDR", ihdr);

        int rowBytes = img.Width * 4;
        using var raw = new MemoryStream((rowBytes + 1) * img.Height);
        for (int y = 0; y < img.Height; y++)
        {
            raw.WriteByte(0); // filter None
            raw.Write(img.Pixels, y * rowBytes, rowBytes);
        }

        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            raw.Position = 0;
            raw.CopyTo(z);
        }

        WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", ReadOnlySpan<byte>.Empty);
    }

    private static void WriteChunk(Stream output, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)data.Length);
        Encoding.ASCII.GetBytes(type, header[4..]);

        output.Write(header);
        output.Write(data);

        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32.ComputeChunk(type, data));
        output.Write(crc);
    }
}
