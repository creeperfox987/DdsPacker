using System;

namespace DdsPacker;

/// <summary>
/// 第一代 BC7 模式 6 编码器（v1），保留下来做回归对照，bench 命令会拿它当基线。
///
/// 算法：每通道取 min/max 当初始端点（= 4D 包围盒对角线）→ 算索引 →
/// 一次最小二乘重拟合 → 再算索引 → 锚点归一 → 打包。
///
/// 已知缺陷（v2 修的就是这些）：
///  · 包围盒把「RGB 最大」和「Alpha 最大」配成同一个端点，遇到透明背景 +
///    反差边缘（alpha 与亮度反相关）的块，初始方向就是错的，整块会褪成灰；
///  · 误差不分 alpha 权重，全透明像素的 RGB 会把端点拽走；
///  · 只重拟合一次，且无条件采用最后一次结果；
///  · p-bit 奇偶按通道奇偶多数投票，没有评估过真实误差。
/// </summary>
internal static class Bc7BoxEncoder
{
    // BC7 4bit 索引对应的 6bit 插值权重
    private static readonly int[] Weights = { 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 };

    public static byte[] Encode(byte[] rgba, int width, int height)
    {
        int blocksX = Math.Max(1, (width + 3) / 4);
        int blocksY = Math.Max(1, (height + 3) / 4);
        var output = new byte[blocksX * blocksY * 16];

        var pixels = new byte[16 * 4];

        for (int by = 0; by < blocksY; by++)
        {
            for (int bx = 0; bx < blocksX; bx++)
            {
                for (int y = 0; y < 4; y++)
                {
                    int sy = Math.Min(by * 4 + y, height - 1);
                    for (int x = 0; x < 4; x++)
                    {
                        int sx = Math.Min(bx * 4 + x, width - 1);
                        int si = (sy * width + sx) * 4;
                        int di = (y * 4 + x) * 4;
                        pixels[di] = rgba[si];
                        pixels[di + 1] = rgba[si + 1];
                        pixels[di + 2] = rgba[si + 2];
                        pixels[di + 3] = rgba[si + 3];
                    }
                }

                EncodeBlock(pixels, output, (by * blocksX + bx) * 16);
            }
        }

        return output;
    }

    private static void EncodeBlock(byte[] pixels, byte[] dst, int dstOffset)
    {
        Span<int> e0 = stackalloc int[4];
        Span<int> e1 = stackalloc int[4];
        Span<byte> indices = stackalloc byte[16];
        Span<int> candidates = stackalloc int[16 * 4];

        // 1) 初始端点：各通道最小/最大值（包围盒）
        for (int c = 0; c < 4; c++)
        {
            int min = 255, max = 0;
            for (int i = 0; i < 16; i++)
            {
                int v = pixels[i * 4 + c];
                if (v < min) min = v;
                if (v > max) max = v;
            }
            e0[c] = min;
            e1[c] = max;
        }

        MakeRepresentable(e0);
        MakeRepresentable(e1);
        ComputeIndices(pixels, e0, e1, candidates, indices);

        // 2) 用当前索引做一次最小二乘重拟合，显著改善渐变/半透明块的端点
        Refit(pixels, indices, e0, e1);
        MakeRepresentable(e0);
        MakeRepresentable(e1);
        ComputeIndices(pixels, e0, e1, candidates, indices);

        // 3) 锚点（像素 0）的最高位是隐含的，必须为 0；否则交换端点并翻转索引
        if (indices[0] > 7)
        {
            for (int c = 0; c < 4; c++)
            {
                (e0[c], e1[c]) = (e1[c], e0[c]);
            }
            for (int i = 0; i < 16; i++)
                indices[i] = (byte)(15 - indices[i]);
        }

        // 4) 打包
        int bit = 0;
        WriteBits(dst, dstOffset, ref bit, 0x40, 7); // mode 6

        for (int c = 0; c < 4; c++)
        {
            WriteBits(dst, dstOffset, ref bit, (uint)(e0[c] >> 1), 7);
            WriteBits(dst, dstOffset, ref bit, (uint)(e1[c] >> 1), 7);
        }

        WriteBits(dst, dstOffset, ref bit, (uint)(e0[0] & 1), 1);
        WriteBits(dst, dstOffset, ref bit, (uint)(e1[0] & 1), 1);

        WriteBits(dst, dstOffset, ref bit, (uint)(indices[0] & 7), 3);
        for (int i = 1; i < 16; i++)
            WriteBits(dst, dstOffset, ref bit, indices[i], 4);
    }

