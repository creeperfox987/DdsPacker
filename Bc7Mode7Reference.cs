using System;

namespace DdsPacker;

/// <summary>
/// 离线评估用的 mode 7 参考实现（只算误差/候选块，不进生产编码路径）。
/// 目标：按 V5 计划的 mode7-lite 候选策略给出“现实可实现”的逐块质量参考，
/// 用于反事实整图 PSNR 增益；不追求生产级速度与分配。
///
/// 候选策略：
///   · 64 个两子集分区按子集内 RGBA 方差和打分，取 top K（默认 4）；
///   · 每个子集用自身像素的包围盒初始化，2 轮「2bit 索引 ↔ 最小二乘重拟合」；
///   · 端点量化 5bit + 每端点 1 个 p-bit（2 轮坐标下降，每端点二选一）；
///   · 逐块按写出字节的规范整数解码 SSE 取最优，并在最终打包前做锚点交换+翻转。
/// 位布局/分区表/锚点表由 Bc7V5Encoder 的规范实现提供，产出块可用 BCnEncoder 交叉解码。
/// </summary>
internal static class Bc7Mode7Reference
{
    internal const int TopPartitions = 4;
    private static readonly int[] W2 = { 0, 21, 43, 64 };

    /// <summary>对一个 4x4 RGBA 块（64 字节）编码最优 mode7 候选；返回 16 字节块与规范口径 SSE。</summary>
    internal static byte[] EncodeBlock(byte[] px, out double sse)
    {
        // ---- 1) 64 个分区分组方差和打分，取 top K ----
        Span<double> score = stackalloc double[64];
        for (int p = 0; p < 64; p++)
        {
            double ss = 0;
            for (int sub = 0; sub < 2; sub++)
            {
                int n = 0; double sr = 0, sg = 0, sb = 0, sa = 0;
                for (int i = 0; i < 16; i++)
                    if (Bc7V5Encoder.Partition2Member(p, i) == sub)
                    {
                        n++; int o = i * 4;
                        sr += px[o]; sg += px[o + 1]; sb += px[o + 2]; sa += px[o + 3];
                    }
                if (n == 0) continue;
                double mr = sr / n, mg = sg / n, mb = sb / n, ma = sa / n;
                for (int i = 0; i < 16; i++)
                    if (Bc7V5Encoder.Partition2Member(p, i) == sub)
                    {
                        int o = i * 4;
                        double dr = px[o] - mr, dg = px[o + 1] - mg, db = px[o + 2] - mb, da = px[o + 3] - ma;
                        ss += dr * dr + dg * dg + db * db + da * da;
                    }
            }
            score[p] = ss;
        }
        Span<int> top = stackalloc int[TopPartitions];
        Span<bool> taken = stackalloc bool[64];
        for (int k = 0; k < TopPartitions; k++)
        {
            int best = -1;
            for (int p = 0; p < 64; p++)
                if (!taken[p] && (best < 0 || score[p] < score[best])) best = p; // 低方差和更好；平局取小 p
            top[k] = best; taken[best] = true;
        }

        double bestSse = double.MaxValue;
        byte[] bestBlock = null;

        for (int ti = 0; ti < TopPartitions; ti++)
        {
            int part = top[ti];
            var e = new double[16]; // endpoint*4+ch: ep0,ep1 为 subset0；ep2,ep3 为 subset1
            // ---- 2) 每个子集包围盒端点 ----
            for (int sub = 0; sub < 2; sub++)
            {
                int n = 0; int[] mn = { 255, 255, 255, 255 }, mx = { 0, 0, 0, 0 };
                for (int i = 0; i < 16; i++)
                    if (Bc7V5Encoder.Partition2Member(part, i) == sub)
                    {
                        n++;
                        for (int ch = 0; ch < 4; ch++)
                        {
                            int v = px[i * 4 + ch];
                            if (v < mn[ch]) mn[ch] = v;
                            if (v > mx[ch]) mx[ch] = v;
                        }
                    }
                for (int ch = 0; ch < 4; ch++)
                {
                    e[(sub * 2) * 4 + ch] = n == 0 ? 0 : mn[ch];
                    e[(sub * 2 + 1) * 4 + ch] = n == 0 ? 0 : mx[ch];
                }
            }

            var idx = new int[16];
            // ---- 3) 2 轮索引 ↔ 最小二乘 ----
            for (int it = 0; it < 2; it++)
            {
                ComputeIndices(px, part, e, idx);
                for (int sub = 0; sub < 2; sub++)
                {
                    double s11 = 0, s12 = 0, s22 = 0, b1r = 0, b2r = 0, b1g = 0, b2g = 0, b1b = 0, b2b = 0, b1a = 0, b2a = 0;
                    int n = 0;
                    for (int i = 0; i < 16; i++)
                    {
                        if (Bc7V5Encoder.Partition2Member(part, i) != sub) continue;
                        double t = W2[idx[i]] / 64.0, u = 1 - t; int o = i * 4;
                        s11 += u * u; s12 += u * t; s22 += t * t;
                        b1r += u * px[o]; b2r += t * px[o];
                        b1g += u * px[o + 1]; b2g += t * px[o + 1];
                        b1b += u * px[o + 2]; b2b += t * px[o + 2];
                        b1a += u * px[o + 3]; b2a += t * px[o + 3];
                        n++;
                    }
                    if (n == 0) continue;
                    double det = s11 * s22 - s12 * s12;
                    if (Math.Abs(det) < 1e-9) continue;
                    int ep0 = sub * 2, ep1 = ep0 + 1;
                    e[ep0 * 4] = Math.Clamp((b1r * s22 - b2r * s12) / det, 0, 255);
                    e[ep1 * 4] = Math.Clamp((b2r * s11 - b1r * s12) / det, 0, 255);
                    e[ep0 * 4 + 1] = Math.Clamp((b1g * s22 - b2g * s12) / det, 0, 255);
                    e[ep1 * 4 + 1] = Math.Clamp((b2g * s11 - b1g * s12) / det, 0, 255);
                    e[ep0 * 4 + 2] = Math.Clamp((b1b * s22 - b2b * s12) / det, 0, 255);
                    e[ep1 * 4 + 2] = Math.Clamp((b2b * s11 - b1b * s12) / det, 0, 255);
                    e[ep0 * 4 + 3] = Math.Clamp((b1a * s22 - b2a * s12) / det, 0, 255);
                    e[ep1 * 4 + 3] = Math.Clamp((b2a * s11 - b1a * s12) / det, 0, 255);
                }
            }

            // ---- 4) 5bit 量化 + p-bit 坐标下降 ----
            var raw = new int[16];
            for (int k = 0; k < 16; k++) raw[k] = Math.Clamp((int)Math.Round(e[k] / 255.0 * 31.0), 0, 31);
            var pbits = new int[4];
            double curSse = Evaluate(px, part, raw, pbits, idx);
            for (int sweep = 0; sweep < 2; sweep++)
            {
                bool changed = false;
                for (int ep = 0; ep < 4; ep++)
                {
                    int old = pbits[ep];
                    double s0 = Evaluate(px, part, raw, pbits, idx);
                    pbits[ep] = old ^ 1;
                    double s1 = Evaluate(px, part, raw, pbits, idx);
                    if (s1 < s0) { curSse = s1; changed = true; }
                    else pbits[ep] = old;
                }
                if (!changed) break;
            }
            curSse = Evaluate(px, part, raw, pbits, idx);

            // ---- 5) 锚点修正：锚点索引必须 <2；2bit 权重对称 → 交换端点+p-bit、翻转 3-i 严格等价 ----
            for (int sub = 0; sub < 2; sub++)
            {
                int anchor = sub == 0 ? 0 : Bc7V5Encoder.Anchor2Of(part);
                if (idx[anchor] < 2) continue;
                int ep0 = sub * 2, ep1 = ep0 + 1;
                for (int ch = 0; ch < 4; ch++) (raw[ep0 * 4 + ch], raw[ep1 * 4 + ch]) = (raw[ep1 * 4 + ch], raw[ep0 * 4 + ch]);
                (pbits[ep0], pbits[ep1]) = (pbits[ep1], pbits[ep0]);
                for (int i = 0; i < 16; i++)
                    if (Bc7V5Encoder.Partition2Member(part, i) == sub) idx[i] = 3 - idx[i];
            }

            byte[] block = Pack(part, raw, pbits, idx);
            double exact = Bc7V5Encoder.MeasureDecodedErrorSpec(px, block);
            if (exact < bestSse) { bestSse = exact; bestBlock = block; }
        }

        sse = bestSse;
        return bestBlock;
    }

