// SPDX-License-Identifier: LicenseRef-MITNC-1.0
// Copyright (C) 2026 creeperfox987

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace DdsPacker;

/// <summary>
/// 第八代 BC7 编码器 V8（R3：分段预算 MoE + 无迭代协方差能量集中度 frob 判别；基于 V7 自包含改造）。
///
/// 架构（设计与验收报告见 docs/DdsPacker-编码器V8迭代报告.md，P0 冻结参数 θ_frob=0.5, θ_gain=0.8, MaxExperts=4）：
///   · 共享主干 = V7 模式 6（err6 ≤ 96 直接输出模式 6，p-bit/refit 不变）；
///   · 中残差段 96 &lt; err6 ≤ 4096：V7 原样双候选 {E0=(rot1,selBest), E1=(0,selBest)}（rot1==0 去重跳过第二次等价配置），不计算判别特征；
///   · 重残差段 err6 &gt; 4096：计算 frob = ΣC[a,b]²/(tr²+1)（协方差能量集中度，无幂迭代、单次除法）；
///     frob &lt; θ_frob 判为噪声只执行 E0；frob ≥ θ_frob 在预算 MaxExperts（含 E0）内按 [E2,E1,E3] 谓词去重追加专家；
///   · 组合器 = 固定槽序 E0→E1→E2→E3 的严格 &lt; WTA（双口径合规过滤），无合规候选回退模式 6。
///
/// 版本纪律与保证口径：
///   · 完全自包含，不调用 Bc7V7Encoder 内部实现；独立块缓存/统计；v1~v7 源码原样冻结；
///   · 唯一结构保证：采纳的模式 4 块在 W8Spec 与 W8Legacy 双口径下严格优于本块模式 6（同 A2）；
///   · 不保证逐块或任意图 PSNR 不劣于 v7/v4（整图 PSNR 与速度均为固定语料实测门）；
///   · float 路径跨 JIT/硬件不保证逐字节一致（跨环境确定性用 --encoder v3）；同机同 JIT 下缓存/冷热/串并行一致。
/// </summary>
internal static class Bc7V8Encoder
{
    // ---------------- 模式 6（与 v2 逐行一致） ----------------

    private static readonly int[] W16 = { 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 };

    private const int RemainingIterations = 2; // K3 系列（p-bit 单奇偶 / 精修轮数收紧）试验后均未采纳，保持 v5 原值
    private const double EarlyStopRatio = 0.005;
    private const double FlatBlockMse = 1.0;
    private const int PowerIterations = 12;

    // ---------------- 模式 4 ----------------

    /// <summary>2bit 索引的 4 级权重（对 W4[i] 与 W4[3-i] 关于 64 对称，锚点翻转等价）。</summary>
    private static readonly int[] W4 = { 0, 21, 43, 64 };

    /// <summary>
    /// 3bit 索引的 8 级权重（官方规范表，37/46 对称）：BC7 官方规范（Microsoft BC7 文档 /
    /// Khronos DataFormat Spec Table）的 mode4 3bit 权重。V5 起拟合与主裁决均使用本表。
    /// </summary>
    private static readonly int[] W8Spec = { 0, 9, 18, 27, 37, 46, 55, 64 };

    /// <summary>
    /// 旧文档错误流传的 3bit 权重表（36/45 不对称，18+45=63、27+36=63）。V5 只用它做
    /// 兼容性次口径（要求写出块在该表口径下也严格不劣于模式 6），不参与拟合与最优选择。
    /// </summary>
    private static readonly int[] W8Legacy = { 0, 9, 18, 27, 36, 45, 55, 64 };

    // S2a：与 weights[k]/64f 逐位相同的 float 表（int→float 精确；/64f 仅指数平移）。
    private static float[] MakeWeightsF(int[] w)
    {
        var f = new float[w.Length];
        for (int i = 0; i < w.Length; i++) f[i] = w[i] / 64f;
        return f;
    }
    private static double[] MakeWeightsD(int[] w)
    {
        var d = new double[w.Length];
        for (int i = 0; i < w.Length; i++) d[i] = w[i] / 64.0;
        return d;
    }
    private static readonly float[] W16f = MakeWeightsF(W16);
    private static readonly float[] W4f = MakeWeightsF(W4);
    private static readonly float[] W8Specf = MakeWeightsF(W8Spec);
    private static readonly double[] W16d = MakeWeightsD(W16);
    private static readonly double[] W4d = MakeWeightsD(W4);
    private static readonly double[] W8Specd = MakeWeightsD(W8Spec);

    /// <summary>
    /// 模式 6 量化残差超过它才尝试模式 4（16px × 4 通道的平方误差总和）。
    /// 96 ≈ 单像素单通道 RMS 1.5 个色阶；按 oracle 归因，值得动用模式 4 的边缘/渐变块
    /// 都远高于此，而平坦/低误差块（绝大多数）完全不受影响。
    /// </summary>
    private const int Mode4TryThreshold = 96;

    // v6 的最终旋钮组合（均已按 V6 计划试验并过门槛，详见 DdsPacker-编码器V6迭代报告.md）：
    //   K0 零损失：删除模式 4 / 模式 6 的末次无效 refit；官方表/旧表双口径 SSE 合并为一趟解码；
    //   K1a 主旋钮：模式 4 候选 4 → 2（v3 式候选集 {(rot1, selBest), (0, selBest)}）；
    //   K1d 追加：err6 > 4096 的重残差块只保留 1 个候选 {(rot1, selBest)}（normal/noise 主导；opaque 0 块、cutout 1.7%）。
    // 模式 6 的 p-bit 奇偶仍双评（K3a 未启用），精修轮数仍 2（K3b/K3c 未采纳），触发门槛仍 96（K4 未启用）。
    /// <summary>
    /// 诊断统计（bench --stats 用）。只统计 V6 的 EncodeBlock 阶段，不影响输出。
    /// 按块行本地累加、行末一次性合并，避免并行下每块 Interlocked 争用扭曲测量。
    /// 阶段耗时用 Stopwatch.GetTimestamp 计时，未开启 TrackStats 时零开销。
    /// </summary>
    internal static bool TrackStats;

    private static long _statBlocks, _statGateHits, _statMode4Configs, _statMode4Adopted;
    private static long _statMode6Ticks, _statMode4Ticks, _statCompareTicks;
    private static long _statCacheHits;
    private static long _statIdx6Calls, _statRefit6Calls, _statRefit4Calls;
    private static long _statE0, _statE1, _statE2, _statE3;
    internal static long StatE0 => Interlocked.Read(ref _statE0);
    internal static long StatE1 => Interlocked.Read(ref _statE1);
    internal static long StatE2 => Interlocked.Read(ref _statE2);
    internal static long StatE3 => Interlocked.Read(ref _statE3);
    internal static long StatGateHits => Interlocked.Read(ref _statGateHits);
    internal static long StatMode4Configs => Interlocked.Read(ref _statMode4Configs);
    internal static int MaxExpertsConst => R3MaxExperts;
    internal static double ThetaFrobConst => R3ThetaFrob;

    /// <summary>err6 分位数直方图的简单形式：err6 大于各阈值的未命中块数（K4 门槛选值用）。</summary>
    private static readonly int[] Err6AboveThresholds = { 96, 128, 160, 192, 256, 384, 512, 1024, 4096, 16384 };
    private static readonly long[] _statErr6Above = new long[Err6AboveThresholds.Length];

    private struct BlockStats
    {
        public long Blocks, GateHits, Mode4Configs, Mode4Adopted;
        public long Mode6Ticks, Mode4Ticks, CompareTicks;
        public long CacheHits;
        public long E0, E1, E2, E3;
    }

    internal static void ResetStats()
    {
        Interlocked.Exchange(ref _statBlocks, 0);
        Interlocked.Exchange(ref _statGateHits, 0);
        Interlocked.Exchange(ref _statMode4Configs, 0);
        Interlocked.Exchange(ref _statMode4Adopted, 0);
        Interlocked.Exchange(ref _statMode6Ticks, 0);
        Interlocked.Exchange(ref _statMode4Ticks, 0);
        Interlocked.Exchange(ref _statCompareTicks, 0);
        Interlocked.Exchange(ref _statCacheHits, 0);
        Interlocked.Exchange(ref _statIdx6Calls, 0);
        Interlocked.Exchange(ref _statRefit6Calls, 0);
        Interlocked.Exchange(ref _statRefit4Calls, 0);
        Interlocked.Exchange(ref _statE0, 0);
        Interlocked.Exchange(ref _statE1, 0);
        Interlocked.Exchange(ref _statE2, 0);
        Interlocked.Exchange(ref _statE3, 0);
        for (int i = 0; i < _statErr6Above.Length; i++) Interlocked.Exchange(ref _statErr6Above[i], 0);
    }

    internal static string FormatStats(double totalSeconds)
    {
        long blocks = Interlocked.Read(ref _statBlocks);
        long gate = Interlocked.Read(ref _statGateHits);
        long cfg = Interlocked.Read(ref _statMode4Configs);
        long adopted = Interlocked.Read(ref _statMode4Adopted);
        long t6 = Interlocked.Read(ref _statMode6Ticks);
        long t4 = Interlocked.Read(ref _statMode4Ticks);
        long tc = Interlocked.Read(ref _statCompareTicks);
        long hits = Interlocked.Read(ref _statCacheHits);

        double totalMs = totalSeconds * 1000.0;
        double freq = Stopwatch.Frequency;
        double ms6 = t6 * 1000.0 / freq;
        double ms4 = t4 * 1000.0 / freq;
        double msc = tc * 1000.0 / freq;
        double cpuMs = ms6 + ms4 + msc;
        double Pct(double v) => cpuMs > 0 ? 100.0 * v / cpuMs : 0;

        // 口径：blocks 只统计缓存未命中、真正进入 EncodeBlock 的块（门槛/采纳的分母）；
        // 总块数 = blocks + hits，缓存命中率仍以总块数为分母。
        long totalBlocks = blocks + hits;
        long idx6 = Interlocked.Read(ref _statIdx6Calls);
        long refit6n = Interlocked.Read(ref _statRefit6Calls);
        long refit4n = Interlocked.Read(ref _statRefit4Calls);
        var hist = new System.Text.StringBuilder();
        for (int i = 0; i < Err6AboveThresholds.Length; i++)
        {
            if (i > 0) hist.Append("，");
            hist.Append($">{Err6AboveThresholds[i]}:{Interlocked.Read(ref _statErr6Above[i])}");
        }
        return $"总块数 {totalBlocks}，未命中块 {blocks}（门槛命中 {gate}，占未命中块 {(blocks > 0 ? 100.0 * gate / blocks : 0):F1}%），" +
               $"模式 4 配置尝试 {cfg}，采纳 {adopted}（占未命中块 {(blocks > 0 ? 100.0 * adopted / blocks : 0):F2}%），" +
               $"缓存命中 {hits}（占全部块 {(totalBlocks > 0 ? 100.0 * hits / totalBlocks : 0):F1}%）\n" +
               $"CPU 时间分布（仅未命中块；并行下各项之和大于墙钟）：模式 6 {ms6:F1}ms（{Pct(ms6):F0}%），" +
               $"模式 4 拟合 {ms4:F1}ms（{Pct(ms4):F0}%），双口径精确比较 {msc:F1}ms（{Pct(msc):F0}%）\n" +
               $"墙钟 {totalMs:F1}ms，并行度 {(totalMs > 0 ? cpuMs / totalMs : 0):F1}x\n" +
               $"确定性计数（仅未命中块）：模式 6 索引求解 {idx6} 次，模式 6 refit {refit6n} 次，模式 4 refit {refit4n} 次\n" +
               $"err6 大于各阈值的未命中块数：{hist}" +
               $"\nV8(R3) 专家激活（TrackStats）：E0={Interlocked.Read(ref _statE0)} E1={Interlocked.Read(ref _statE1)} E2={Interlocked.Read(ref _statE2)} E3={Interlocked.Read(ref _statE3)}";
    }

