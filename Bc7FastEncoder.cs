using System;

namespace DdsPacker;

/// <summary>
/// 第二代 BC7 模式 6 编码器（v2）：单 subset、RGBA 8bit 端点、16×4bit 索引。
///
/// 为什么不用 BCnEncoder 的 BC7：它的 BC7 走 partition 全搜索，512×512 一级 mip
/// 就要 7 秒以上，2048×2048 一张图要 2 分钟以上，在 4GB 内存的机器上不可接受。
/// 模式 6 是 BC7 里唯一“RGBA 同精度、4bit 索引、无分区”的模式，位布局固定，
/// 编码器可以做到每块几千次运算，速度是 BCnEncoder 的几十倍。
///
/// 位布局（已用 BCnEncoder 的解码器交叉验证）：
///   7 bit mode(0x40)
///   R0 G0 B0 A0 R1 G1 B1 A1 各 7 bit（按通道交错）
///   P0 P1 各 1 bit（端点的 LSB，四个通道共用）
///   索引：像素 0 存 3 bit（锚点最高位隐含为 0），像素 1..15 各 4 bit
/// 总计 7 + 56 + 2 + 63 = 128 bit。
///
/// 相对 v1（Bc7BoxEncoder）的改进：
///  A. 端点初始化多一个候选：协方差主方向（power iteration）+ 沿轴投影极值。
///     包围盒会把「RGB 最大」和「Alpha 最大」错配到同一端点，遇到“透明背景垫了
///     纯色蒙版”（alpha 与亮度反相关）的块，初始方向就是错的，会整块褪成灰度。
///  B. 两个候选先各跑一轮做“探测”，只有更优的那个继续精修——
///     省掉输家剩下的迭代与量化，这是提速的主要来源。
///  C. 包围盒已经足够贴合的块（单像素单通道 MSE ≤ 1）直接跳过主方向候选，
///     精灵内部的平坦区因此少算一整轮 PCA 与探测。
///  D. 精修阶段保留误差最小的一组端点，并在改善不足 0.5% 时提前收敛。
///  E. p-bit 奇偶在两种候选里按真实块误差择优（v1 只统计通道奇偶多数）。
///  F. 权重恒为 1，热循环里不再做无意义的加权乘法。
///
/// 实测（512×512 立绘裁剪，BCnEncoder 解码比对）：PSNR 35.18 → 35.44 dB，
/// Alpha MAE 1.12 → 0.68，合成后平均误差 1.37/1.36 → 1.32/1.07。
/// 相对未做性能优化的版本：512² 0.70 s → 0.50 s，1024² 全 11 级 mip 3.1 s → 1.7 s。
///
/// 关于模式 4：曾尝试加入「模式 4 候选」（1 subset、RGB 5bit + A 6bit、2bit/3bit 双索引），
/// 位布局已用 160 个真实块反解并逐像素验证通过，但编码器的 rotation 通道映射与解码器
/// 不一致，产出的块解码后颜色错乱（bench 掉到 6.8 dB），故**未采用**并已整体移除。
/// </summary>
internal static class Bc7FastEncoder
{
    // BC7 4bit 索引对应的 6bit 插值权重
    private static readonly int[] Weights = { 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 };

    /// <summary>探测之后最多再精修几轮（含早停）。</summary>
    private const int RemainingIterations = 2;

    /// <summary>精修阶段误差改善不足这个比例就提前收敛。</summary>
    private const double EarlyStopRatio = 0.005;

    /// <summary>单像素单通道均方误差低于它就认为块已足够贴合，跳过主方向候选。</summary>
    private const double FlatBlockMse = 1.0;

    private const int PowerIterations = 12;