    /// <summary>在给定端点（原始 5bit + p-bit）下，对两子集各自用 2bit 权重暴力选最近索引；返回 SSE。</summary>
    private static double Evaluate(byte[] px, int part, int[] raw, int[] pbits, int[] idx)
    {
        Span<int> ee = stackalloc int[16]; // endpoint*4+ch expanded 8bit
        for (int ep = 0; ep < 4; ep++)
            for (int ch = 0; ch < 4; ch++)
            {
                int raw6 = (raw[ep * 4 + ch] << 1) | pbits[ep];
                ee[ep * 4 + ch] = (raw6 << 2) | (raw6 >> 4);
            }
        double total = 0;
        for (int i = 0; i < 16; i++)
        {
            int sub = Bc7V5Encoder.Partition2Member(part, i);
            int a = sub * 2, b = a + 1;
            int bestW = 0; double bestE = double.MaxValue; int o = i * 4;
            for (int k = 0; k < 4; k++)
            {
                int w = W2[k], inv = 64 - w; double e2 = 0;
                for (int ch = 0; ch < 4; ch++)
                {
                    int v = (ee[a * 4 + ch] * inv + ee[b * 4 + ch] * w + 32) >> 6;
                    double d = v - px[o + ch];
                    e2 += d * d;
                }
                if (e2 < bestE) { bestE = e2; bestW = k; }
            }
            idx[i] = bestW; total += bestE;
        }
        return total;
    }