    // ---------------- 块级内容缓存 ----------------

    /// <summary>
    /// 块级内容缓存：BC7 编码是 4×4 块内容的纯函数（输入 64 字节像素 → 输出 16 字节块，
    /// 与图内位置、其他块无关），完全相同的块直接复用编码结果——画质零损失，纯无损提速。
    /// 立绘 / 图集的透明边、平涂区、重复细节命中率高；跨 mip 级与跨页面共享。
    /// 上限防内存膨胀（超过后不再新增，已缓存的仍命中）。
    /// </summary>
    private const int MaxBlockCacheEntries = 262144;
    internal static bool BlockCacheEnabled = true;

    /// <summary>测试钩子：强制逐行串行编码（selftest 校验并行/串行字节一致；默认 false）。</summary>
    internal static bool ForceSerial = false;

    private static readonly ConcurrentDictionary<BlockKey, byte[]> _blockCache = new();
    private static int _blockCacheCount;

    internal static void ClearBlockCache()
    {
        _blockCache.Clear();
        Interlocked.Exchange(ref _blockCacheCount, 0);
    }

    internal static long BlockCacheCount => Volatile.Read(ref _blockCacheCount);

    private readonly struct BlockKey : IEquatable<BlockKey>
    {
        private readonly ulong _a, _b, _c, _d, _e, _f, _g, _h;

        private BlockKey(ulong a, ulong b, ulong c, ulong d, ulong e, ulong f, ulong g, ulong h)
        {
            _a = a; _b = b; _c = c; _d = d; _e = e; _f = f; _g = g; _h = h;
        }

        public static BlockKey From(byte[] px) => new BlockKey(
            BitConverter.ToUInt64(px, 0), BitConverter.ToUInt64(px, 8),
            BitConverter.ToUInt64(px, 16), BitConverter.ToUInt64(px, 24),
            BitConverter.ToUInt64(px, 32), BitConverter.ToUInt64(px, 40),
            BitConverter.ToUInt64(px, 48), BitConverter.ToUInt64(px, 56));

        public bool Equals(BlockKey o) =>
            _a == o._a && _b == o._b && _c == o._c && _d == o._d &&
            _e == o._e && _f == o._f && _g == o._g && _h == o._h;

        public override bool Equals(object obj) => obj is BlockKey k && Equals(k);

        public override int GetHashCode()
        {
            ulong h = _a * 0x9E3779B97F4A7C15UL;
            h ^= _b; h *= 0x9E3779B97F4A7C15UL;
            h ^= _c; h *= 0x9E3779B97F4A7C15UL;
            h ^= _d; h *= 0x9E3779B97F4A7C15UL;
            h ^= _e; h *= 0x9E3779B97F4A7C15UL;
            h ^= _f; h *= 0x9E3779B97F4A7C15UL;
            h ^= _g; h *= 0x9E3779B97F4A7C15UL;
            h ^= _h;
            h ^= h >> 33; h *= 0xFF51AFD7ED558CCDUL; h ^= h >> 33;
            return (int)h;
        }
    }

    /// <summary>颜色端点第 k 个分量（0=R,1=G,2=B）应拟合的源通道。见类注释的 rotation 语义。</summary>
    private static readonly int[][] ColorSlotMap =
    {
        new[] { 0, 1, 2 },   // rotation 0：颜色槽拟合 R,G,B
        new[] { 3, 1, 2 },   // rotation 1（alpha↔R）：color.R 拟合源 A
        new[] { 0, 3, 2 },   // rotation 2（alpha↔G）：color.G 拟合源 A
        new[] { 0, 1, 3 },   // rotation 3（alpha↔B）：color.B 拟合源 A
    };

    private static int AlphaSlotSrc(int rotation) => rotation == 0 ? 3 : rotation - 1;

    // 语义已由黄金向量实证固化（selftest 场景 H）：
    //   · selector=0 → 颜色槽用 2bit 流（先写）、alpha 槽用 3bit 流；selector=1 → 互换角色，物理流顺序不变
    //   · rotation：alpha 槽驱动输出通道 0=A,1=R,2=G,3=B（RGB|A / AGB|R / RAB|G / RGA|B）

    public static byte[] Encode(byte[] rgba, int width, int height)
    {
        int blocksX = Math.Max(1, (width + 3) / 4);
        int blocksY = Math.Max(1, (height + 3) / 4);
        var output = new byte[blocksX * blocksY * 16];

        void EncodeRow(int by)
        {
            var pixels = new byte[16 * 4];
            var scratch = new BlockScratch();
            BlockStats st = default;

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

                int dstOffset = (by * blocksX + bx) * 16;

                bool cached = false;
                BlockKey key = default;
                byte[] hit = null;
                if (BlockCacheEnabled)
                {
                    key = BlockKey.From(pixels);
                    cached = _blockCache.TryGetValue(key, out hit);
                }

                if (cached)
                {
                    if (TrackStats) st.CacheHits++;
                    Buffer.BlockCopy(hit, 0, output, dstOffset, 16);
                    continue;
                }

                if (TrackStats) st.Blocks++; // 仅未命中块；门槛/采纳率以它为分母
                EncodeBlock(pixels, output, dstOffset, scratch, ref st);

                if (BlockCacheEnabled)
                {
                    var block = new byte[16];
                    Buffer.BlockCopy(output, dstOffset, block, 0, 16);
                    if (Volatile.Read(ref _blockCacheCount) < MaxBlockCacheEntries && _blockCache.TryAdd(key, block))
                        Interlocked.Increment(ref _blockCacheCount);
                }
            }

            if (TrackStats)
            {
                Interlocked.Add(ref _statBlocks, st.Blocks);
                Interlocked.Add(ref _statGateHits, st.GateHits);
                Interlocked.Add(ref _statMode4Configs, st.Mode4Configs);
                Interlocked.Add(ref _statMode4Adopted, st.Mode4Adopted);
                Interlocked.Add(ref _statMode6Ticks, st.Mode6Ticks);
                Interlocked.Add(ref _statMode4Ticks, st.Mode4Ticks);
                Interlocked.Add(ref _statCompareTicks, st.CompareTicks);
                Interlocked.Add(ref _statCacheHits, st.CacheHits);
                Interlocked.Add(ref _statIdx6Calls, scratch.Idx6Calls);
                Interlocked.Add(ref _statRefit6Calls, scratch.Refit6Calls);
                Interlocked.Add(ref _statRefit4Calls, scratch.Refit4Calls);
                Interlocked.Add(ref _statE0, st.E0);
                Interlocked.Add(ref _statE1, st.E1);
                Interlocked.Add(ref _statE2, st.E2);
                Interlocked.Add(ref _statE3, st.E3);
            }
        }

        // 块与块完全独立 → 按块行并行，输出偏移互不相交，结果与串行逐块一致（确定性保留）。
        // 小图不值得并行调度开销（<256 块走串行）。
        if (!ForceSerial && blocksX * blocksY >= 256)
            System.Threading.Tasks.Parallel.For(0, blocksY, EncodeRow);
        else
            for (int by = 0; by < blocksY; by++) EncodeRow(by);