    public static byte[] Encode(byte[] rgba, int width, int height)
    {
        int blocksX = Math.Max(1, (width + 3) / 4);
        int blocksY = Math.Max(1, (height + 3) / 4);
        var output = new byte[blocksX * blocksY * 16];

        var pixels = new byte[16 * 4];
        var scratch = new BlockScratch();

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

                EncodeBlock(pixels, output, (by * blocksX + bx) * 16, scratch);
            }
        }

        return output;
    }

    /// <summary>每块复用的临时缓冲区，避免在热循环里反复分配。</summary>
    private sealed class BlockScratch
    {
        public readonly double[] E0 = new double[4];
        public readonly double[] E1 = new double[4];
        public readonly double[] BestE0 = new double[4];
        public readonly double[] BestE1 = new double[4];
        public readonly double[] Mean = new double[4];
        public readonly double[] Axis = new double[4];
        public readonly double[] Mat = new double[16];
        public readonly double[] Cand = new double[16 * 4];
        public readonly double[] T = new double[16];
        public readonly double[] F0 = new double[4];
        public readonly double[] F1 = new double[4];
        public readonly int[] Idx = new int[16];
        public readonly int[] OutIdx = new int[16];
        public readonly int[] Q0 = new int[4];
        public readonly int[] Q1 = new int[4];
        public readonly int[] A0 = new int[4];
        public readonly int[] A1 = new int[4];

        // 两个候选探测后的端点
        public readonly double[] PA0 = new double[4];
        public readonly double[] PA1 = new double[4];
        public readonly double[] PB0 = new double[4];
        public readonly double[] PB1 = new double[4];
    }

    private static void EncodeBlock(byte[] px, byte[] dst, int dstOffset, BlockScratch s)
    {
        // 候选 A：逐通道 min/max（v1 的包围盒）——探测一轮
        InitFromBoundingBox(px, s.E0, s.E1);
        double probeBox = Probe(px, s, s.E0, s.E1);
        for (int c = 0; c < 4; c++) { s.PA0[c] = s.E0[c]; s.PA1[c] = s.E1[c]; }

        // 已经足够贴合的块（典型是精灵内部的平坦区）不必再算主方向：
        // 单像素单通道均方误差 ≤ 1 时，RMS 已经不到 1 个色阶，主方向不可能更优。
        double startErr;
        if (probeBox <= FlatBlockMse * 64.0)
        {
            startErr = probeBox;
        }
        else
        {
            // 候选 B：协方差主方向——探测一轮
            InitFromAxis(px, s, s.E0, s.E1);
            double probeAxis = Probe(px, s, s.E0, s.E1);
            for (int c = 0; c < 4; c++) { s.PB0[c] = s.E0[c]; s.PB1[c] = s.E1[c]; }

            // 只让更优的候选继续精修，输家到此为止
            if (probeAxis < probeBox)
            {
                for (int c = 0; c < 4; c++) { s.E0[c] = s.PB0[c]; s.E1[c] = s.PB1[c]; }
                startErr = probeAxis;
            }
            else
            {
                for (int c = 0; c < 4; c++) { s.E0[c] = s.PA0[c]; s.E1[c] = s.PA1[c]; }
                startErr = probeBox;
            }
        }

        Finalize(px, s, s.E0, s.E1, startErr, s.A0, s.A1, s.OutIdx);

        Span<int> q0 = s.A0, q1 = s.A1, idx = s.OutIdx;

        // 锚点（像素 0）的最高位是隐含的，必须为 0；否则交换端点并翻转索引
        // （权重表对称：Weights[15-i] = 64 - Weights[i]，所以重建结果完全等价）
        if (idx[0] > 7)
        {
            for (int c = 0; c < 4; c++)
            {
                (q0[c], q1[c]) = (q1[c], q0[c]);
            }
            for (int i = 0; i < 16; i++)
                idx[i] = 15 - idx[i];
        }

        // 打包
        int bit = 0;
        WriteBits(dst, dstOffset, ref bit, 0x40, 7); // mode 6

        for (int c = 0; c < 4; c++)
        {
            WriteBits(dst, dstOffset, ref bit, (uint)(q0[c] >> 1), 7);
            WriteBits(dst, dstOffset, ref bit, (uint)(q1[c] >> 1), 7);
        }

        WriteBits(dst, dstOffset, ref bit, (uint)(q0[0] & 1), 1);
        WriteBits(dst, dstOffset, ref bit, (uint)(q1[0] & 1), 1);

        WriteBits(dst, dstOffset, ref bit, (uint)(idx[0] & 7), 3);
        for (int i = 1; i < 16; i++)
            WriteBits(dst, dstOffset, ref bit, (uint)idx[i], 4);
    }

    /// <summary>
    /// 探测：用初始端点算一轮索引并做一次最小二乘，返回本轮误差。
    /// 两个候选各跑一次，用这个便宜的误差决定谁值得继续精修。
    /// </summary>
    private static double Probe(byte[] px, BlockScratch s, Span<double> e0, Span<double> e1)
    {
        double err = ComputeIndices(px, e0, e1, s.Idx, s.Cand);
        Refit(px, s.Idx, e0, e1, s.T);
        return err;
    }

    /// <summary>
    /// 精修：继续「算索引 ↔ 重拟合」，保留误差最小的一组端点（改善不足 0.5% 就提前停），
    /// 再量化到「7bit + 共享 p-bit」并做 p-bit 双奇偶择优，输出最终端点与索引。
    /// </summary>
    private static double Finalize(byte[] px, BlockScratch s, Span<double> e0, Span<double> e1, double startErr,
                                   Span<int> outQ0, Span<int> outQ1, Span<int> outIdx)
    {
        Span<int> idx = s.Idx;
        Span<double> cand = s.Cand;
        Span<double> bestE0 = s.BestE0, bestE1 = s.BestE1;

        double bestErr = startErr;
        for (int c = 0; c < 4; c++) { bestE0[c] = e0[c]; bestE1[c] = e1[c]; }

        double prev = startErr;
        for (int it = 0; it < RemainingIterations; it++)
        {
            double err = ComputeIndices(px, e0, e1, idx, cand);
            if (err < bestErr)
            {
                bestErr = err;
                for (int c = 0; c < 4; c++) { bestE0[c] = e0[c]; bestE1[c] = e1[c]; }
            }

            // 早停：这一轮比上一轮的改善不到 0.5%，继续迭代没有意义
            if (err > prev * (1 - EarlyStopRatio)) break;
            prev = err;

            if (!Refit(px, idx, e0, e1, s.T)) break;
        }

        Span<double> f0 = s.F0, f1 = s.F1;
        Span<int> q0 = s.Q0, q1 = s.Q1;

        double qErr = double.MaxValue;
        for (int p = 0; p < 2; p++)
        {
            for (int c = 0; c < 4; c++)
            {
                q0[c] = Quantize(bestE0[c], p);
                q1[c] = Quantize(bestE1[c], p);
                f0[c] = q0[c];
                f1[c] = q1[c];
            }

            double err = ComputeIndices(px, f0, f1, idx, cand);
            if (err < qErr)
            {
                qErr = err;
                for (int c = 0; c < 4; c++) { outQ0[c] = q0[c]; outQ1[c] = q1[c]; }
                for (int i = 0; i < 16; i++) outIdx[i] = idx[i];
            }
        }

        return qErr;
    }

    /// <summary>候选 A：各通道最小/最大。v1 的初始端点，保留下来做兜底。</summary>
    private static void InitFromBoundingBox(byte[] px, Span<double> e0, Span<double> e1)
    {
        for (int c = 0; c < 4; c++)
        {
            int min = 255, max = 0;
            for (int i = 0; i < 16; i++)
            {
                int v = px[i * 4 + c];
                if (v < min) min = v;
                if (v > max) max = v;
            }
            e0[c] = min;
            e1[c] = max;
        }
    }

    /// <summary>
    /// 候选 B：先求协方差主方向（power iteration），再把 16 个像素投影到这个轴上，
    /// 取投影的极小/极大作为两个端点。这样“亮↔透明”这种反相关方向不会被拆成
    /// 两个正交的包围盒极值（否则整块会褪成灰度）。
    /// </summary>
    private static void InitFromAxis(byte[] px, BlockScratch s, Span<double> e0, Span<double> e1)
    {
        Span<double> mean = s.Mean;
        Span<double> axis = s.Axis;

        ComputeAxis(px, mean, axis, s.Mat);

        double projMin = double.MaxValue, projMax = double.MinValue;
        for (int i = 0; i < 16; i++)
        {
            double proj =
                (px[i * 4] - mean[0]) * axis[0] +
                (px[i * 4 + 1] - mean[1]) * axis[1] +
                (px[i * 4 + 2] - mean[2]) * axis[2] +
                (px[i * 4 + 3] - mean[3]) * axis[3];
            if (proj < projMin) projMin = proj;
            if (proj > projMax) projMax = proj;
        }

        for (int c = 0; c < 4; c++)
        {
            e0[c] = Math.Clamp(mean[c] + axis[c] * projMin, 0, 255);
            e1[c] = Math.Clamp(mean[c] + axis[c] * projMax, 0, 255);
        }
    }

    /// <summary>均值 + 协方差主方向（全块等权）。全同色块退化为常量。</summary>
    private static void ComputeAxis(byte[] px, Span<double> mean, Span<double> axis, Span<double> m)
    {
        double sr = 0, sg = 0, sb = 0, sa = 0;
        for (int i = 0; i < 16; i++)
        {
            sr += px[i * 4];
            sg += px[i * 4 + 1];
            sb += px[i * 4 + 2];
            sa += px[i * 4 + 3];
        }

        mean[0] = sr / 16.0;
        mean[1] = sg / 16.0;
        mean[2] = sb / 16.0;
        mean[3] = sa / 16.0;

        for (int i = 0; i < 16; i++) m[i] = 0;

        for (int i = 0; i < 16; i++)
        {
            double dr = px[i * 4] - mean[0];
            double dg = px[i * 4 + 1] - mean[1];
            double db = px[i * 4 + 2] - mean[2];
            double da = px[i * 4 + 3] - mean[3];

            m[0] += dr * dr;
            m[1] += dr * dg;
            m[2] += dr * db;
            m[3] += dr * da;
            m[5] += dg * dg;
            m[6] += dg * db;
            m[7] += dg * da;
            m[10] += db * db;
            m[11] += db * da;
            m[15] += da * da;
        }

        m[4] = m[1]; m[8] = m[2]; m[12] = m[3];
        m[9] = m[6]; m[13] = m[7]; m[14] = m[11];

        axis[0] = axis[1] = axis[2] = axis[3] = 1.0;
        if (!Normalize(axis)) { axis[0] = axis[1] = axis[2] = axis[3] = 0; return; }

        for (int it = 0; it < PowerIterations; it++)
        {
            double y0 = m[0] * axis[0] + m[1] * axis[1] + m[2] * axis[2] + m[3] * axis[3];
            double y1 = m[4] * axis[0] + m[5] * axis[1] + m[6] * axis[2] + m[7] * axis[3];
            double y2 = m[8] * axis[0] + m[9] * axis[1] + m[10] * axis[2] + m[11] * axis[3];
            double y3 = m[12] * axis[0] + m[13] * axis[1] + m[14] * axis[2] + m[15] * axis[3];

            axis[0] = y0; axis[1] = y1; axis[2] = y2; axis[3] = y3;
            if (!Normalize(axis)) { axis[0] = axis[1] = axis[2] = axis[3] = 0; return; }
        }
    }

    private static bool Normalize(Span<double> v)
    {
        double n = Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2] + v[3] * v[3]);
        if (n < 1e-12) return false;
        v[0] /= n; v[1] /= n; v[2] /= n; v[3] /= n;
        return true;
    }

    /// <summary>
    /// 从“7bit + p-bit”约束反推最近的 8bit 值：先取最近整数，再在 ±1 里挑
    /// 满足目标奇偶的那个，最后夹到 [0,255] 并保持奇偶。
    /// </summary>
    private static int Quantize(double v, int parity)
    {
        int r = (int)Math.Round(v);

        if ((r & 1) != parity)
        {
            double dLow = v - (r - 1);
            double dHigh = (r + 1) - v;
            r += dLow <= dHigh ? -1 : 1;
        }

        if (r < 0) r = parity;
        if (r > 255) r = 255 - (parity == 0 ? 1 : 0);
        return r;
    }

    /// <summary>索引选择：RGBA 四通道等权的平方误差。</summary>
    private static double ComputeIndices(byte[] px, Span<double> e0, Span<double> e1,
                                         Span<int> idx, Span<double> cand)
    {
        for (int k = 0; k < 16; k++)
        {
            int weight = Weights[k];
            int inv = 64 - weight;
            for (int c = 0; c < 4; c++)
                cand[k * 4 + c] = (e0[c] * inv + e1[c] * weight) * (1.0 / 64.0);
        }

        double total = 0;
        for (int i = 0; i < 16; i++)
        {
            double r = px[i * 4], g = px[i * 4 + 1], b = px[i * 4 + 2], a = px[i * 4 + 3];

            int best = 0;
            double bestError = double.MaxValue;

            for (int j = 0; j < 16; j++)
            {
                double dr = cand[j * 4] - r;
                double dg = cand[j * 4 + 1] - g;
                double db = cand[j * 4 + 2] - b;
                double da = cand[j * 4 + 3] - a;
                double error = dr * dr + dg * dg + db * db + da * da;
                if (error < bestError)
                {
                    bestError = error;
                    best = j;
                }
            }

            idx[i] = best;
            total += bestError;
        }

        return total;
    }

    /// <summary>最小二乘重拟合（等权）。返回端点是否还有变化。</summary>
    private static bool Refit(byte[] px, Span<int> idx, Span<double> e0, Span<double> e1, Span<double> t)
    {
        for (int i = 0; i < 16; i++) t[i] = Weights[idx[i]] / 64.0;

        bool changed = false;

        for (int c = 0; c < 4; c++)
        {
            double s11 = 0, s12 = 0, s22 = 0, b1 = 0, b2 = 0;
            for (int i = 0; i < 16; i++)
            {
                double ti = t[i];
                double u = 1 - ti;
                double v = px[i * 4 + c];
                s11 += u * u;
                s12 += u * ti;
                s22 += ti * ti;
                b1 += u * v;
                b2 += ti * v;
            }

            double det = s11 * s22 - s12 * s12;
            if (Math.Abs(det) < 1e-9) continue; // 索引全相同，保持原端点

            double a = Math.Clamp((b1 * s22 - b2 * s12) / det, 0, 255);
            double b = Math.Clamp((b2 * s11 - b1 * s12) / det, 0, 255);

            if (Math.Abs(a - e0[c]) > 1e-9 || Math.Abs(b - e1[c]) > 1e-9) changed = true;
            e0[c] = a;
            e1[c] = b;
        }

        return changed;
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
