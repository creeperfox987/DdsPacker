using System;

namespace DdsPacker;

/// <summary>
/// 一张 RGBA8 图像（行优先、第一行在顶部、每个像素 4 字节 R,G,B,A）。
/// 刻意不用 ImageSharp/System.Drawing：离线环境零依赖，内存占用可控。
/// </summary>
internal sealed class RgbaImage
{
    public readonly int Width;
    public readonly int Height;
    public readonly byte[] Pixels;

    public RgbaImage(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), $"尺寸非法: {width}x{height}");
        Width = width;
        Height = height;
        Pixels = new byte[checked(width * height * 4)];
    }

    public RgbaImage Clone()
    {
        var c = new RgbaImage(Width, Height);
        Buffer.BlockCopy(Pixels, 0, c.Pixels, 0, Pixels.Length);
        return c;
    }

    /// <summary>右下角用全透明像素补齐到目标尺寸（原图内容保持 (0,0) 对齐）。</summary>
    public RgbaImage PadTo(int width, int height)
    {
        if (width < Width || height < Height)
            throw new ArgumentException($"不能把 {Width}x{Height} 裁剪成 {width}x{height}");
        if (width == Width && height == Height) return Clone();

        var dst = new RgbaImage(width, height);
        int rowBytes = Width * 4;
        for (int y = 0; y < Height; y++)
        {
            Buffer.BlockCopy(Pixels, y * rowBytes, dst.Pixels, y * width * 4, rowBytes);
        }
        return dst;
    }

    /// <summary>
    /// 2x2 盒式滤波缩小一半（尺寸向上取整，奇数边界复制最后一列/行）。
    /// 半透明边缘必须按预乘 alpha 计算，否则缩小后会出现黑边：
    ///  · pma=true  —— 源数据本身已是预乘，直接平均；
    ///  · pma=false —— 先乘 alpha 再平均，最后反预乘。
    /// </summary>
    public RgbaImage DownscaleHalf(bool premultiplied)
    {
        // 与 GPU/DDS 的 mip 尺寸规则保持一致：max(1, floor(size/2))
        int dw = Math.Max(1, Width / 2);
        int dh = Math.Max(1, Height / 2);
        var dst = new RgbaImage(dw, dh);

        for (int y = 0; y < dh; y++)
        {
            int sy0 = Math.Min(y * 2, Height - 1);
            int sy1 = Math.Min(y * 2 + 1, Height - 1);

            for (int x = 0; x < dw; x++)
            {
                int sx0 = Math.Min(x * 2, Width - 1);
                int sx1 = Math.Min(x * 2 + 1, Width - 1);

                int a0 = Pixels[(sy0 * Width + sx0) * 4 + 3];
                int a1 = Pixels[(sy0 * Width + sx1) * 4 + 3];
                int a2 = Pixels[(sy1 * Width + sx0) * 4 + 3];
                int a3 = Pixels[(sy1 * Width + sx1) * 4 + 3];
                int aSum = a0 + a1 + a2 + a3;
                int outA = (aSum + 2) / 4;

                int r, g, b;
                if (premultiplied)
                {
                    // 数据已是预乘：直接平均，等价于正确的预乘 mip
                    r = SumChannel(sy0, sx0, sy0, sx1, sy1, sx0, sy1, sx1, 0);
                    g = SumChannel(sy0, sx0, sy0, sx1, sy1, sx0, sy1, sx1, 1);
                    b = SumChannel(sy0, sx0, sy0, sx1, sy1, sx0, sy1, sx1, 2);
                    r = (r + 2) / 4; g = (g + 2) / 4; b = (b + 2) / 4;
                }
                else if (aSum == 0)
                {
                    r = g = b = 0;
                }
                else
                {
                    // 反预乘：sum(rgb * a) / sum(a)
                    r = WeightedChannel(sy0, sx0, sy0, sx1, sy1, sx0, sy1, sx1, 0) / aSum;
                    g = WeightedChannel(sy0, sx0, sy0, sx1, sy1, sx0, sy1, sx1, 1) / aSum;
                    b = WeightedChannel(sy0, sx0, sy0, sx1, sy1, sx0, sy1, sx1, 2) / aSum;
                }

                int o = (y * dw + x) * 4;
                dst.Pixels[o + 0] = (byte)Math.Clamp(r, 0, 255);
                dst.Pixels[o + 1] = (byte)Math.Clamp(g, 0, 255);
                dst.Pixels[o + 2] = (byte)Math.Clamp(b, 0, 255);
                dst.Pixels[o + 3] = (byte)outA;
            }
        }
        return dst;
    }

    private int SumChannel(int y0, int x0, int y1, int x1, int y2, int x2, int y3, int x3, int c)
        => Pixels[(y0 * Width + x0) * 4 + c] + Pixels[(y1 * Width + x1) * 4 + c]
         + Pixels[(y2 * Width + x2) * 4 + c] + Pixels[(y3 * Width + x3) * 4 + c];

    private int WeightedChannel(int y0, int x0, int y1, int x1, int y2, int x2, int y3, int x3, int c)
        => Pixels[(y0 * Width + x0) * 4 + c] * Pixels[(y0 * Width + x0) * 4 + 3]
         + Pixels[(y1 * Width + x1) * 4 + c] * Pixels[(y1 * Width + x1) * 4 + 3]
         + Pixels[(y2 * Width + x2) * 4 + c] * Pixels[(y2 * Width + x2) * 4 + 3]
         + Pixels[(y3 * Width + x3) * 4 + c] * Pixels[(y3 * Width + x3) * 4 + 3];

    public AlphaStats GetAlphaStats()
    {
        long transparent = 0, semi = 0;
        int min = 255;
        for (int i = 3; i < Pixels.Length; i += 4)
        {
            byte a = Pixels[i];
            if (a == 0) transparent++;
            else if (a < 255) semi++;
            if (a < min) min = a;
        }
        return new AlphaStats(transparent, semi, min);
    }
}

internal readonly struct AlphaStats
{
    public readonly long FullyTransparent;
    public readonly long SemiTransparent;
    public readonly int MinAlpha;

    public AlphaStats(long fullyTransparent, long semiTransparent, int minAlpha)
    {
        FullyTransparent = fullyTransparent;
        SemiTransparent = semiTransparent;
        MinAlpha = minAlpha;
    }

    public bool HasAlpha => MinAlpha < 255;
}