        return output;
    }

    private sealed class BlockScratch
    {
        // 模式 6 用（与 v2 相同）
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
        public readonly double[] PA0 = new double[4];
        public readonly double[] PA1 = new double[4];
        public readonly double[] PB0 = new double[4];
        public readonly double[] PB1 = new double[4];
        public readonly byte[] Block6 = new byte[16];
        public readonly byte[] Block4Best = new byte[16];
        // R3 frob 协方差专用缓冲与专家池缓冲（编码期零堆分配）
        public readonly double[] FrobM = new double[4];
        public readonly double[] FrobC = new double[16];
        public readonly byte[][] PCand = { new byte[16], new byte[16], new byte[16], new byte[16] };
        public readonly double[] PSpec = new double[4];
        public readonly bool[] PFeas = new bool[4];
        public readonly bool[] PExec = new bool[4];
        public readonly int[] DoneR = new int[4];
        public readonly int[] DoneS = new int[4];

        // 模式 4 用
        public readonly double[] CE0 = new double[3];
        public readonly double[] CE1 = new double[3];
        public readonly double[] CBest0 = new double[3];
        public readonly double[] CBest1 = new double[3];
        public readonly double[] ACand = new double[8];
        public readonly int[] CIdx = new int[16];
        public readonly int[] AIdx = new int[16];
        public readonly int[] CIdxQ = new int[16];
        public readonly int[] AIdxQ = new int[16];
        public readonly double[] CT = new double[16];
        public readonly byte[] Block4 = new byte[16];
        public readonly double[] Var = new double[4];

        // S2c：每块/每候选复用的像素向量缓存（填满后只在 Encode 内使用；每次入口重填）。
        public readonly Vector4[] PxMode6 = new Vector4[16];
        public readonly Vector4[] PxColor = new Vector4[16];
        public readonly float[] PAlpha = new float[16];

        // 确定性计数（仅 TrackStats 时递增；每行独立，行末合并）
        public long Idx6Calls, Refit6Calls, Refit4Calls;
    }

    // R3 用户批准并经 P0 预研冻结的参数（冻结 JSON SHA-256 df79746891ca1776c0281016ce9598bd72c612a90ec1aba590bfd42e29d45a93）
    private const double R3ThetaFrob = 0.5;
    private const double R3ThetaGain = 0.8;
    private const int R3MaxExperts = 4;
    private static readonly int[] R3Order = { 2, 1, 3 };

    private static double ComputeFrob4x4(byte[] px, BlockScratch s)
    {
        for (int c = 0; c < 4; c++)
        {
            double sum = 0;
            for (int k = 0; k < 16; k++) sum += px[k * 4 + c];
            s.FrobM[c] = sum * (1.0 / 16.0);
        }
        for (int a = 0; a < 4; a++)
        {
            for (int b = a; b < 4; b++)
            {
                double cs = 0;
                for (int k = 0; k < 16; k++) cs += (px[k * 4 + a] - s.FrobM[a]) * (px[k * 4 + b] - s.FrobM[b]);
                double v = cs * (1.0 / 16.0);
                s.FrobC[a * 4 + b] = v;
                s.FrobC[b * 4 + a] = v;
            }
        }
        double tr = 0;
        for (int c = 0; c < 4; c++) tr += s.FrobC[c * 4 + c];
        double fro = 0;
        for (int i = 0; i < 16; i++) fro += s.FrobC[i] * s.FrobC[i];
        return fro / (tr * tr + 1.0);
    }

    public static double ComputeFrobForTest(byte[] px) => ComputeFrob4x4(px, new BlockScratch());

    internal static double MeasureBlock6ResidualForTest(byte[] px)
    {
        var s = new BlockScratch();
        return BuildMode6Block(px, s);
    }

    private static void SlotRC(int slot, int rot1, int selBest, out int r, out int s)
    {
        switch (slot)
        {
            case 1: r = 0; s = selBest; return;
            case 2: r = rot1; s = 1 - selBest; return;
            default: r = 0; s = 1 - selBest; return;
        }
    }

    private static void RunSlotV8(int slot, int rr, int ss, byte[] px, BlockScratch s, double exact6, ref BlockStats st)
    {
        long t0 = TrackStats ? Stopwatch.GetTimestamp() : 0;
        EncodeMode4(px, s, rr, ss, s.PCand[slot]);
        long t1 = TrackStats ? Stopwatch.GetTimestamp() : 0;
        MeasureDecodedErrorSpecAndLegacy(px, s.PCand[slot], out double eSpec, out double eLegacy);
        long t2 = TrackStats ? Stopwatch.GetTimestamp() : 0;
        s.PSpec[slot] = eSpec;
        s.PFeas[slot] = (eSpec < exact6 && eLegacy < exact6);
        s.PExec[slot] = true;
        if (TrackStats)
        {
            st.Mode4Configs++;
            st.Mode4Ticks += t1 - t0;
            st.CompareTicks += t2 - t1;
            if (slot == 0) st.E0++; else if (slot == 1) st.E1++; else if (slot == 2) st.E2++; else st.E3++;
        }
    }

    private static void EncodeBlock(byte[] px, byte[] dst, int dstOffset, BlockScratch s, ref BlockStats st)
    {
        long tStart = TrackStats ? Stopwatch.GetTimestamp() : 0;
        double err6 = BuildMode6Block(px, s);
        if (TrackStats)
        {
            long tAfter6 = Stopwatch.GetTimestamp();
            st.Mode6Ticks += tAfter6 - tStart;
            for (int i = 0; i < Err6AboveThresholds.Length; i++)
                if (err6 > Err6AboveThresholds[i]) Interlocked.Increment(ref _statErr6Above[i]);
        }

        if (err6 <= Mode4TryThreshold)
        {
            Buffer.BlockCopy(s.Block6, 0, dst, dstOffset, 16);
            return;
        }

        if (TrackStats) st.GateHits++;
        int rot1 = PickRotation(px, s.Var);
        int selBest = PickSelector(s.Var, rot1);
        double exact6 = MeasureDecodedErrorSpec(px, s.Block6);
        for (int i = 0; i < 4; i++) { s.PExec[i] = false; s.PSpec[i] = double.MaxValue; s.PFeas[i] = false; }

        if (err6 <= 4096.0)
        {
            // 中残差段：V7 原样双候选（rot1==0 去重严格等价）
            RunSlotV8(0, rot1, selBest, px, s, exact6, ref st);
            if (rot1 != 0) RunSlotV8(1, 0, selBest, px, s, exact6, ref st);
        }
        else
        {
            // 重残差段：frob 判别后稀疏补专家
            double frob = ComputeFrob4x4(px, s);
            RunSlotV8(0, rot1, selBest, px, s, exact6, ref st);
            int doneCount = 1;
            s.DoneR[0] = rot1; s.DoneS[0] = selBest;
            if (frob >= R3ThetaFrob)
            {
                double r0 = s.PSpec[0] / (exact6 + 1.0);
                bool feas0 = s.PFeas[0];
                bool p2 = true;
                bool p1 = (r0 > R3ThetaGain) || !feas0;
                bool p3 = (!feas0) || (r0 > R3ThetaGain);
                for (int oi = 0; oi < 3; oi++)
                {
                    int sl = R3Order[oi];
                    bool want = sl == 2 ? p2 : (sl == 1 ? p1 : p3);
                    if (!want || doneCount >= R3MaxExperts) continue;
                    SlotRC(sl, rot1, selBest, out int rr, out int ss);
                    bool dup = false;
                    for (int di = 0; di < doneCount; di++)
                        if (s.DoneR[di] == rr && s.DoneS[di] == ss) { dup = true; break; }
                    if (dup) continue;
                    RunSlotV8(sl, rr, ss, px, s, exact6, ref st);
                    s.DoneR[doneCount] = rr; s.DoneS[doneCount] = ss;
                    doneCount++;
                }
            }
        }

        double bestSpec = double.MaxValue;
        int bestSlot = -1;
        for (int sl = 0; sl < 4; sl++)
            if (s.PExec[sl] && s.PFeas[sl] && s.PSpec[sl] < bestSpec) { bestSpec = s.PSpec[sl]; bestSlot = sl; }
        if (bestSlot >= 0)
        {
            if (TrackStats) st.Mode4Adopted++;
            Buffer.BlockCopy(s.PCand[bestSlot], 0, dst, dstOffset, 16);
            return;
        }
        Buffer.BlockCopy(s.Block6, 0, dst, dstOffset, 16);
    }

    /// <summary>
    /// 模式 6 全流程（包围盒/主轴初始化 → Probe → Finalize → 锚点交换 → 打包进 s.Block6），
    /// 返回量化后的估计误差（供门槛判断）。v4 把这个路径单独抽出来，供 2×2 模式 4 取舍与
    /// 自检钩子复用；算法与 v3 相同，但索引/重拟合/主轴为 float SIMD，输出不保证逐字节一致。
    /// </summary>
    private static double BuildMode6Block(byte[] px, BlockScratch s)
    {
        for (int i = 0; i < 16; i++)
            s.PxMode6[i] = new Vector4(px[i * 4], px[i * 4 + 1], px[i * 4 + 2], px[i * 4 + 3]);
        InitFromBoundingBox(px, s.E0, s.E1);
        double probeBox = Probe(px, s, s.E0, s.E1);
        for (int c = 0; c < 4; c++) { s.PA0[c] = s.E0[c]; s.PA1[c] = s.E1[c]; }

        double startErr;
        if (probeBox <= FlatBlockMse * 64.0)
        {
            startErr = probeBox;
        }
        else
        {
            InitFromAxis(px, s, s.E0, s.E1);
            double probeAxis = Probe(px, s, s.E0, s.E1);
            for (int c = 0; c < 4; c++) { s.PB0[c] = s.E0[c]; s.PB1[c] = s.E1[c]; }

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

        double err6 = FinalizeMode6(px, s, s.E0, s.E1, startErr, s.A0, s.A1, s.OutIdx);
        PackMode6Block(s, s.Block6);
        return err6;
    }
    // Phase 4（门槛块追加第三初始化候选）实测整图 PSNR 仅 +0.003 dB，低于 ≥+0.05 dB 门槛，已按规则回退。

    private static void PackMode6Block(BlockScratch s, byte[] dst)
    {
        Span<int> q0 = s.A0, q1 = s.A1, idx = s.OutIdx;
        if (idx[0] > 7)
        {
            for (int c = 0; c < 4; c++) (q0[c], q1[c]) = (q1[c], q0[c]);
            for (int i = 0; i < 16; i++) idx[i] = 15 - idx[i];
        }
        PackMode6Raw(q0, q1, idx, dst);
    }

    private static void PackMode6Raw(Span<int> q0, Span<int> q1, Span<int> idx, byte[] dst)
    {
        var w = new BitWriter128();
        w.Put(0x40, 7);
        for (int c = 0; c < 4; c++)
        {
            w.Put((uint)(q0[c] >> 1), 7);
            w.Put((uint)(q1[c] >> 1), 7);
        }
        w.Put((uint)(q0[0] & 1), 1);
        w.Put((uint)(q1[0] & 1), 1);
        w.Put((uint)(idx[0] & 7), 3);
        for (int i = 1; i < 16; i++) w.Put((uint)idx[i], 4);
        w.WriteTo(dst, 0);
    }

    /// <summary>测试钩子：只看模式 6 路径的结果块（selftest 校验模式 4 双口径门用）。</summary>
    internal static byte[] EncodeSingleBlockMode6(byte[] px)
    {
        var s = new BlockScratch();
        BuildMode6Block(px, s);
        return (byte[])s.Block6.Clone();
    }

    private static int PickRotation(byte[] px, double[] var)
    {
        for (int c = 0; c < 4; c++)
        {
            double sum = 0, sum2 = 0;
            for (int i = 0; i < 16; i++)
            {
                double v = px[i * 4 + c];
                sum += v; sum2 += v * v;
            }
            double mean = sum / 16.0;
            var[c] = sum2 / 16.0 - mean * mean;
        }

        int best = 0;
        for (int c = 1; c < 4; c++) if (var[c] > var[best]) best = c;
        return best == 3 ? 0 : best + 1; // 通道号 → rotation 值
    }

    /// <summary>
    /// selector 由方差直接决定，不再逐个试：方差更高的槽拿 3bit 细 schedule。
    /// 颜色槽（3 个通道）方差合计 ≥ alpha 槽方差 → 颜色用 3bit（selector=1）。
    /// </summary>
    private static int PickSelector(double[] var, int rotation)
    {
        int[] cSrc = ColorSlotMap[rotation];
        double colorVar = var[cSrc[0]] + var[cSrc[1]] + var[cSrc[2]];
        double alphaVar = var[AlphaSlotSrc(rotation)];
        return colorVar >= alphaVar ? 1 : 0;
    }

    /// <summary>
    /// 编码一个纯模式 4 块（指定 rotation / indexSelector），返回量化后的真实块误差。
    /// 颜色槽（3 通道共享一条 3D 线 + 一套索引）与 alpha 槽（1 通道一条线 + 一套索引）
    /// 各自独立做「算索引 ↔ 最小二乘」两轮，最后量化到 5bit/6bit 并按解码器端展开值重算索引。
    /// </summary>
    private static double EncodeMode4(byte[] px, BlockScratch s, int rotation, int indexSelector, byte[] dst16)
    {
        int aSrc = AlphaSlotSrc(rotation);
        int[] cSrc = ColorSlotMap[rotation];
        for (int i = 0; i < 16; i++)
        {
            s.PxColor[i] = new Vector4(px[i * 4 + cSrc[0]], px[i * 4 + cSrc[1]], px[i * 4 + cSrc[2]], 0f);
            s.PAlpha[i] = px[i * 4 + aSrc];
        }

        // 角色分配（语义已实证）：selector=0 → 颜色槽用 2bit 流、alpha 槽用 3bit 流；selector=1 互换
        bool colorIn2Bit = indexSelector == 0;
        int[] colorW = colorIn2Bit ? W4 : W8Spec;
        int colorBits = colorIn2Bit ? 2 : 3;
        int[] alphaW = colorIn2Bit ? W8Spec : W4;
        int alphaBits = colorIn2Bit ? 3 : 2;
        float[] colorWf = colorIn2Bit ? W4f : W8Specf;
        float[] alphaWf = colorIn2Bit ? W8Specf : W4f;
        double[] colorWd = colorIn2Bit ? W4d : W8Specd;
        double[] alphaWd = colorIn2Bit ? W8Specd : W4d;

        // ---- 初始端点：包围盒 ----
        for (int k = 0; k < 3; k++)
        {
            int ch = cSrc[k];
            int min = 255, max = 0;
            for (int i = 0; i < 16; i++)
            {
                int v = px[i * 4 + ch];
                if (v < min) min = v;
                if (v > max) max = v;
            }
            s.CE0[k] = min; s.CE1[k] = max;
        }
        int aMin = 255, aMax = 0;
        for (int i = 0; i < 16; i++)
        {
            int v = px[i * 4 + aSrc];
            if (v < aMin) aMin = v;
            if (v > aMax) aMax = v;
        }
        double ae0 = aMin, ae1 = aMax;

        double cBestErr = double.MaxValue;
        for (int k = 0; k < 3; k++) { s.CBest0[k] = s.CE0[k]; s.CBest1[k] = s.CE1[k]; }
        double aBest0 = ae0, aBest1 = ae1;

        // ---- 「算索引 ↔ 重拟合」（保留最优） ----
        // K0：原实现 it=0/1 两轮，其中 it=1 末尾的 refit 结果从未被使用（死计算），删除后输出逐字节不变。
        for (int it = 0; it < 2; it++)
        {
            double cErr = ComputeColorIndices(px, s, cSrc, s.CE0, s.CE1, colorWf, s.CIdx);
            double aErr = ComputeAlphaIndices(px, s, aSrc, ae0, ae1, alphaWf, s.AIdx);
            double total = cErr + aErr;
            if (total < cBestErr)
            {
                cBestErr = total;
                for (int k = 0; k < 3; k++) { s.CBest0[k] = s.CE0[k]; s.CBest1[k] = s.CE1[k]; }
                aBest0 = ae0; aBest1 = ae1;
            }

            if (it == 1) break; // 末次 refit 的结果不被量化/打包使用（K0 删除死计算）
            if (TrackStats) s.Refit4Calls += 2;
            bool cChanged = RefitColor(px, s, cSrc, s.CIdx, colorWd, s.CE0, s.CE1);
            bool aChanged = RefitAlpha(px, s, aSrc, s.AIdx, alphaWd, ref ae0, ref ae1);
            if (!cChanged && !aChanged) break;
        }

        // ---- 量化：RGB 5bit、A 6bit（模式 4 无 p-bit） ----
        Span<int> q = stackalloc int[8]; // R0,G0,B0,R1,G1,B1
        for (int k = 0; k < 3; k++)
        {
            q[k] = QuantizeN(s.CBest0[k], 5);
            q[3 + k] = QuantizeN(s.CBest1[k], 5);
        }
        int qa0 = QuantizeN(aBest0, 6);
        int qa1 = QuantizeN(aBest1, 6);

        // 用解码器端的展开值重算两套索引 → 真实误差
        double r0 = Expand(q[0], 5), g0 = Expand(q[1], 5), b0 = Expand(q[2], 5);
        double r1 = Expand(q[3], 5), g1 = Expand(q[4], 5), b1 = Expand(q[5], 5);
        double ea0 = Expand(qa0, 6), ea1 = Expand(qa1, 6);

        double err = ComputeColorIndicesExpanded(px, s, cSrc, r0, g0, b0, r1, g1, b1, colorWf, s.CIdxQ);
        err += ComputeAlphaIndicesExpanded(px, s, aSrc, ea0, ea1, alphaWf, s.AIdxQ);

        // ---- 锚点修正：2bit 流锚点存 1bit（索引必须 <2），3bit 流锚点存 2bit（<4） ----
        // 2bit 权重表严格对称（W4[3-i]=64-W4[i]），交换端点+翻转索引严格等价；
        // 3bit 流的 W8 旧表不对称（官方 37/46 表对称、翻转严格等价），但最终采纳按写出字节的精确解码 SSE 裁决，
        // 不会因此选到比模式 6 更差的块。两条流端点独立，互不影响。
        int colorAnchorLimit = 1 << (colorBits - 1);   // 2bit→2, 3bit→4
        int alphaAnchorLimit = 1 << (alphaBits - 1);
        if (s.CIdxQ[0] >= colorAnchorLimit)
        {
            (q[0], q[3]) = (q[3], q[0]);
            (q[1], q[4]) = (q[4], q[1]);
            (q[2], q[5]) = (q[5], q[2]);
            int max = (1 << colorBits) - 1;
            for (int i = 0; i < 16; i++) s.CIdxQ[i] = max - s.CIdxQ[i];
        }
        if (s.AIdxQ[0] >= alphaAnchorLimit)
        {
            (qa0, qa1) = (qa1, qa0);
            int max = (1 << alphaBits) - 1;
            for (int i = 0; i < 16; i++) s.AIdxQ[i] = max - s.AIdxQ[i];
        }

        // ---- 打包（LSB-first；端点按通道成对，已实证） ----
        var w = new BitWriter128();
        w.Put(0x10, 5);            // mode 4
        w.Put((uint)rotation, 2);
        w.Put((uint)indexSelector, 1);
        w.Put((uint)q[0], 5);      // R0
        w.Put((uint)q[3], 5);      // R1
        w.Put((uint)q[1], 5);      // G0
        w.Put((uint)q[4], 5);      // G1
        w.Put((uint)q[2], 5);      // B0
        w.Put((uint)q[5], 5);      // B1
        w.Put((uint)qa0, 6);       // A0
        w.Put((uint)qa1, 6);       // A1

        // 两条物理流顺序固定：先 2bit 宽流、后 3bit 宽流；selector 只决定角色归属
        if (colorIn2Bit)
        {
            WriteIdxStream(ref w, s.CIdxQ, 2);
            WriteIdxStream(ref w, s.AIdxQ, 3);
        }
        else
        {
            WriteIdxStream(ref w, s.AIdxQ, 2);
            WriteIdxStream(ref w, s.CIdxQ, 3);
        }
        w.WriteTo(dst16, 0);

        if (LastBlock4Debug != null)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append($"q=[{q[0]},{q[1]},{q[2]}|{q[3]},{q[4]},{q[5]}] qa=[{qa0},{qa1}] ");
            sb.Append($"CIdxQ=[{string.Join(',', s.CIdxQ.Take(4))}...] ");
            sb.Append($"AIdxQ=[{string.Join(',', s.AIdxQ.Take(4))}...] hex={Convert.ToHexString(dst16)}");
            LastBlock4Debug = sb.ToString();
        }

        return err;
    }

    /// <summary>写一条索引流：锚点存 bits-1 位，其余 15 个 texel 各存 bits 位。</summary>
    private static void WriteIdxStream(ref BitWriter128 w, int[] idx, int bits)
    {
        int anchorBits = bits - 1;
        int anchorMask = (1 << anchorBits) - 1;
        w.Put((uint)(idx[0] & anchorMask), anchorBits);
        for (int i = 1; i < 16; i++) w.Put((uint)idx[i], bits);
    }

    /// <summary>测试钩子：强制用指定 rotation/indexSelector 编码单个 4x4 块（selftest 语义钉死用）。</summary>
    internal static string LastBlock4Debug;

    internal static byte[] EncodeSingleBlockMode4(byte[] px, int rotation, int indexSelector)
    {
        var s = new BlockScratch();
        var dst = new byte[16];
        EncodeMode4(px, s, rotation, indexSelector, dst);
        return dst;
    }

    // ---------------- 模式 4 的索引计算与重拟合 ----------------

    // v4 的 SIMD/float 索引内核。float 与 double 在边界情况下的舍入会带来个别块的取舍差异
    // （画质影响为噪声级），因此 v4 的验收按统计口径（总 SSE / 显著劣化块比例）而不是逐字节一致。
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PickWeightVec(Vector4 p, Vector4 e0v, Vector4 diff, float a, float[] wf, ReadOnlySpan<Vector4> colors, out float bestError)
    {
        int n = wf.Length;
        if (a < 1e-6f)
        {
            var d0 = e0v - p;
            bestError = Vector4.Dot(d0, d0);
            return 0;
        }
        float t = Vector4.Dot(diff, p - e0v) / a;
        int jLo = 0, jHi = n;
        while (jLo < jHi) { int mid = (jLo + jHi) >> 1; if (wf[mid] < t) jLo = mid + 1; else jHi = mid; }
        int j = jLo;
        int lo = j <= 0 ? 0 : j - 1;
        int hi = j >= n ? n - 1 : j;
        var dLo = colors[lo] - p;
        float eLo = Vector4.Dot(dLo, dLo);
        if (hi == lo) { bestError = eLo; return lo; }
        var dHi = colors[hi] - p;
        float eHi = Vector4.Dot(dHi, dHi);
        if (eHi < eLo) { bestError = eHi; return hi; }
        bestError = eLo;
        return lo;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PickWeightScalar(float p, float e0, float diff, float a, float[] wf, ReadOnlySpan<float> colors, out float bestError)
    {
        int n = wf.Length;
        if (a < 1e-6f)
        {
            float d0 = e0 - p;
            bestError = d0 * d0;
            return 0;
        }
        float t = diff * (p - e0) / a;
        int jLo = 0, jHi = n;
        while (jLo < jHi) { int mid = (jLo + jHi) >> 1; if (wf[mid] < t) jLo = mid + 1; else jHi = mid; }
        int j = jLo;
        int lo = j <= 0 ? 0 : j - 1;
        int hi = j >= n ? n - 1 : j;
        float dLo = colors[lo] - p;
        float eLo = dLo * dLo;
        if (hi == lo) { bestError = eLo; return lo; }
        float dHi = colors[hi] - p;
        float eHi = dHi * dHi;
        if (eHi < eLo) { bestError = eHi; return hi; }
        bestError = eLo;
        return lo;
    }

    private static double ComputeColorIndices(byte[] px, BlockScratch s, int[] cSrc,
        double[] e0, double[] e1, float[] wf, int[] idx)
    {
        var e0v = new Vector4((float)e0[0], (float)e0[1], (float)e0[2], 0f);
        var e1v = new Vector4((float)e1[0], (float)e1[1], (float)e1[2], 0f);
        var diff = e1v - e0v;
        float a = Vector4.Dot(diff, diff);
        Span<Vector4> colors = stackalloc Vector4[wf.Length];
        for (int k = 0; k < wf.Length; k++) colors[k] = e0v + diff * wf[k];
        double total = 0;
        for (int i = 0; i < 16; i++)
        {
            var p = s.PxColor[i];
            idx[i] = PickWeightVec(p, e0v, diff, a, wf, colors, out float bestError);
            total += bestError;
        }
        return total;
    }

    private static double ComputeAlphaIndices(byte[] px, BlockScratch s, int aSrc,
        double e0, double e1, float[] wf, int[] idx)
    {
        float f0 = (float)e0;
        float diff = (float)(e1 - e0);
        float a = diff * diff;
        Span<float> colors = stackalloc float[wf.Length];
        for (int k = 0; k < wf.Length; k++) colors[k] = f0 + diff * wf[k];
        double total = 0;
        for (int i = 0; i < 16; i++)
        {
            float p = s.PAlpha[i];
            idx[i] = PickWeightScalar(p, f0, diff, a, wf, colors, out float bestError);
            total += bestError;
        }
        return total;
    }

    /// <summary>与 ComputeColorIndices 相同，但端点是量化后展开的固定值（不做重拟合）。</summary>
    private static double ComputeColorIndicesExpanded(byte[] px, BlockScratch s, int[] cSrc,
        double r0, double g0, double b0, double r1, double g1, double b1, float[] wf, int[] idx)
    {
        var e0v = new Vector4((float)r0, (float)g0, (float)b0, 0f);
        var e1v = new Vector4((float)r1, (float)g1, (float)b1, 0f);
        var diff = e1v - e0v;
        float a = Vector4.Dot(diff, diff);
        Span<Vector4> colors = stackalloc Vector4[wf.Length];
        for (int k = 0; k < wf.Length; k++) colors[k] = e0v + diff * wf[k];
        double total = 0;
        for (int i = 0; i < 16; i++)
        {
            var p = s.PxColor[i];
            idx[i] = PickWeightVec(p, e0v, diff, a, wf, colors, out float bestError);
            total += bestError;
        }
        return total;
    }

    private static double ComputeAlphaIndicesExpanded(byte[] px, BlockScratch s, int aSrc,
        double ea0, double ea1, float[] wf, int[] idx)
    {
        float f0 = (float)ea0;
        float diff = (float)(ea1 - ea0);
        float a = diff * diff;
        Span<float> colors = stackalloc float[wf.Length];
        for (int k = 0; k < wf.Length; k++) colors[k] = f0 + diff * wf[k];
        double total = 0;
        for (int i = 0; i < 16; i++)
        {
            float p = s.PAlpha[i];
            idx[i] = PickWeightScalar(p, f0, diff, a, wf, colors, out float bestError);
            total += bestError;
        }
        return total;
    }

    private static bool RefitColor(byte[] px, BlockScratch s, int[] cSrc, int[] idx, double[] wd,
        double[] e0, double[] e1)
    {
        Vector4 b1 = Vector4.Zero, b2 = Vector4.Zero;
        double s11 = 0, s12 = 0, s22 = 0;
        for (int i = 0; i < 16; i++)
        {
            double t = wd[idx[i]];
            s.CT[i] = t;
            double u = 1 - t;
            float tf = (float)t, uf = (float)u;
            var pv = s.PxColor[i];
            b1 += pv * uf;
            b2 += pv * tf;
            s11 += u * u; s12 += u * t; s22 += t * t;
        }

        bool changed = false;
        double det = s11 * s22 - s12 * s12;
        if (Math.Abs(det) < 1e-9) return false;
        for (int k = 0; k < 3; k++)
        {
            double b1k = Comp(b1, k), b2k = Comp(b2, k);
            double a = Math.Clamp((b1k * s22 - b2k * s12) / det, 0, 255);
            double bb = Math.Clamp((b2k * s11 - b1k * s12) / det, 0, 255);
            if (Math.Abs(a - e0[k]) > 1e-9 || Math.Abs(bb - e1[k]) > 1e-9) changed = true;
            e0[k] = a; e1[k] = bb;
        }
        return changed;
    }

    private static bool RefitAlpha(byte[] px, BlockScratch s, int aSrc, int[] idx, double[] wd,
        ref double e0, ref double e1)
    {
        double s11 = 0, s12 = 0, s22 = 0, b1 = 0, b2 = 0;
        for (int i = 0; i < 16; i++)
        {
            double t = wd[idx[i]], u = 1 - t, v = s.PAlpha[i];
            s11 += u * u; s12 += u * t; s22 += t * t;
            b1 += u * v; b2 += t * v;
        }
        double det = s11 * s22 - s12 * s12;
        if (Math.Abs(det) < 1e-9) return false;

        double a = Math.Clamp((b1 * s22 - b2 * s12) / det, 0, 255);
        double bb = Math.Clamp((b2 * s11 - b1 * s12) / det, 0, 255);
        bool changed = Math.Abs(a - e0) > 1e-9 || Math.Abs(bb - e1) > 1e-9;
        e0 = a; e1 = bb;
        return changed;
    }

    /// <summary>量化到 n bit（无 p-bit 约束，比模式 6 简单：就近取整 + 夹取）。</summary>
    private static int QuantizeN(double v, int bits)
    {
        int levels = (1 << bits) - 1;
        int q = (int)Math.Round(v / 255.0 * levels);
        return Math.Clamp(q, 0, levels);
    }

    /// <summary>解码器端的位复制展开（unorm）：5bit→8bit、6bit→8bit。</summary>
    private static double Expand(int q, int bits)
    {
        int shifted = bits == 5 ? (q << 3) | (q >> 2) : (q << 2) | (q >> 4);
        return shifted;
    }

    // ---------------- 模式 6 的私有实现（v2 原样复制） ----------------

    private static double Probe(byte[] px, BlockScratch s, Span<double> e0, Span<double> e1)
    {
        if (TrackStats) s.Idx6Calls++;
        double err = ComputeIndices6(s.PxMode6, e0, e1, s.Idx, s.Cand);
        if (TrackStats) s.Refit6Calls++;
        Refit6(s.PxMode6, s.Idx, e0, e1, s.T);
        return err;
    }

    private static double FinalizeMode6(byte[] px, BlockScratch s, Span<double> e0, Span<double> e1, double startErr,
                                        Span<int> outQ0, Span<int> outQ1, Span<int> outIdx)
    {
        const int iterations = RemainingIterations;
        Span<int> idx = s.Idx;
        Span<double> cand = s.Cand;
        Span<double> bestE0 = s.BestE0, bestE1 = s.BestE1;

        double bestErr = startErr;
        for (int c = 0; c < 4; c++) { bestE0[c] = e0[c]; bestE1[c] = e1[c]; }

        double prev = startErr;
        for (int it = 0; it < iterations; it++)
        {
            if (TrackStats) s.Idx6Calls++;
            double err = ComputeIndices6(s.PxMode6, e0, e1, idx, cand);
            if (err < bestErr)
            {
                bestErr = err;
                for (int c = 0; c < 4; c++) { bestE0[c] = e0[c]; bestE1[c] = e1[c]; }
            }
            if (err > prev * (1 - EarlyStopRatio)) break;
            prev = err;
            if (it == iterations - 1) break; // K0：末次 refit 的结果未被下一轮使用（死计算）
            if (TrackStats) s.Refit6Calls++;
            if (!Refit6(s.PxMode6, idx, e0, e1, s.T)) break;
        }

        Span<double> f0 = s.F0, f1 = s.F1;
        Span<int> q0 = s.Q0, q1 = s.Q1;

        double qErr = double.MaxValue;
        for (int p = 0; p < 2; p++)
        {
            for (int c = 0; c < 4; c++)
            {
                q0[c] = Quantize6(bestE0[c], p);
                q1[c] = Quantize6(bestE1[c], p);
                f0[c] = q0[c];
                f1[c] = q1[c];
            }
            if (TrackStats) s.Idx6Calls++;
            double err = ComputeIndices6(s.PxMode6, f0, f1, idx, cand);
            if (err < qErr)
            {
                qErr = err;
                for (int c = 0; c < 4; c++) { outQ0[c] = q0[c]; outQ1[c] = q1[c]; }
                for (int i = 0; i < 16; i++) outIdx[i] = idx[i];
            }
        }
        return qErr;
    }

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

    private static void ComputeAxis(byte[] px, Span<double> mean, Span<double> axis, Span<double> m)
    {
        double sr = 0, sg = 0, sb = 0, sa = 0;
        for (int i = 0; i < 16; i++)
        {
            sr += px[i * 4]; sg += px[i * 4 + 1]; sb += px[i * 4 + 2]; sa += px[i * 4 + 3];
        }
        mean[0] = sr / 16.0; mean[1] = sg / 16.0; mean[2] = sb / 16.0; mean[3] = sa / 16.0;

        var meanv = new Vector4((float)mean[0], (float)mean[1], (float)mean[2], (float)mean[3]);
        Vector4 r0 = Vector4.Zero, r1 = Vector4.Zero, r2 = Vector4.Zero, r3 = Vector4.Zero;
        for (int i = 0; i < 16; i++)
        {
            var v = new Vector4(px[i * 4], px[i * 4 + 1], px[i * 4 + 2], px[i * 4 + 3]) - meanv;
            r0 += v * v.X;
            r1 += v * v.Y;
            r2 += v * v.Z;
            r3 += v * v.W;
        }
        m[0] = r0.X; m[1] = r0.Y; m[2] = r0.Z; m[3] = r0.W;
        m[4] = r1.X; m[5] = r1.Y; m[6] = r1.Z; m[7] = r1.W;
        m[8] = r2.X; m[9] = r2.Y; m[10] = r2.Z; m[11] = r2.W;
        m[12] = r3.X; m[13] = r3.Y; m[14] = r3.Z; m[15] = r3.W;

        var row0 = new Vector4((float)m[0], (float)m[1], (float)m[2], (float)m[3]);
        var row1 = new Vector4((float)m[4], (float)m[5], (float)m[6], (float)m[7]);
        var row2 = new Vector4((float)m[8], (float)m[9], (float)m[10], (float)m[11]);
        var row3 = new Vector4((float)m[12], (float)m[13], (float)m[14], (float)m[15]);

        var ax = new Vector4(1f, 1f, 1f, 1f);
        if (!Normalize(ref ax)) { axis[0] = axis[1] = axis[2] = axis[3] = 0; return; }
        for (int it = 0; it < PowerIterations; it++)
        {
            var y = new Vector4(
                Vector4.Dot(row0, ax),
                Vector4.Dot(row1, ax),
                Vector4.Dot(row2, ax),
                Vector4.Dot(row3, ax));
            ax = y;
            if (!Normalize(ref ax)) { axis[0] = axis[1] = axis[2] = axis[3] = 0; return; }
        }
        axis[0] = ax.X; axis[1] = ax.Y; axis[2] = ax.Z; axis[3] = ax.W;
    }

    private static float Comp(Vector4 v, int i) => i == 0 ? v.X : i == 1 ? v.Y : i == 2 ? v.Z : v.W;

    private static bool Normalize(ref Vector4 v)
    {
        float n = v.Length();
        if (n < 1e-6f) return false;
        v /= n;
        return true;
    }

    private static int Quantize6(double v, int parity)
    {
        int r = (int)Math.Round(v);
        if ((r & 1) != parity)
        {
            double dLow = v - (r - 1), dHigh = (r + 1) - v;
            r += dLow <= dHigh ? -1 : 1;
        }
        if (r < 0) r = parity;
        if (r > 255) r = 255 - (parity == 0 ? 1 : 0);
        return r;
    }

    private static double ComputeIndices6(Vector4[] pixels, Span<double> e0, Span<double> e1,
                                           Span<int> idx, Span<double> cand)
    {
        _ = cand;
        var e0v = new Vector4((float)e0[0], (float)e0[1], (float)e0[2], (float)e0[3]);
        var e1v = new Vector4((float)e1[0], (float)e1[1], (float)e1[2], (float)e1[3]);
        var diff = e1v - e0v;
        float a = Vector4.Dot(diff, diff);
        Span<Vector4> colors = stackalloc Vector4[16];
        for (int k = 0; k < 16; k++) colors[k] = e0v + diff * W16f[k];
        double total = 0;
        for (int i = 0; i < 16; i++)
        {
            var p = pixels[i];
            idx[i] = PickWeightVec(p, e0v, diff, a, W16f, colors, out float bestError);
            total += bestError;
        }
        return total;
    }

    private static bool Refit6(Vector4[] pixels, Span<int> idx, Span<double> e0, Span<double> e1, Span<double> t)
    {
        Vector4 b1 = Vector4.Zero, b2 = Vector4.Zero;
        double s11 = 0, s12 = 0, s22 = 0;
        for (int i = 0; i < 16; i++)
        {
            double ti = W16d[idx[i]];
            t[i] = ti;
            double u = 1 - ti;
            float tf = (float)ti, uf = (float)u;
            var pv = pixels[i];
            b1 += pv * uf;
            b2 += pv * tf;
            s11 += u * u; s12 += u * ti; s22 += ti * ti;
        }
        double det = s11 * s22 - s12 * s12;
        if (Math.Abs(det) < 1e-9) return false;
        bool changed = false;
        for (int c = 0; c < 4; c++)
        {
            double b1c = Comp(b1, c), b2c = Comp(b2, c);
            double a = Math.Clamp((b1c * s22 - b2c * s12) / det, 0, 255);
            double bb = Math.Clamp((b2c * s11 - b1c * s12) / det, 0, 255);
            if (Math.Abs(a - e0[c]) > 1e-9 || Math.Abs(bb - e1[c]) > 1e-9) changed = true;
            e0[c] = a; e1[c] = bb;
        }
        return changed;
    }

    // ---------------- 解码器口径的误差复算（模式 4 / 6 / 7） ----------------

    /// <summary>BC7 官方规范（Microsoft BC7 文档 / Khronos DataFormat Spec）的 3bit 权重口径 SSE。</summary>
    internal static double MeasureDecodedErrorSpec(byte[] px, byte[] block)
        => MeasureDecodedError(px, block, W8Spec);

    /// <summary>旧文档错误表的 3bit 权重口径 SSE（只作兼容性次口径；模式 6/7 不受影响）。</summary>
    internal static double MeasureDecodedErrorLegacy(byte[] px, byte[] block)
        => MeasureDecodedError(px, block, W8Legacy);

    /// <summary>
    /// v6 K0：官方表与旧表两种口径的 SSE 合并为一趟解码（模式 4 只有 3bit 宽流权重不同；
    /// 模式 6 两口径相同，只解一次）。数值与分别调用 MeasureDecodedErrorSpec/Legacy 完全一致。
    /// </summary>
    internal static void MeasureDecodedErrorSpecAndLegacy(byte[] px, byte[] block, out double spec, out double legacy)
    {
        int mode = FirstModeBit(block[0]);
        if (mode == 6)
        {
            double e = DecodedErrorMode6(px, block);
            spec = e;
            legacy = e;
            return;
        }
        if (mode == 4)
        {
            DecodedErrorMode4Dual(px, block, out spec, out legacy);
            return;
        }
        spec = MeasureDecodedError(px, block, W8Spec);
        legacy = MeasureDecodedError(px, block, W8Legacy);
    }

    private static void DecodedErrorMode4Dual(byte[] px, byte[] block, out double specTotal, out double legacyTotal)
    {
        int bit = 0;
        ReadBits(block, ref bit, 5); // mode
        int rotation = ReadBits(block, ref bit, 2);
        int selector = ReadBits(block, ref bit, 1);

        int r0 = ReadBits(block, ref bit, 5), r1 = ReadBits(block, ref bit, 5);
        int g0 = ReadBits(block, ref bit, 5), g1 = ReadBits(block, ref bit, 5);
        int b0 = ReadBits(block, ref bit, 5), b1 = ReadBits(block, ref bit, 5);
        int a0 = ReadBits(block, ref bit, 6), a1 = ReadBits(block, ref bit, 6);

        Span<int> idx2 = stackalloc int[16];
        Span<int> idx3 = stackalloc int[16];
        idx2[0] = ReadBits(block, ref bit, 1);
        for (int i = 1; i < 16; i++) idx2[i] = ReadBits(block, ref bit, 2);
        idx3[0] = ReadBits(block, ref bit, 2);
        for (int i = 1; i < 16; i++) idx3[i] = ReadBits(block, ref bit, 3);

        Span<int> colorIdx = selector == 0 ? idx2 : idx3;
        Span<int> alphaIdx = selector == 0 ? idx3 : idx2;
        int[] colorWSpec = selector == 0 ? W4 : W8Spec;
        int[] colorWLeg = selector == 0 ? W4 : W8Legacy;
        int[] alphaWSpec = selector == 0 ? W8Spec : W4;
        int[] alphaWLeg = selector == 0 ? W8Legacy : W4;

        int R0 = (r0 << 3) | (r0 >> 2), R1 = (r1 << 3) | (r1 >> 2);
        int G0 = (g0 << 3) | (g0 >> 2), G1 = (g1 << 3) | (g1 >> 2);
        int B0 = (b0 << 3) | (b0 >> 2), B1 = (b1 << 3) | (b1 >> 2);
        int A0 = (a0 << 2) | (a0 >> 4), A1 = (a1 << 2) | (a1 >> 4);

        double ts = 0, tl = 0;
        for (int i = 0; i < 16; i++)
        {
            // 官方表口径
            int wc = colorWSpec[colorIdx[i]], invc = 64 - wc;
            int wa = alphaWSpec[alphaIdx[i]], inva = 64 - wa;
            int crS = (R0 * invc + R1 * wc + 32) >> 6;
            int cgS = (G0 * invc + G1 * wc + 32) >> 6;
            int cbS = (B0 * invc + B1 * wc + 32) >> 6;
            int avS = (A0 * inva + A1 * wa + 32) >> 6;
            int s0, s1, s2, s3;
            switch (rotation)
            {
                case 1: s0 = avS; s1 = cgS; s2 = cbS; s3 = crS; break;
                case 2: s0 = crS; s1 = avS; s2 = cbS; s3 = cgS; break;
                case 3: s0 = crS; s1 = cgS; s2 = avS; s3 = cbS; break;
                default: s0 = crS; s1 = cgS; s2 = cbS; s3 = avS; break;
            }
            double d0 = s0 - px[i * 4], d1 = s1 - px[i * 4 + 1], d2 = s2 - px[i * 4 + 2], d3 = s3 - px[i * 4 + 3];
            ts += d0 * d0 + d1 * d1 + d2 * d2 + d3 * d3;

            // 旧表口径
            int wcL = colorWLeg[colorIdx[i]], invcL = 64 - wcL;
            int waL = alphaWLeg[alphaIdx[i]], invaL = 64 - waL;
            int crL = (R0 * invcL + R1 * wcL + 32) >> 6;
            int cgL = (G0 * invcL + G1 * wcL + 32) >> 6;
            int cbL = (B0 * invcL + B1 * wcL + 32) >> 6;
            int avL = (A0 * invaL + A1 * waL + 32) >> 6;
            int l0, l1, l2, l3;
            switch (rotation)
            {
                case 1: l0 = avL; l1 = cgL; l2 = cbL; l3 = crL; break;
                case 2: l0 = crL; l1 = avL; l2 = cbL; l3 = cgL; break;
                case 3: l0 = crL; l1 = cgL; l2 = avL; l3 = cbL; break;
                default: l0 = crL; l1 = cgL; l2 = cbL; l3 = avL; break;
            }
            double e0 = l0 - px[i * 4], e1 = l1 - px[i * 4 + 1], e2 = l2 - px[i * 4 + 2], e3 = l3 - px[i * 4 + 3];
            tl += e0 * e0 + e1 * e1 + e2 * e2 + e3 * e3;
        }
        specTotal = ts;
        legacyTotal = tl;
    }

    internal static double MeasureDecodedError(byte[] px, byte[] block, int[] w8)
    {
        int mode = FirstModeBit(block[0]);
        if (mode == 7) return DecodedErrorMode7(px, block);
        if (mode == 6) return DecodedErrorMode6(px, block);
        if (mode == 4) return DecodedErrorMode4(px, block, w8);
        throw new InvalidOperationException($"不是模式 4/6/7 的 BC7 块（首字节 0x{block[0]:X2}，模式位 {mode}）");
    }

    /// <summary>
    /// BC7 块模式 = 首字节最低置位的位置（0..7；无置位为 8）。注意：对模式 0-6，bit7 可能是端点数据位，
    /// 不能简单用 (b0 &amp; 0x80) 判断模式 7；模式 7 的首字节低 7 位必为 0。
    /// </summary>
    internal static int FirstModeBit(byte b0)
    {
        for (int m = 0; m < 8; m++) if (((b0 >> m) & 1) != 0) return m;
        return 8;
    }

    /// <summary>
    /// 按 BC7 规范整数解码一个模式 4/6/7 的 16 字节块，返回 16 个 RGBA texel（64 字节，raster 顺序）。
    /// 模式 4 固定用官方表（W8Spec）。其他模式（例如 oracle 输出）不支持，由调用方回退。
    /// </summary>
    internal static byte[] DecodeBlockSpec(byte[] block)
    {
        var rgba = new byte[64];
        int mode = FirstModeBit(block[0]);
        if (mode == 7) { DecodeMode7(block, rgba); return rgba; }
        if (mode == 6) { DecodeMode6(block, rgba); return rgba; }
        if (mode == 4) { DecodeMode4(block, rgba, W8Spec); return rgba; }
        throw new InvalidOperationException($"DecodeBlockSpec 只支持模式 4/6/7（首字节 0x{block[0]:X2}，模式位 {mode}）");
    }

    private static void DecodeMode6(byte[] block, byte[] rgba)
    {
        Span<int> e0 = stackalloc int[4];
        Span<int> e1 = stackalloc int[4];
        Span<int> idx = stackalloc int[16];
        int bit = 0;
        ReadBits(block, ref bit, 7); // mode
        for (int c = 0; c < 4; c++)
        {
            e0[c] = ReadBits(block, ref bit, 7);
            e1[c] = ReadBits(block, ref bit, 7);
        }
        int p0 = ReadBits(block, ref bit, 1);
        int p1 = ReadBits(block, ref bit, 1);
        for (int c = 0; c < 4; c++)
        {
            e0[c] = (e0[c] << 1) | p0;
            e1[c] = (e1[c] << 1) | p1;
        }
        idx[0] = ReadBits(block, ref bit, 3);
        for (int i = 1; i < 16; i++) idx[i] = ReadBits(block, ref bit, 4);

        for (int i = 0; i < 16; i++)
        {
            int w = W16[idx[i]], inv = 64 - w;
            for (int c = 0; c < 4; c++)
                rgba[i * 4 + c] = (byte)((e0[c] * inv + e1[c] * w + 32) >> 6);
        }
    }

    private static double DecodedErrorMode6(byte[] px, byte[] block)
    {
        Span<int> e0 = stackalloc int[4];
        Span<int> e1 = stackalloc int[4];
        Span<int> idx = stackalloc int[16];
        int bit = 0;
        ReadBits(block, ref bit, 7); // mode
        for (int c = 0; c < 4; c++)
        {
            e0[c] = ReadBits(block, ref bit, 7);
            e1[c] = ReadBits(block, ref bit, 7);
        }
        int p0 = ReadBits(block, ref bit, 1);
        int p1 = ReadBits(block, ref bit, 1);
        for (int c = 0; c < 4; c++)
        {
            e0[c] = (e0[c] << 1) | p0;
            e1[c] = (e1[c] << 1) | p1;
        }
        idx[0] = ReadBits(block, ref bit, 3);
        for (int i = 1; i < 16; i++) idx[i] = ReadBits(block, ref bit, 4);

        double total = 0;
        for (int i = 0; i < 16; i++)
        {
            int w = W16[idx[i]], inv = 64 - w;
            for (int c = 0; c < 4; c++)
            {
                int v = (e0[c] * inv + e1[c] * w + 32) >> 6;
                double d = v - px[i * 4 + c];
                total += d * d;
            }
        }
        return total;
    }

    private static void DecodeMode4(byte[] block, byte[] rgba, int[] w8)
    {
        int bit = 0;
        ReadBits(block, ref bit, 5); // mode
        int rotation = ReadBits(block, ref bit, 2);
        int selector = ReadBits(block, ref bit, 1);

        int r0 = ReadBits(block, ref bit, 5), r1 = ReadBits(block, ref bit, 5);
        int g0 = ReadBits(block, ref bit, 5), g1 = ReadBits(block, ref bit, 5);
        int b0 = ReadBits(block, ref bit, 5), b1 = ReadBits(block, ref bit, 5);
        int a0 = ReadBits(block, ref bit, 6), a1 = ReadBits(block, ref bit, 6);

        // 两条物理流固定：先 2bit（锚点 1bit + 15×2bit），后 3bit（锚点 2bit + 15×3bit）
        Span<int> idx2 = stackalloc int[16];
        Span<int> idx3 = stackalloc int[16];
        idx2[0] = ReadBits(block, ref bit, 1);
        for (int i = 1; i < 16; i++) idx2[i] = ReadBits(block, ref bit, 2);
        idx3[0] = ReadBits(block, ref bit, 2);
        for (int i = 1; i < 16; i++) idx3[i] = ReadBits(block, ref bit, 3);

        // selector=0 → 颜色用 2bit 流、alpha 用 3bit 流；selector=1 互换角色
        Span<int> colorIdx = selector == 0 ? idx2 : idx3;
        Span<int> alphaIdx = selector == 0 ? idx3 : idx2;
        int[] colorW = selector == 0 ? W4 : w8;
        int[] alphaW = selector == 0 ? w8 : W4;

        int R0 = (r0 << 3) | (r0 >> 2), R1 = (r1 << 3) | (r1 >> 2);
        int G0 = (g0 << 3) | (g0 >> 2), G1 = (g1 << 3) | (g1 >> 2);
        int B0 = (b0 << 3) | (b0 >> 2), B1 = (b1 << 3) | (b1 >> 2);
        int A0 = (a0 << 2) | (a0 >> 4), A1 = (a1 << 2) | (a1 >> 4);

        for (int i = 0; i < 16; i++)
        {
            int wc = colorW[colorIdx[i]], invc = 64 - wc;
            int wa = alphaW[alphaIdx[i]], inva = 64 - wa;
            int cr = (R0 * invc + R1 * wc + 32) >> 6;
            int cg = (G0 * invc + G1 * wc + 32) >> 6;
            int cb = (B0 * invc + B1 * wc + 32) >> 6;
            int av = (A0 * inva + A1 * wa + 32) >> 6;

            // rotation：alpha 槽的结果输出到被旋转的通道，颜色槽的 3 个分量填其余通道
            int o0, o1, o2, o3;
            switch (rotation)
            {
                case 1: o0 = av; o1 = cg; o2 = cb; o3 = cr; break;
                case 2: o0 = cr; o1 = av; o2 = cb; o3 = cg; break;
                case 3: o0 = cr; o1 = cg; o2 = av; o3 = cb; break;
                default: o0 = cr; o1 = cg; o2 = cb; o3 = av; break;
            }
            rgba[i * 4] = (byte)o0; rgba[i * 4 + 1] = (byte)o1;
            rgba[i * 4 + 2] = (byte)o2; rgba[i * 4 + 3] = (byte)o3;
        }
    }

    private static double DecodedErrorMode4(byte[] px, byte[] block, int[] w8)
    {
        int bit = 0;
        ReadBits(block, ref bit, 5); // mode
        int rotation = ReadBits(block, ref bit, 2);
        int selector = ReadBits(block, ref bit, 1);

        int r0 = ReadBits(block, ref bit, 5), r1 = ReadBits(block, ref bit, 5);
        int g0 = ReadBits(block, ref bit, 5), g1 = ReadBits(block, ref bit, 5);
        int b0 = ReadBits(block, ref bit, 5), b1 = ReadBits(block, ref bit, 5);
        int a0 = ReadBits(block, ref bit, 6), a1 = ReadBits(block, ref bit, 6);

        Span<int> idx2 = stackalloc int[16];
        Span<int> idx3 = stackalloc int[16];
        idx2[0] = ReadBits(block, ref bit, 1);
        for (int i = 1; i < 16; i++) idx2[i] = ReadBits(block, ref bit, 2);
        idx3[0] = ReadBits(block, ref bit, 2);
        for (int i = 1; i < 16; i++) idx3[i] = ReadBits(block, ref bit, 3);

        Span<int> colorIdx = selector == 0 ? idx2 : idx3;
        Span<int> alphaIdx = selector == 0 ? idx3 : idx2;
        int[] colorW = selector == 0 ? W4 : w8;
        int[] alphaW = selector == 0 ? w8 : W4;

        int R0 = (r0 << 3) | (r0 >> 2), R1 = (r1 << 3) | (r1 >> 2);
        int G0 = (g0 << 3) | (g0 >> 2), G1 = (g1 << 3) | (g1 >> 2);
        int B0 = (b0 << 3) | (b0 >> 2), B1 = (b1 << 3) | (b1 >> 2);
        int A0 = (a0 << 2) | (a0 >> 4), A1 = (a1 << 2) | (a1 >> 4);

        double total = 0;
        for (int i = 0; i < 16; i++)
        {
            int wc = colorW[colorIdx[i]], invc = 64 - wc;
            int wa = alphaW[alphaIdx[i]], inva = 64 - wa;
            int cr = (R0 * invc + R1 * wc + 32) >> 6;
            int cg = (G0 * invc + G1 * wc + 32) >> 6;
            int cb = (B0 * invc + B1 * wc + 32) >> 6;
            int av = (A0 * inva + A1 * wa + 32) >> 6;

            int o0, o1, o2, o3;
            switch (rotation)
            {
                case 1: o0 = av; o1 = cg; o2 = cb; o3 = cr; break;
                case 2: o0 = cr; o1 = av; o2 = cb; o3 = cg; break;
                case 3: o0 = cr; o1 = cg; o2 = av; o3 = cb; break;
                default: o0 = cr; o1 = cg; o2 = cb; o3 = av; break;
            }

            double d0 = o0 - px[i * 4], d1 = o1 - px[i * 4 + 1], d2 = o2 - px[i * 4 + 2], d3 = o3 - px[i * 4 + 3];
            total += d0 * d0 + d1 * d1 + d2 * d2 + d3 * d3;
        }
        return total;
    }

    // ---------------- 模式 7（2 subsets，5.5.5.5.1 endpoints，2bit indices，64 partitions） ----------------

    /// <summary>
    /// BC7 两子集分区表（64×16，官方规范；与 BCnEncoder 的 Subsets2PartitionTable 逐项核对）。
    /// 模式 7 的 6bit partition 索引即本表行号。
    /// </summary>
    private static readonly byte[][] Partition2 =
    {
        new byte[] { 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1 },
        new byte[] { 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1 },
        new byte[] { 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1 },
        new byte[] { 0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 1, 1, 1 },
        new byte[] { 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 1, 1 },
        new byte[] { 0, 0, 1, 1, 0, 1, 1, 1, 0, 1, 1, 1, 1, 1, 1, 1 },
        new byte[] { 0, 0, 0, 1, 0, 0, 1, 1, 0, 1, 1, 1, 1, 1, 1, 1 },
        new byte[] { 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 1, 1, 0, 1, 1, 1 },
        new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 1, 1 },
        new byte[] { 0, 0, 1, 1, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1 },
        new byte[] { 0, 0, 0, 0, 0, 0, 0, 1, 0, 1, 1, 1, 1, 1, 1, 1 },
        new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 1, 1, 1 },
        new byte[] { 0, 0, 0, 1, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1 },
        new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1 },
        new byte[] { 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1 },
        new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1 },
        new byte[] { 0, 0, 0, 0, 1, 0, 0, 0, 1, 1, 1, 0, 1, 1, 1, 1 },
        new byte[] { 0, 1, 1, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0 },
        new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 1, 1, 0 },
        new byte[] { 0, 1, 1, 1, 0, 0, 1, 1, 0, 0, 0, 1, 0, 0, 0, 0 },
        new byte[] { 0, 0, 1, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0 },
        new byte[] { 0, 0, 0, 0, 1, 0, 0, 0, 1, 1, 0, 0, 1, 1, 1, 0 },
        new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 1, 0, 0 },
        new byte[] { 0, 1, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 0, 1 },
        new byte[] { 0, 0, 1, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0 },
        new byte[] { 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 1, 0, 0 },
        new byte[] { 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0 },
        new byte[] { 0, 0, 1, 1, 0, 1, 1, 0, 0, 1, 1, 0, 1, 1, 0, 0 },
        new byte[] { 0, 0, 0, 1, 0, 1, 1, 1, 1, 1, 1, 0, 1, 0, 0, 0 },
        new byte[] { 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0 },
        new byte[] { 0, 1, 1, 1, 0, 0, 0, 1, 1, 0, 0, 0, 1, 1, 1, 0 },
        new byte[] { 0, 0, 1, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 1, 0, 0 },
        new byte[] { 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1 },
        new byte[] { 0, 0, 0, 0, 1, 1, 1, 1, 0, 0, 0, 0, 1, 1, 1, 1 },
        new byte[] { 0, 1, 0, 1, 1, 0, 1, 0, 0, 1, 0, 1, 1, 0, 1, 0 },
        new byte[] { 0, 0, 1, 1, 0, 0, 1, 1, 1, 1, 0, 0, 1, 1, 0, 0 },
        new byte[] { 0, 0, 1, 1, 1, 1, 0, 0, 0, 0, 1, 1, 1, 1, 0, 0 },
        new byte[] { 0, 1, 0, 1, 0, 1, 0, 1, 1, 0, 1, 0, 1, 0, 1, 0 },
        new byte[] { 0, 1, 1, 0, 1, 0, 0, 1, 0, 1, 1, 0, 1, 0, 0, 1 },
        new byte[] { 0, 1, 0, 1, 1, 0, 1, 0, 1, 0, 1, 0, 0, 1, 0, 1 },
        new byte[] { 0, 1, 1, 1, 0, 0, 1, 1, 1, 1, 0, 0, 1, 1, 1, 0 },
        new byte[] { 0, 0, 0, 1, 0, 0, 1, 1, 1, 1, 0, 0, 1, 0, 0, 0 },
        new byte[] { 0, 0, 1, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1, 1, 0, 0 },
        new byte[] { 0, 0, 1, 1, 1, 0, 1, 1, 1, 1, 0, 1, 1, 1, 0, 0 },
        new byte[] { 0, 1, 1, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0, 1, 1, 0 },
        new byte[] { 0, 0, 1, 1, 1, 1, 0, 0, 1, 1, 0, 0, 0, 0, 1, 1 },
        new byte[] { 0, 1, 1, 0, 0, 1, 1, 0, 1, 0, 0, 1, 1, 0, 0, 1 },
        new byte[] { 0, 0, 0, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 0, 0, 0 },
        new byte[] { 0, 1, 0, 0, 1, 1, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 },
        new byte[] { 0, 0, 1, 0, 0, 1, 1, 1, 0, 0, 1, 0, 0, 0, 0, 0 },
        new byte[] { 0, 0, 0, 0, 0, 0, 1, 0, 0, 1, 1, 1, 0, 0, 1, 0 },
        new byte[] { 0, 0, 0, 0, 0, 1, 0, 0, 1, 1, 1, 0, 0, 1, 0, 0 },
        new byte[] { 0, 1, 1, 0, 1, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1, 1 },
        new byte[] { 0, 0, 1, 1, 0, 1, 1, 0, 1, 1, 0, 0, 1, 0, 0, 1 },
        new byte[] { 0, 1, 1, 0, 0, 0, 1, 1, 1, 0, 0, 1, 1, 1, 0, 0 },
        new byte[] { 0, 0, 1, 1, 1, 0, 0, 1, 1, 1, 0, 0, 0, 1, 1, 0 },
        new byte[] { 0, 1, 1, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 0, 0, 1 },
        new byte[] { 0, 1, 1, 0, 0, 0, 1, 1, 0, 0, 1, 1, 1, 0, 0, 1 },
        new byte[] { 0, 1, 1, 1, 1, 1, 1, 0, 1, 0, 0, 0, 0, 0, 0, 1 },
        new byte[] { 0, 0, 0, 1, 1, 0, 0, 0, 1, 1, 1, 0, 0, 1, 1, 1 },
        new byte[] { 0, 0, 0, 0, 1, 1, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1 },
        new byte[] { 0, 0, 1, 1, 0, 0, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0 },
        new byte[] { 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 1, 0, 1, 1, 1, 0 },
        new byte[] { 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 1, 1, 0, 1, 1, 1 },
    };

    /// <summary>
    /// BC7 两子集第二子集的锚点 texel 下标（官方规范锚点表；子集 0 的锚点恒为 texel 0）。
    /// 注意：锚点并不是“该子集的第一个成员”，必须按官方锚点表；锚点的索引流只存 1 bit（&lt;2）。
    /// </summary>
    private static readonly byte[] Anchor2 =
    {
        15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,
        15, 2, 8, 2, 2, 8, 8, 15, 2, 8, 2, 2, 8, 8, 2, 2,
        15, 15, 6, 8, 2, 8, 15, 15, 2, 8, 2, 2, 2, 15, 15, 6,
        6, 2, 6, 8, 15, 15, 2, 2, 15, 15, 15, 15, 15, 2, 2, 15
    };

    internal static byte Anchor2Of(int partition) => Anchor2[partition];
    internal static int Partition2Member(int partition, int texel) => Partition2[partition][texel];

    private static void DecodeMode7(byte[] block, byte[] rgba)
    {
        int bit = 0;
        ReadBits(block, ref bit, 8);            // mode 7 = 0x80
        int partition = ReadBits(block, ref bit, 6);
        Span<int> e = stackalloc int[16];        // endpoint*4 + channel（R0..R3,G0..G3,B0..B3,A0..A3）
        for (int ch = 0; ch < 4; ch++)
            for (int ep = 0; ep < 4; ep++)
                e[ep * 4 + ch] = ReadBits(block, ref bit, 5);
        Span<int> p = stackalloc int[4];
        for (int ep = 0; ep < 4; ep++) p[ep] = ReadBits(block, ref bit, 1);
        for (int ep = 0; ep < 4; ep++)
            for (int ch = 0; ch < 4; ch++)
            {
                int raw6 = (e[ep * 4 + ch] << 1) | p[ep];
                e[ep * 4 + ch] = (raw6 << 2) | (raw6 >> 4); // 6bit → 8bit bit replication
            }

        Span<int> idx = stackalloc int[16];
        int anchor = Anchor2[partition];
        for (int i = 0; i < 16; i++)
            idx[i] = ReadBits(block, ref bit, (i == 0 || i == anchor) ? 1 : 2);

        for (int i = 0; i < 16; i++)
        {
            int subset = Partition2[partition][i];
            int a = subset * 2, b = a + 1;
            int w = W4[idx[i]], inv = 64 - w;
            for (int ch = 0; ch < 4; ch++)
                rgba[i * 4 + ch] = (byte)((e[a * 4 + ch] * inv + e[b * 4 + ch] * w + 32) >> 6);
        }
    }

    private static double DecodedErrorMode7(byte[] px, byte[] block)
    {
        int bit = 0;
        ReadBits(block, ref bit, 8);
        int partition = ReadBits(block, ref bit, 6);
        Span<int> e = stackalloc int[16];
        for (int ch = 0; ch < 4; ch++)
            for (int ep = 0; ep < 4; ep++)
                e[ep * 4 + ch] = ReadBits(block, ref bit, 5);
        Span<int> p = stackalloc int[4];
        for (int ep = 0; ep < 4; ep++) p[ep] = ReadBits(block, ref bit, 1);
        for (int ep = 0; ep < 4; ep++)
            for (int ch = 0; ch < 4; ch++)
            {
                int raw6 = (e[ep * 4 + ch] << 1) | p[ep];
                e[ep * 4 + ch] = (raw6 << 2) | (raw6 >> 4);
            }

        Span<int> idx = stackalloc int[16];
        int anchor = Anchor2[partition];
        for (int i = 0; i < 16; i++)
            idx[i] = ReadBits(block, ref bit, (i == 0 || i == anchor) ? 1 : 2);

        double total = 0;
        for (int i = 0; i < 16; i++)
        {
            int subset = Partition2[partition][i];
            int a = subset * 2, b = a + 1;
            int w = W4[idx[i]], inv = 64 - w;
            for (int ch = 0; ch < 4; ch++)
            {
                int v = (e[a * 4 + ch] * inv + e[b * 4 + ch] * w + 32) >> 6;
                double d = v - px[i * 4 + ch];
                total += d * d;
            }
        }
        return total;
    }

    private static int ReadBits(byte[] src, ref int bit, int count)
    {
        // 位窗口读取（count ≤ 8；本文件里最大 7bit 端点/4bit 索引）：
        // 一次装入所需的 1~2 个字节，再按位移切出，取代逐位判断循环。结果与原逐位实现完全等价。
        int bytePos = bit >> 3;
        int shift = bit & 7;
        int nbytes = (shift + count + 7) >> 3;
        ulong window = src[bytePos];
        if (nbytes > 1) window |= (ulong)src[bytePos + 1] << 8;
        if (nbytes > 2) window |= (ulong)src[bytePos + 2] << 16;
        int value = (int)((window >> shift) & ((1UL << count) - 1));
        bit += count;
        return value;
    }

    /// <summary>
    /// 128-bit LSB-first 批量位写入器（V7 S1）：把原逐 bit 的 WriteBits 循环改成位字段 OR 累加。
    /// 所有字段写完必须恰为 128 bit，再以小端覆盖写 16 字节；支持 count 1..7，其余抛异常。
    /// </summary>
    private struct BitWriter128
    {
        private ulong _lo, _hi;
        private int _bit;

        public void Put(uint value, int count)
        {
            if (count < 1 || count > 7) throw new ArgumentOutOfRangeException(nameof(count), "BitWriter128 仅支持 1..7 bit 字段");
            ulong m = (1UL << count) - 1;
            ulong v = ((ulong)value) & m; // 与旧逐 bit 实现一致：只取低 count 位
            int bit = _bit;
            if (bit + count <= 64)
            {
                _lo |= v << bit;
            }
            else if (bit >= 64)
            {
                _hi |= v << (bit - 64);
            }
            else
            {
                // 仅此处 64-bit 跨界；bit < 64 < bit+count，故 64-bit ∈ [1,6]，不会触发 C# 的移位计数取模。
                _lo |= v << bit;
                _hi |= v >> (64 - bit);
            }
            _bit = bit + count;
        }

        public void WriteTo(byte[] dst, int offset)
        {
            if (_bit != 128) throw new InvalidOperationException($"BitWriter128: 期望 128 bit，实际 {_bit}");
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(dst.AsSpan(offset, 8), _lo);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(dst.AsSpan(offset + 8, 8), _hi);
        }
    }

    /// <summary>自检/差分测试入口：把给定字段序列写入并返回 16 字节（必须恰好 128 bit）。</summary>
    internal static byte[] PackBitsForTest(uint[] values, int[] counts)
    {
        if (values.Length != counts.Length) throw new ArgumentException("values/counts 长度不一致");
        var w = new BitWriter128();
        for (int i = 0; i < values.Length; i++) w.Put(values[i], counts[i]);
        var dst = new byte[16];
        w.WriteTo(dst, 0);
        return dst;
    }
}