    /// <summary>
    /// BC7 端点的高 7 位在四个通道间共享同一个 p-bit，所以四个通道的奇偶性必须一致。
    /// 这里选让误差最小的 p，并把每个通道微调 ±1。
    /// </summary>
    private static void MakeRepresentable(Span<int> e)
    {
        for (int c = 0; c < 4; c++) e[c] = Math.Clamp(e[c], 0, 255);

        int mismatch0 = 0, mismatch1 = 0;
        for (int c = 0; c < 4; c++)
        {
            if ((e[c] & 1) != 0) mismatch0++;
            else mismatch1++;
        }

        int p = mismatch0 <= mismatch1 ? 0 : 1;
        for (int c = 0; c < 4; c++)
            e[c] = (e[c] & ~1) | p;
    }

    private static void ComputeIndices(byte[] pixels, ReadOnlySpan<int> e0, ReadOnlySpan<int> e1, Span<int> candidates, Span<byte> indices)
    {
        for (int w = 0; w < 16; w++)
        {
            int weight = Weights[w];
            int inv = 64 - weight;
            for (int c = 0; c < 4; c++)
                candidates[w * 4 + c] = (e0[c] * inv + e1[c] * weight + 32) >> 6;
        }

        for (int i = 0; i < 16; i++)
        {
            int r = pixels[i * 4], g = pixels[i * 4 + 1], b = pixels[i * 4 + 2], a = pixels[i * 4 + 3];
            int best = 0;
            int bestError = int.MaxValue;

            for (int w = 0; w < 16; w++)
            {
                int dr = candidates[w * 4] - r;
                int dg = candidates[w * 4 + 1] - g;
                int db = candidates[w * 4 + 2] - b;
                int da = candidates[w * 4 + 3] - a;
                int error = dr * dr + dg * dg + db * db + da * da;
                if (error < bestError)
                {
                    bestError = error;
                    best = w;
                }
            }

            indices[i] = (byte)best;
        }
    }

    private static void Refit(byte[] pixels, ReadOnlySpan<byte> indices, Span<int> e0, Span<int> e1)
    {
        double s11 = 0, s12 = 0, s22 = 0;
        for (int i = 0; i < 16; i++)
        {
            double t = Weights[indices[i]] / 64.0;
            double u = 1 - t;
            s11 += u * u;
            s12 += u * t;
            s22 += t * t;
        }

        double det = s11 * s22 - s12 * s12;
        if (Math.Abs(det) < 1e-9) return;

        for (int c = 0; c < 4; c++)
        {
            double b1 = 0, b2 = 0;
            for (int i = 0; i < 16; i++)
            {
                double t = Weights[indices[i]] / 64.0;
                double v = pixels[i * 4 + c];
                b1 += (1 - t) * v;
                b2 += t * v;
            }

            double a = (b1 * s22 - b2 * s12) / det;
            double b = (b2 * s11 - b1 * s12) / det;
            e0[c] = (int)Math.Round(Math.Clamp(a, 0, 255));
            e1[c] = (int)Math.Round(Math.Clamp(b, 0, 255));
        }
    }

    private static void WriteBits(byte[] dst, int offset, ref int bit, uint value, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (((value >> i) & 1) != 0)
                dst[offset + (bit >> 3)] |= (byte)(1 << (bit & 7));
            bit++;
        }
    }
}