    private static void ComputeIndices(byte[] px, int part, double[] e, int[] idx)
    {
        Span<double> ee = stackalloc double[16];
        for (int k = 0; k < 16; k++) ee[k] = e[k];
        for (int i = 0; i < 16; i++)
        {
            int sub = Bc7V5Encoder.Partition2Member(part, i);
            int a = sub * 2, b = a + 1, o = i * 4;
            int bestW = 0; double bestE = double.MaxValue;
            for (int k = 0; k < 4; k++)
            {
                double w = W2[k] / 64.0, e2 = 0;
                for (int ch = 0; ch < 4; ch++)
                {
                    double v = ee[a * 4 + ch] * (1 - w) + ee[b * 4 + ch] * w;
                    double d = v - px[o + ch];
                    e2 += d * d;
                }
                if (e2 < bestE) { bestE = e2; bestW = k; }
            }
            idx[i] = bestW;
        }
    }

    private static byte[] Pack(int partition, int[] raw, int[] pbits, int[] idx)
    {
        byte[] dst = new byte[16];
        int bit = 0;
        void W(int v, int n) { for (int i = 0; i < n; i++) { if (((v >> i) & 1) != 0) dst[bit >> 3] |= (byte)(1 << (bit & 7)); bit++; } }
        W(0x80, 8);
        W(partition, 6);
        for (int ch = 0; ch < 4; ch++)
            for (int ep = 0; ep < 4; ep++) W(raw[ep * 4 + ch], 5);
        for (int ep = 0; ep < 4; ep++) W(pbits[ep], 1);
        int anchor = Bc7V5Encoder.Anchor2Of(partition);
        for (int i = 0; i < 16; i++) W(idx[i], (i == 0 || i == anchor) ? 1 : 2);
        if (bit != 128) throw new InvalidOperationException("mode7 参考块位预算错误: " + bit);
        return dst;
    }
}
