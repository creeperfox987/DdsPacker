using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using BCnEncoder.Decoder;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;

namespace DdsPacker;

/// <summary>
/// 编码器画质基准：同一张 PNG 分别用「v1 包围盒编码器 / v2 主方向编码器 /
/// （可选）BCnEncoder 全模式」编码，再用 BCnEncoder 的解码器解回来，
/// 逐像素跟源 PNG 比对，输出 PSNR、分通道 MAE、最大误差、分块 P95 和边缘块误差。
///
/// 存在的理由：verify --deep 只测 alpha 平均误差，测不出“整块褪色”这类局部塌陷；
/// 改编码器时必须有一个能看见局部分布的指标，否则等于闭眼调参。
///
/// --blocks 会额外给出：模式直方图、按 oracle 模式的分块误差归因、
/// 以及“只把某类块换成 oracle 后整图能到多少 dB”的反事实模拟。
/// 这套输出就是决定“要不要加某个 BC7 模式”的依据。
///
/// 用法：DdsPacker bench &lt;png&gt; [--with-best] [--blocks]
/// </summary>
internal static class Bench
{
    private sealed class Result
    {
        public string Key;
        public string Name;
        public double Seconds;
        public double PsnrRgba;
        public double PsnrRgb;
        public double MaeR, MaeG, MaeB, MaeA;
        public int MaxError;
        public double BlockP95;
        public double EdgeBlockError;
        public int EdgeBlocks;
        public double CompWhite, CompBlack;
        public int CompMax;

        // 分块明细（--blocks 用）
        public double[] BlockSq = Array.Empty<double>();   // 每块 RGBA 平方误差之和
        public double[] BlockAbs = Array.Empty<double>();  // 每块 RGBA 平均绝对误差
        public byte[] BlockMode = Array.Empty<byte>();     // 该块实际写入的 BC7 模式
        public byte[] BlockKind = Array.Empty<byte>();     // 0 全不透明 / 1 含透明+不透明 / 2 仅半透明 / 3 全透明
        public byte[] BlockBytes = Array.Empty<byte>();    // 编码器写出的原始块数据（--compare 用）
        public string StatsText;                           // 最快那一轮的编码统计（若该编码器提供）
        public double SpecPsnrRgba;                        // --spec：规范解码器口径 PSNR（不支持的 oracle 模式回退 BCn）
        public int SpecFallbackBlocks;
    }

    private const byte KindOpaque = 0;
    private const byte KindEdge = 1;
    private const byte KindSemi = 2;
    private const byte KindTransparent = 3;

    public static int Run(string[] args)
    {
        string input = null, atlasArg = null;
        bool withBest = false, showBlocks = false, showStats = false, noCache = false, compare = false;
        bool spec = false;
        bool mode7Ref = false;
        string oursKey = "v6";
        int cropAlpha = 0, repeat = 1;
        string pairArg = null;
        string compareTo = null;
        bool repeatSpecified = false;

        for (int ai = 0; ai < args.Length; ai++)
        {
            string arg = args[ai];
            if (arg is "--with-best" or "-b") withBest = true;
            else if (arg is "--blocks") showBlocks = true;
            else if (arg is "--stats") showStats = true;
            else if (arg is "--no-cache") noCache = true;
            else if (arg is "--compare") compare = true;
            else if (arg is "--compare-to")
            {
                if (ai + 1 >= args.Length || args[ai + 1] is not ("v2" or "v3" or "v4" or "v5" or "v6" or "v7" or "v8"))
                {
                    Console.WriteLine("--compare-to 只能是 v2|v3|v4|v5|v6|v7|v8");
                    return 1;
                }
                compareTo = args[++ai];
            }
            else if (arg is "--spec") spec = true;
            else if (arg is "--mode7-ref") mode7Ref = true;
            else if (arg is "--pair")
            {
                if (ai + 1 >= args.Length)
                {
                    Console.WriteLine("--pair 需要 A,B 形式的编码器对");
                    return 1;
                }
                string pv = args[ai + 1];
                string[] pp = pv.Split(',');
                if (pp.Length != 2 || string.IsNullOrWhiteSpace(pp[0]) || string.IsNullOrWhiteSpace(pp[1]) || pp[0] == pp[1])
                {
                    Console.WriteLine("--pair 参数格式应为 A,B（两个不同编码器，如 v4,v7 或 v6,v7）");
                    return 1;
                }
                pairArg = pv;
                ai++;
            }
            else if (arg is "--ours")
            {
                if (ai + 1 >= args.Length || args[ai + 1] is not ("v2" or "v3" or "v4" or "v5" or "v6" or "v7" or "v8"))
                {
                    Console.WriteLine("--ours 只能是 v2|v3|v4|v5|v6|v7|v8");
                    return 1;
                }
                oursKey = args[++ai];
            }
            else if (arg is "--crop-alpha")
            {
                if (ai + 1 >= args.Length || !int.TryParse(args[ai + 1], out cropAlpha) || cropAlpha <= 0)
                {
                    Console.WriteLine("--crop-alpha 需要一个正整数（裁切边长）");
                    return 1;
                }
                ai++;
            }
            else if (arg is "--repeat")
            {
                if (ai + 1 >= args.Length || !int.TryParse(args[ai + 1], out repeat) || repeat <= 0)
                {
                    Console.WriteLine("--repeat 需要一个正整数（重复测量次数）");
                    return 1;
                }
                repeatSpecified = true;
                ai++;
            }
            else if (arg is "--help" or "-h") { PrintUsage(); return 0; }
            else if (arg.StartsWith("-")) { Console.WriteLine($"未知参数: {arg}"); return 1; }
            else if (input == null) input = arg;
            else if (atlasArg == null && arg.EndsWith(".atlas", StringComparison.OrdinalIgnoreCase)) atlasArg = arg;
            else { Console.WriteLine($"多余参数: {arg}"); return 1; }
        }

        if (input == null)
        {
            PrintUsage();
            return 1;
        }

        if (!File.Exists(input))
        {
            Log.Error($"文件不存在: {input}");
            return 1;
        }

        RgbaImage image;
        try
        {
            image = PngCodec.Decode(input);
        }
        catch (Exception ex)
        {
            Log.Error($"PNG 解码失败: {ex.Message}");
            return 1;
        }

        int width = image.Width, height = image.Height;

        // 有 .atlas 就按 atlas 的 size 来（和 pack 的红线一致），否则用 PNG 自身尺寸
        string atlasPath = atlasArg ?? FindAtlas(input);
        if (atlasPath != null)
        {
            var page = FindPage(atlasPath, input);
            if (page != null && page.HasSize)
            {
                width = page.Width;
                height = page.Height;
                if (width != image.Width || height != image.Height)
                {
                    Log.Error($"PNG {image.Width}x{image.Height} 与 atlas {width}x{height} 不一致；" +
                              "bench 需要两者相同（先按 pack 的规则把图处理好）");
                    return 1;
                }
                Console.WriteLine($"atlas: {Path.GetFileName(atlasPath)} → {width}x{height}");
            }
        }

        if ((width & 3) != 0 || (height & 3) != 0)
        {
            Log.Error($"尺寸 {width}x{height} 不是 4 的倍数，块压缩无法安全比较");
            return 1;
        }

        if (cropAlpha > 0)
        {
            if ((cropAlpha & 3) != 0 || cropAlpha > width || cropAlpha > height)
            {
                Log.Error($"--crop-alpha 必须是 4 的倍数且不超过图像尺寸（{width}x{height}）");
                return 1;
            }
            image = CropMaxAlphaVariance(image, cropAlpha, out int cx, out int cy, out double cvar);
            width = cropAlpha;
            height = cropAlpha;
            Console.WriteLine($"裁切: {cropAlpha}x{cropAlpha} @ ({cx},{cy})，alpha 方差 {cvar:F1}");
        }

        if (pairArg != null)
        {
            if (pairArg is "v6,v7" or "v7,v6")
                return RunPair(image, width, height, noCache, repeatSpecified ? repeat : 8, string.Equals(pairArg, "v7,v6", StringComparison.Ordinal));
            var kv = pairArg.Split(',');
            return RunPairGeneric(image, width, height, kv[0], kv[1], noCache, repeatSpecified ? repeat : 8);
        }

        Console.WriteLine($"图像: {Path.GetFileName(input)}  {width}x{height}  RGBA");
        Console.WriteLine(new string('-', 96));

        // 编码器交替重复测量：手机/共享机器上单次计时噪声很大，--repeat N 会按编码器交替跑 N 轮、
        // 每个编码器取最短耗时（质量指标由最后一轮结果计算，确定性编码下各轮输出一致）。
        bool trackStats = showStats || showBlocks;
        var encoders = new List<(string key, string name, Func<byte[]> run, Action prep, Action cleanup, Func<double, string> stats)>
        {
            ("v1", "v1 包围盒", () => Bc7BoxEncoder.Encode(image.Pixels, width, height), null, null, null),
            ("v2", "v2 主方向", () => Bc7FastEncoder.Encode(image.Pixels, width, height), null, null, null),
            ("v3", "v3 模式6+4",
                () => Bc7MultiModeEncoder.Encode(image.Pixels, width, height),
                () =>
                {
                    Bc7MultiModeEncoder.ResetStats();
                    Bc7MultiModeEncoder.ClearBlockCache();
                    Bc7MultiModeEncoder.BlockCacheEnabled = !noCache;
                    Bc7MultiModeEncoder.TrackStats = trackStats;
                },
                () =>
                {
                    Bc7MultiModeEncoder.TrackStats = false;
                    Bc7MultiModeEncoder.BlockCacheEnabled = true;
                },
                (sec) => Bc7MultiModeEncoder.FormatStats(sec)),
            ("v4", "v4 平衡档",
                () => Bc7V4Encoder.Encode(image.Pixels, width, height),
                () =>
                {
                    Bc7V4Encoder.ResetStats();
                    Bc7V4Encoder.ClearBlockCache();
                    Bc7V4Encoder.BlockCacheEnabled = !noCache;
                    Bc7V4Encoder.TrackStats = trackStats;
                },
                () =>
                {
                    Bc7V4Encoder.TrackStats = false;
                    Bc7V4Encoder.BlockCacheEnabled = true;
                },
                (sec) => Bc7V4Encoder.FormatStats(sec)),
            ("v5", "v5 官方表",
                () => Bc7V5Encoder.Encode(image.Pixels, width, height),
                () =>
                {
                    Bc7V5Encoder.ResetStats();
                    Bc7V5Encoder.ClearBlockCache();
                    Bc7V5Encoder.BlockCacheEnabled = !noCache;
                    Bc7V5Encoder.TrackStats = trackStats;
                },
                () =>
                {
                    Bc7V5Encoder.TrackStats = false;
                    Bc7V5Encoder.BlockCacheEnabled = true;
                },
                (sec) => Bc7V5Encoder.FormatStats(sec)),
            ("v6", "v6 性价比档",
                () => Bc7V6Encoder.Encode(image.Pixels, width, height),
                () =>
                {
                    Bc7V6Encoder.ResetStats();
                    Bc7V6Encoder.ClearBlockCache();
                    Bc7V6Encoder.BlockCacheEnabled = !noCache;
                    Bc7V6Encoder.ForceSerial = false;
                    Bc7V6Encoder.TrackStats = trackStats;
                },
                () =>
                {
                    Bc7V6Encoder.TrackStats = false;
                    Bc7V6Encoder.BlockCacheEnabled = true;
                },
                (sec) => Bc7V6Encoder.FormatStats(sec)),
        };
        // v7/v8 只在显式请求时加入，默认 bench 矩阵仍为 v1~v6（保持历史可比性与默认耗时）。
        bool needV7 = oursKey is "v7" or "v8" || compareTo == "v7";
        bool needV8 = oursKey == "v8" || compareTo == "v8";
        if (needV7)
        {
            encoders.Add(("v7", "v7 等价加速档",
                () => Bc7V7Encoder.Encode(image.Pixels, width, height),
                () =>
                {
                    Bc7V7Encoder.ResetStats();
                    Bc7V7Encoder.ClearBlockCache();
                    Bc7V7Encoder.BlockCacheEnabled = !noCache;
                    Bc7V7Encoder.ForceSerial = false;
                    Bc7V7Encoder.TrackStats = trackStats;
                },
                () =>
                {
                    Bc7V7Encoder.TrackStats = false;
                    Bc7V7Encoder.BlockCacheEnabled = true;
                },
                (sec) => Bc7V7Encoder.FormatStats(sec)));
        }
        if (needV8)
        {
            encoders.Add(("v8", "v8 MoE专家档",
                () => Bc7V8Encoder.Encode(image.Pixels, width, height),
                () =>
                {
                    Bc7V8Encoder.ResetStats();
                    Bc7V8Encoder.ClearBlockCache();
                    Bc7V8Encoder.BlockCacheEnabled = !noCache;
                    Bc7V8Encoder.ForceSerial = false;
                    Bc7V8Encoder.TrackStats = trackStats;
                },
                () =>
                {
                    Bc7V8Encoder.TrackStats = false;
                    Bc7V8Encoder.BlockCacheEnabled = true;
                },
                (sec) => Bc7V8Encoder.FormatStats(sec)));
        }
        if (withBest)
        {
            encoders.Add(("best", "BCnEncoder best", () =>
            {
                var enc = new BcEncoder();
                enc.OutputOptions.Format = CompressionFormat.Bc7;
                enc.OutputOptions.Quality = CompressionQuality.BestQuality;
                enc.OutputOptions.GenerateMipMaps = false;
                return enc.EncodeToRawBytes(image.Pixels, width, height, PixelFormat.Rgba32, 0, out _, out _);
            }, null, null, null));
        }

        var bestSeconds = new double[encoders.Count];
        var outBlocks = new byte[encoders.Count][];
        var statsSnapshots = new string[encoders.Count];
        for (int i = 0; i < bestSeconds.Length; i++) bestSeconds[i] = double.MaxValue;
        for (int pass = 0; pass < repeat; pass++)
        {
            for (int i = 0; i < encoders.Count; i++)
            {
                encoders[i].prep?.Invoke();
                var sw = Stopwatch.StartNew();
                byte[] blocks = encoders[i].run();
                sw.Stop();
                double elapsed = sw.Elapsed.TotalSeconds;
                string snapshot = encoders[i].stats != null ? encoders[i].stats(elapsed) : null;
                encoders[i].cleanup?.Invoke();
                if (elapsed < bestSeconds[i])
                {
                    bestSeconds[i] = elapsed;
                    statsSnapshots[i] = snapshot; // 统计必须来自最快那一轮
                }
                outBlocks[i] = blocks;
            }
        }

        var results = new List<Result>();
        for (int i = 0; i < encoders.Count; i++)
        {
            var r = Score(encoders[i].key, encoders[i].name, bestSeconds[i], image, outBlocks[i], spec);
            r.StatsText = statsSnapshots[i];
            results.Add(r);
        }

        Console.WriteLine();
        Console.WriteLine($"{"编码器",-16}{"耗时(ms)",12}{"PSNR(RGBA)",12}{"PSNR(RGB)",12}{"最大误差",10}" +
                          $"{"MAE R/G/B/A",-22}{"合成MAE白/黑",-16}{"合成最大",10}{"边缘块误差",12}{"块P95",8}" +
                          (spec ? $"{"PSNR(规范)",12}" : ""));
        foreach (var r in results)
        {
            Console.WriteLine($"{r.Name,-16}{r.Seconds * 1000.0,11:F3}ms{r.PsnrRgba,11:F2}dB{r.PsnrRgb,11:F2}dB{r.MaxError,10}" +
                              $"{$"{r.MaeR:F2}/{r.MaeG:F2}/{r.MaeB:F2}/{r.MaeA:F2}",-22}" +
                              $"{$"{r.CompWhite:F2}/{r.CompBlack:F2}",-16}{r.CompMax,10}" +
                              $"{r.EdgeBlockError,12:F2}{r.BlockP95,8:F2}" +
                              (spec ? $"{r.SpecPsnrRgba,11:F2}dB" : ""));
        }
        foreach (var r in results)
        {
            string psR = r.PsnrRgba.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            string edR = r.EdgeBlockError.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            Console.WriteLine($"psnr_exact={r.Key}:{psR}");
            Console.WriteLine($"edge_exact={r.Key}:{edR}");
        }
        if (spec)
        {
            var fallback = results.Where(r => r.SpecFallbackBlocks > 0).Select(r => $"{r.Name}:{r.SpecFallbackBlocks}块").ToArray();
            Console.WriteLine("  PSNR(规范) 由规范整数解码器计算（模式 4/6/7）；" +
                              (fallback.Length > 0 ? "其余模式块回退 BCnEncoder 像素：" + string.Join("，", fallback) : "全部块均被规范解码器覆盖"));
        }

        if (results.Count >= 2)
        {
            double dRgba = results[1].PsnrRgba - results[0].PsnrRgba;
            double dEdge = results[0].EdgeBlockError > 0
                ? (results[1].EdgeBlockError / results[0].EdgeBlockError - 1) * 100
                : 0;
            Console.WriteLine();
            Console.WriteLine($"v2 相对 v1：PSNR {dRgba:+0.00;-0.00} dB，" +
                              $"边缘块误差 {dEdge:+0;-0}%，最大误差 {results[1].MaxError}（v1 为 {results[0].MaxError}），" +
                              $"耗时 ×{results[1].Seconds / Math.Max(results[0].Seconds, 1e-9):F1}");
        }
        if (results.Count >= 3)
        {
            double d23 = results[2].PsnrRgba - results[1].PsnrRgba;
            double dEdge23 = results[1].EdgeBlockError > 0
                ? (results[2].EdgeBlockError / results[1].EdgeBlockError - 1) * 100
                : 0;
            int mode4Count = 0;
            for (int i = 0; i < results[2].BlockMode.Length; i++)
                if (results[2].BlockMode[i] == 4) mode4Count++;
            Console.WriteLine($"v3 相对 v2：PSNR {d23:+0.00;-0.00} dB，" +
                              $"边缘块误差 {dEdge23:+0;-0}%，Alpha MAE {results[1].MaeA:F2}→{results[2].MaeA:F2}，" +
                              $"模式4块 {mode4Count}/{results[2].BlockMode.Length}，" +
                              $"耗时 ×{results[2].Seconds / Math.Max(results[1].Seconds, 1e-9):F2}");
        }
        if (results.Count >= 4)
        {
            double d34 = results[3].PsnrRgba - results[2].PsnrRgba;
            double dEdge34 = results[2].EdgeBlockError > 0
                ? (results[3].EdgeBlockError / results[2].EdgeBlockError - 1) * 100
                : 0;
            int mode4Count = 0;
            for (int i = 0; i < results[3].BlockMode.Length; i++)
                if (results[3].BlockMode[i] == 4) mode4Count++;
            Console.WriteLine($"v4 相对 v3：PSNR {d34:+0.00;-0.00} dB，" +
                              $"边缘块误差 {dEdge34:+0;-0}%，模式4块 {mode4Count}/{results[3].BlockMode.Length}，" +
                              $"耗时 ×{results[3].Seconds / Math.Max(results[2].Seconds, 1e-9):F2}");
        }
        var rV4 = results.FirstOrDefault(r => r.Key == "v4");
        var rV5 = results.FirstOrDefault(r => r.Key == "v5");
        if (rV4 != null && rV5 != null)
        {
            int mode4V4 = rV4.BlockMode.Count(m => m == 4);
            int mode4V5 = rV5.BlockMode.Count(m => m == 4);
            Console.WriteLine($"v5 相对 v4：PSNR {rV5.PsnrRgba - rV4.PsnrRgba:+0.00;-0.00} dB，" +
                              $"模式4块 {mode4V4}→{mode4V5}（v5：{mode4V5}/{rV5.BlockMode.Length}），" +
                              $"耗时 ×{rV5.Seconds / Math.Max(rV4.Seconds, 1e-9):F2}");
        }
        var rV6 = results.FirstOrDefault(r => r.Key == "v6");
        if (rV5 != null && rV6 != null)
        {
            int mode4V5 = rV5.BlockMode.Count(m => m == 4);
            int mode4V6 = rV6.BlockMode.Count(m => m == 4);
            Console.WriteLine($"v6 相对 v5：PSNR {rV6.PsnrRgba - rV5.PsnrRgba:+0.00;-0.00} dB，" +
                              $"模式4块 {mode4V5}→{mode4V6}（v6：{mode4V6}/{rV6.BlockMode.Length}），" +
                              $"耗时 ×{rV6.Seconds / Math.Max(rV5.Seconds, 1e-9):F2}");
        }
        var rV7 = results.FirstOrDefault(r => r.Key == "v7");
        if (rV6 != null && rV7 != null)
        {
            int mode4V6b = rV6.BlockMode.Count(m => m == 4);
            int mode4V7 = rV7.BlockMode.Count(m => m == 4);
            bool bytesEqual = rV6.BlockBytes.AsSpan().SequenceEqual(rV7.BlockBytes);
            Console.WriteLine($"v7 相对 v6：PSNR {rV7.PsnrRgba - rV6.PsnrRgba:+0.00;-0.00} dB，" +
                              $"模式4块 {mode4V6b}→{mode4V7}（v7：{mode4V7}/{rV7.BlockMode.Length}），" +
                              $"耗时 ×{rV7.Seconds / Math.Max(rV6.Seconds, 1e-9):F2}，逐字节一致={bytesEqual}");
        }

        Result oursResult = results.FirstOrDefault(r => r.Key == oursKey);
        if (oursResult == null) { Console.WriteLine($"--ours {oursKey} 没有可用结果"); return 1; }
        if (compare)
        {
            var orderedKeys = new[] { "v1", "v2", "v3", "v4", "v5", "v6", "v7", "v8" };
            int oi = Array.IndexOf(orderedKeys, oursKey);
            if (oi <= 0) { Console.WriteLine("--compare 需要所选编码器有前一代基线（v2 及以上）"); return 1; }
            var older = results.FirstOrDefault(r => r.Key == orderedKeys[oi - 1]);
            if (older == null) { Console.WriteLine($"--compare 缺少基线 {orderedKeys[oi - 1]}"); return 1; }
            PrintBlockCompare(older, oursResult);
        }
        if (compareTo != null)
        {
            var baseRes = results.FirstOrDefault(r => r.Key == compareTo);
            if (baseRes == null) { Console.WriteLine($"--compare-to 缺少基线 {compareTo} 结果"); return 1; }
            foreach (var r in results)
            {
                int sCnt = 0;
                int nn = Math.Min(r.BlockSq.Length, baseRes.BlockSq.Length);
                for (int bi = 0; bi < nn; bi++)
                {
                    double sa = baseRes.BlockSq[bi], sb = r.BlockSq[bi];
                    if (sb - sa > Math.Max(2.0, 0.005 * sa)) sCnt++;
                }
                Console.WriteLine($"significant_worse_vs_{compareTo}={r.Key}:{sCnt}");
            }
            PrintBlockCompare(baseRes, oursResult);
        }

        if (showStats)
        {
            Console.WriteLine();
            foreach (var key in new[] { "v3", "v4", "v5", "v6", "v7", "v8" })
            {
                var rr = results.FirstOrDefault(r => r.Key == key);
                if (rr?.StatsText == null) continue;
                Console.WriteLine($"== {key} 编码统计 ==");
                if (noCache) Console.WriteLine("（块缓存已禁用）");
                Console.WriteLine(rr.StatsText);
            }
        }

        if (showBlocks)
            PrintBlockReport(image, results, withBest, oursKey);
        if (mode7Ref)
            PrintMode7Reference(image, oursResult);

        return 0;
    }

    // v6/v7 配对 bench：同进程、预热、逐 pass 反序（ABBA）交替，逐 pass 原始时间；逐 pass 比值取中位为主。
    /// <summary>
    /// 通用配对计时（非 v6,v7 组合）：A,B 按传入顺序作为基准 A 与候选 B，ratio = tB/tA。
    /// 每次计时前清各自缓存、TrackStats=false；字节差异只作信息输出，跑完正常返回退出码 0。
    /// 已支持 v4/v6/v7/v8 组合（v6,v7 与 v7,v6 走旧 RunPair 路径以保持原语义）。
    /// </summary>
    private static int RunPairGeneric(RgbaImage image, int width, int height, string aKey, string bKey, bool noCache, int passes)
    {
        if (passes < 1) { Console.WriteLine("--pair 需要 --repeat 为正整数"); return 1; }

        Action<string, bool> prepCommon = (key, cacheOn) =>
        {
            switch (key)
            {
                case "v4":
                    Bc7V4Encoder.TrackStats = false;
                    Bc7V4Encoder.BlockCacheEnabled = cacheOn;
                    Bc7V4Encoder.ClearBlockCache();
                    break;
                case "v6":
                    Bc7V6Encoder.TrackStats = false;
                    Bc7V6Encoder.BlockCacheEnabled = cacheOn;
                    Bc7V6Encoder.ForceSerial = false;
                    Bc7V6Encoder.ClearBlockCache();
                    break;
                case "v7":
                    Bc7V7Encoder.TrackStats = false;
                    Bc7V7Encoder.BlockCacheEnabled = cacheOn;
                    Bc7V7Encoder.ForceSerial = false;
                    Bc7V7Encoder.ClearBlockCache();
                    break;
                case "v8":
                    Bc7V8Encoder.TrackStats = false;
                    Bc7V8Encoder.BlockCacheEnabled = cacheOn;
                    Bc7V8Encoder.ForceSerial = false;
                    Bc7V8Encoder.ClearBlockCache();
                    break;
                default:
                    throw new ArgumentException($"--pair 当前不支持编码器 {key}（支持 v4|v6|v7|v8）");
            }
        };

        // 参数预校验，避免计时中途抛异常
        prepCommon(aKey, !noCache);
        prepCommon(bKey, !noCache);

        Func<string, byte[]> encodeOne = key => key switch
        {
            "v4" => Bc7V4Encoder.Encode(image.Pixels, width, height),
            "v6" => Bc7V6Encoder.Encode(image.Pixels, width, height),
            "v7" => Bc7V7Encoder.Encode(image.Pixels, width, height),
            "v8" => Bc7V8Encoder.Encode(image.Pixels, width, height),
            _ => throw new ArgumentException($"未知配对编码器 {key}"),
        };

        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; } catch { }
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string orderText = aKey + "," + bKey;

        static double Median(List<double> vals)
        {
            var s = vals.OrderBy(x => x).ToList();
            int n = s.Count;
            return (n & 1) == 1 ? s[n / 2] : (s[n / 2 - 1] + s[n / 2]) / 2.0;
        }

        (double ms, double cpuMs, byte[] output) Timed(string key)
        {
            prepCommon(key, !noCache);
            var proc = Process.GetCurrentProcess();
            double c0 = proc.TotalProcessorTime.TotalMilliseconds;
            var sw = Stopwatch.StartNew();
            byte[] output = encodeOne(key);
            sw.Stop();
            double c1 = proc.TotalProcessorTime.TotalMilliseconds;
            return (sw.Elapsed.TotalMilliseconds, c1 - c0, output);
        }

        // 2 个预热 pass：依次 AB、BA
        Timed(aKey); Timed(bKey);
        Timed(bKey); Timed(aKey);

        Console.WriteLine($"配对计时(generic): {width}x{height} pair={orderText} 预热=2 pass 记录={passes} pass 交替=AB,BA... cache={(noCache ? "off" : "on")} Priority={Process.GetCurrentProcess().PriorityClass}");

        var tA = new List<double>(); var tB = new List<double>();
        var ratios = new List<double>(); var cpuRatios = new List<double>();
        var cA = new List<double>(); var cB = new List<double>();
        int diffBytesTotal = 0;
        for (int pass = 0; pass < passes; pass++)
        {
            bool aFirst = (pass % 2 == 0);
            double aT, bT, aC, bC;
            byte[] oA, oB;
            if (aFirst)
            {
                var rA = Timed(aKey); var rB = Timed(bKey);
                aT = rA.ms; aC = rA.cpuMs; oA = rA.output;
                bT = rB.ms; bC = rB.cpuMs; oB = rB.output;
            }
            else
            {
                var rB = Timed(bKey); var rA = Timed(aKey);
                bT = rB.ms; bC = rB.cpuMs; oB = rB.output;
                aT = rA.ms; aC = rA.cpuMs; oA = rA.output;
            }
            tA.Add(aT); tB.Add(bT);
            ratios.Add(bT / Math.Max(aT, 1e-12));
            cA.Add(aC); cB.Add(bC);
            cpuRatios.Add(bC / Math.Max(aC, 1e-12));
            bool same = oA.Length == oB.Length && oA.AsSpan().SequenceEqual(oB);
            int dif = 0;
            if (!same)
            {
                int len = Math.Min(oA.Length, oB.Length);
                for (int i = 0; i < len; i++) if (oA[i] != oB[i]) dif++;
                dif += Math.Abs(oA.Length - oB.Length);
                diffBytesTotal += dif;
            }
            Console.WriteLine($"pass={pass + 1} order={(aFirst ? orderText : bKey + "," + aKey)} t_{aKey}_ms={aT:F3} t_{bKey}_ms={bT:F3} ratio={(bT / Math.Max(aT, 1e-12)):F4} cpu_{aKey}_ms={aC:F3} cpu_{bKey}_ms={bC:F3} cpu_ratio={(bC / Math.Max(aC, 1e-12)):F4} equal={(same ? "True" : "False")} diff_bytes={dif}");
        }

        double medRatio = Median(ratios), medCpuRatio = Median(cpuRatios);
        double ratioOfMedians = Median(tB) / Math.Max(Median(tA), 1e-12);
        Console.WriteLine($"pair_summary pair={orderText} passes={passes} median_ratio={medRatio.ToString("F4", inv)} median_cpu_ratio={medCpuRatio.ToString("F4", inv)} median_{aKey}_ms={Median(tA).ToString("F3", inv)} median_{bKey}_ms={Median(tB).ToString("F3", inv)} min_{aKey}_ms={tA.Min().ToString("F3", inv)} min_{bKey}_ms={tB.Min().ToString("F3", inv)} median_cpu_{aKey}_ms={Median(cA).ToString("F3", inv)} median_cpu_{bKey}_ms={Median(cB).ToString("F3", inv)} median_ratio_of_medians={ratioOfMedians.ToString("F4", inv)} equal={(diffBytesTotal == 0 ? "True" : "False")} diff_bytes_last_sum={diffBytesTotal}");
        Console.WriteLine($"pair_summary_exact pair={orderText} median_ratio={medRatio.ToString("R", inv)} median_cpu_ratio={medCpuRatio.ToString("R", inv)} median_{aKey}_ms={Median(tA).ToString("R", inv)} median_{bKey}_ms={Median(tB).ToString("R", inv)}");
        return 0;
    }

    private static int RunPair(RgbaImage image, int width, int height, bool noCache, int passes, bool reverseStart)
    {
        if (passes < 1) { Console.WriteLine("--pair 需要 --repeat 为正整数"); return 1; }
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; } catch { }
        Console.WriteLine($"配对计时: {width}x{height} 预热=2 pass 记录={passes} pass order={(reverseStart ? "v7,v6" : "v6,v7")}→反序交替 cache={(noCache ? "off" : "on")}");

        static double Median(List<double> vals)
        {
            var s = vals.OrderBy(x => x).ToList();
            int n = s.Count;
            return (n & 1) == 1 ? s[n / 2] : (s[n / 2 - 1] + s[n / 2]) / 2.0;
        }

        (double ms, double cpuMs, byte[] output) Timed(int which)
        {
            var sw = new Stopwatch();
            byte[] output;
            var proc = Process.GetCurrentProcess();
            if (which == 6)
            {
                Bc7V6Encoder.TrackStats = false;
                Bc7V6Encoder.BlockCacheEnabled = !noCache;
                Bc7V6Encoder.ForceSerial = false;
                Bc7V6Encoder.ClearBlockCache();
                double c0 = proc.TotalProcessorTime.TotalMilliseconds;
                sw = Stopwatch.StartNew();
                output = Bc7V6Encoder.Encode(image.Pixels, width, height);
                sw.Stop();
                double c1 = proc.TotalProcessorTime.TotalMilliseconds;
                return (sw.Elapsed.TotalMilliseconds, c1 - c0, output);
            }
            else
            {
                Bc7V7Encoder.TrackStats = false;
                Bc7V7Encoder.BlockCacheEnabled = !noCache;
                Bc7V7Encoder.ForceSerial = false;
                Bc7V7Encoder.ClearBlockCache();
                double c0 = proc.TotalProcessorTime.TotalMilliseconds;
                sw = Stopwatch.StartNew();
                output = Bc7V7Encoder.Encode(image.Pixels, width, height);
                sw.Stop();
                double c1 = proc.TotalProcessorTime.TotalMilliseconds;
                return (sw.Elapsed.TotalMilliseconds, c1 - c0, output);
            }
        }

        void WarmupPass(bool v6First)
        {
            if (v6First) { Timed(6); Timed(7); }
            else { Timed(7); Timed(6); }
        }

        // 两个预热 pass：依次 AB、BA（A/B 各先手一次），结果丢弃。
        WarmupPass(!reverseStart);
        WarmupPass(reverseStart);

        var t6 = new List<double>();
        var t7 = new List<double>();
        var ratios = new List<double>();
        var c6 = new List<double>();
        var c7 = new List<double>();
        var cpuRatios = new List<double>();
        bool equalAll = true;
        int diffBytes = 0;
        for (int pass = 0; pass < passes; pass++)
        {
            bool v6First = reverseStart ? (pass % 2 == 1) : (pass % 2 == 0);
            double a6, a7, k6, k7;
            byte[] o6, o7;
            if (v6First)
            {
                var r1 = Timed(6); var r2 = Timed(7);
                a6 = r1.ms; a7 = r2.ms; k6 = r1.cpuMs; k7 = r2.cpuMs; o6 = r1.output; o7 = r2.output;
            }
            else
            {
                var r1 = Timed(7); var r2 = Timed(6);
                a7 = r1.ms; a6 = r2.ms; k7 = r1.cpuMs; k6 = r2.cpuMs; o7 = r1.output; o6 = r2.output;
            }
            t6.Add(a6); t7.Add(a7);
            ratios.Add(a7 / Math.Max(a6, 1e-12));
            c6.Add(k6); c7.Add(k7);
            cpuRatios.Add(k7 / Math.Max(k6, 1e-12));
            bool same = o6.Length == o7.Length && o6.AsSpan().SequenceEqual(o7);
            int dif = 0;
            if (!same)
            {
                equalAll = false;
                int len = Math.Min(o6.Length, o7.Length);
                for (int i = 0; i < len; i++) if (o6[i] != o7[i]) dif++;
                dif += Math.Abs(o6.Length - o7.Length);
                diffBytes += dif;
            }
            Console.WriteLine($"pass={pass + 1} order={(v6First ? "v6,v7" : "v7,v6")} t_v6_ms={a6:F3} t_v7_ms={a7:F3} ratio={(a7 / Math.Max(a6, 1e-12)):F4} cpu_v6_ms={k6:F3} cpu_v7_ms={k7:F3} cpu_ratio={(k7 / Math.Max(k6, 1e-12)):F4} equal={(same ? "True" : "False")} diff_bytes={dif}");
        }

        Console.WriteLine($"pair_summary passes={passes} median_ratio={Median(ratios):F4} median_cpu_ratio={Median(cpuRatios):F4} median_v6_ms={Median(t6):F3} median_v7_ms={Median(t7):F3} min_v6_ms={t6.Min():F3} min_v7_ms={t7.Min():F3} median_cpu_v6_ms={Median(c6):F3} median_cpu_v7_ms={Median(c7):F3} median_ratio_of_medians={(Median(t7) / Math.Max(Median(t6), 1e-12)):F4} equal={(equalAll ? "True" : "False")} diff_bytes={diffBytes}");
        return equalAll ? 0 : 1;
    }

    /// <summary>
    /// 离线 mode7 参考实现反事实：对每块跑 Bc7Mode7Reference，若参考 SSE 低于 ours 则替换后重算整图 PSNR。
    /// 不修改任何编码器结果；参考块同时用 BCnEncoder 整图解码交叉校验。
    /// </summary>
    private static void PrintMode7Reference(RgbaImage image, Result ours)
    {
        int w = image.Width, h = image.Height;
        int bxCount = w / 4, byCount = h / 4, n = bxCount * byCount;
        if (n == 0 || ours.BlockSq.Length != n) return;
        var refBlocks = new byte[n * 16];
        var refSse = new double[n];
        var sw = Stopwatch.StartNew();
        for (int by = 0; by < byCount; by++)
            for (int bx = 0; bx < bxCount; bx++)
            {
                byte[] px = BenchBlockPixels(image, bx, by);
                byte[] block = Bc7Mode7Reference.EncodeBlock(px, out double sse);
                int bi = by * bxCount + bx;
                Buffer.BlockCopy(block, 0, refBlocks, bi * 16, 16);
                refSse[bi] = sse;
            }
        sw.Stop();

        // 独立解码器交叉校验参考块
        var dec = new BcDecoder().DecodeRaw(refBlocks, w, h, CompressionFormat.Bc7);
        int bcnMismatch = 0; double maxDiff = 0;
        for (int by = 0; by < byCount; by++)
            for (int bx = 0; bx < bxCount; bx++)
            {
                int bi = by * bxCount + bx; double e = 0;
                for (int y = 0; y < 4; y++)
                    for (int x = 0; x < 4; x++)
                    {
                        int ix = y * 4 + x, o = ((by * 4 + y) * w + (bx * 4 + x)) * 4;
                        var d = dec[(by * 4 + y) * w + bx * 4 + x];
                        double dr = d.r - image.Pixels[o], dg = d.g - image.Pixels[o + 1];
                        double db = d.b - image.Pixels[o + 2], da = d.a - image.Pixels[o + 3];
                        e += dr * dr + dg * dg + db * db + da * da;
                    }
                if (Math.Abs(e - refSse[bi]) > 1e-6) { bcnMismatch++; maxDiff = Math.Max(maxDiff, Math.Abs(e - refSse[bi])); }
            }

        double totalOurs = ours.BlockSq.Sum(), totalCf = 0;
        int better = 0;
        for (int i = 0; i < n; i++)
        {
            if (refSse[i] < ours.BlockSq[i] - 1e-9) better++;
            totalCf += Math.Min(ours.BlockSq[i], refSse[i]);
        }
        double p0 = PsnrFromSq(totalOurs, n), p1 = PsnrFromSq(totalCf, n);
        Console.WriteLine();
        Console.WriteLine($"== mode7 离线参考（top{Bc7Mode7Reference.TopPartitions} 分区，2 轮拟合，不进编码器） ==");
        Console.WriteLine($"  参考耗时 {sw.Elapsed.TotalSeconds:F1}s；参考块 BCnEncoder 交叉校验不一致 {bcnMismatch}/{n} 块（最大 SSE 差 {maxDiff:F3}）");
        Console.WriteLine($"  参照本方 {ours.Name}：反事实前 PSNR {p0:F3} dB → 把更优的参考 mode7 块替换后 {p1:F3} dB（增益 {p1 - p0:+0.000;-0.000} dB，参考更优块 {better}/{n}）");
        // mode7 触发门槛标定：模式 4 门槛块（SSE > 96）中最终块 SSE 的 top 10/15/20% 分位。
        var gateSse = new List<double>();
        for (int i = 0; i < n; i++) if (ours.BlockSq[i] > 96) gateSse.Add(ours.BlockSq[i]);
        gateSse.Sort((a, b) => b.CompareTo(a));
        if (gateSse.Count > 0)
        {
            string q = string.Join("，", new[] { 10, 15, 20 }.Select(pct =>
            {
                int k = Math.Max(1, gateSse.Count * pct / 100);
                return $"top{pct}% ≥ {gateSse[Math.Min(k, gateSse.Count) - 1]:F0}";
            }));
            Console.WriteLine($"  触发门槛标定：最终写出块 SSE>96 的块 {gateSse.Count}/{n}（近似高残差集合，非模式4门命中集合）；{q}");
        }
    }

    private static byte[] BenchBlockPixels(RgbaImage img, int bx, int by)
    {
        var px = new byte[64];
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++)
            {
                int sx = Math.Min(bx * 4 + x, img.Width - 1), sy = Math.Min(by * 4 + y, img.Height - 1);
                int si = (sy * img.Width + sx) * 4, di = (y * 4 + x) * 4;
                px[di] = img.Pixels[si]; px[di + 1] = img.Pixels[si + 1];
                px[di + 2] = img.Pixels[si + 2]; px[di + 3] = img.Pixels[si + 3];
            }
        return px;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("用法: DdsPacker bench <png> [--with-best] [--blocks] [--stats] [--no-cache] [--compare] [--ours v2|v3|v4|v5|v6|v7] [--spec] [--crop-alpha N] [--repeat N]");
        Console.WriteLine("      DdsPacker bench <png> --pair v6,v7 [--repeat N] [--no-cache]   # 配对计时（2 预热 pass + N 记录 pass，ABBA 反序交替）");
        Console.WriteLine("  同一张图分别用 v1/v2/v3/v4/v5/v6（可选 BCnEncoder best；--ours v7 时加入 v7）编码后解码，比较画质与耗时。");
        Console.WriteLine("  --with-best 追加 BCnEncoder 的高质量 BC7（很慢，2048 图要几分钟）");
        Console.WriteLine("  --blocks    输出模式直方图、按 oracle 模式的分块误差归因、反事实模拟（本方由 --ours 指定）");
        Console.WriteLine("  --stats     输出 v3/v4/v5/v6 分阶段耗时（模式6 / 模式4拟合 / 双口径精确比较）、门槛命中率与计数");
        Console.WriteLine("  --no-cache  禁用 v3/v4/v5/v6 块级内容缓存（用于 A/B 测量缓存收益）");
        Console.WriteLine("  --ours X    指定归因/对照的本方编码器：v2|v3|v4|v5|v6|v7（默认 v6；v7 仅显式请求时加入矩阵）");
        Console.WriteLine("  --pair A,B  配对计时模式（目前仅 v6,v7）：每 pass 记录 v6/v7 原始时间，逐 pass 比值中位为主、min 仅参考；--repeat 控制记录 pass 数（默认 8）");
        Console.WriteLine("  --compare   所选 --ours 与其前一代的块级 SSE 对照（默认 v6 vs v5）");
        Console.WriteLine("  --spec      附加规范解码器口径的 PSNR（模式 4/6/7；oracle 其他模式回退 BCnEncoder）");
        Console.WriteLine("  --mode7-ref 离线评估：逐块跑 mode7 参考实现（top4 分区），给出反事实 PSNR 增益（不进编码器）");
        Console.WriteLine("  --crop-alpha N  取 alpha 方差最大的 N×N 裁切（N 为 4 的倍数，4px 网格滑窗）");
        Console.WriteLine("  --repeat N  编码器交替重复测量 N 轮，每个编码器取最短耗时（抵消单次计时噪声）");
    }

    // ------------------------------------------------------------------ 分块报告

    private static void PrintBlockReport(RgbaImage image, List<Result> results, bool withBest, string oursKey)
    {
        Result ours = results.First(r => r.Key == oursKey);
        Result oracle = withBest ? results.FirstOrDefault(r => r.Key == "best") : null;
        int blockCount = ours.BlockSq.Length;
        if (blockCount == 0) return;

        Console.WriteLine();
        Console.WriteLine($"== 本方：{ours.Name}（--ours {oursKey}） ==");
        if (ours.StatsText != null) Console.WriteLine(ours.StatsText);
        else Console.WriteLine("（该编码器不提供分阶段 CPU 统计/缓存命中）");
        Console.WriteLine();
        Console.WriteLine("== 模式直方图 ==");
        foreach (var r in results)
        {
            var hist = new Dictionary<int, int>();
            foreach (byte m in r.BlockMode)
            {
                hist.TryGetValue(m, out int c);
                hist[m] = c + 1;
            }
            string text = string.Join("  ", hist.OrderBy(kv => kv.Key)
                .Select(kv => $"mode{kv.Key}={kv.Value}({100.0 * kv.Value / blockCount:F1}%)"));
            Console.WriteLine($"  {r.Name}: {text}");
        }

        if (oracle == null)
        {
            Console.WriteLine();
            Console.WriteLine("（加 --with-best 才能做误差归因与反事实模拟）");
            return;
        }

        Console.WriteLine();
        Console.WriteLine("== 分块误差归因（按 oracle 所选模式）==");
        Console.WriteLine($"  {"模式",-6}{"块数",8}{"占比",8}{"本方块误差",14}{"oracle块误差",15}{"占本方总误差",14}");

        double totalOurs = ours.BlockSq.Sum();
        var groups = new Dictionary<int, List<int>>();
        for (int i = 0; i < blockCount; i++)
        {
            int m = oracle.BlockMode[i];
            if (!groups.TryGetValue(m, out var list)) groups[m] = list = new List<int>();
            list.Add(i);
        }

        foreach (var kv in groups.OrderByDescending(kv => kv.Value.Sum(i => ours.BlockSq[i])))
        {
            var idx = kv.Value;
            double oursMean = idx.Average(i => ours.BlockAbs[i]);
            double oracleMean = idx.Average(i => oracle.BlockAbs[i]);
            double share = 100.0 * idx.Sum(i => ours.BlockSq[i]) / totalOurs;
            Console.WriteLine($"  mode {kv.Key,-2}{idx.Count,7}{100.0 * idx.Count / blockCount,7:F1}%" +
                              $"{oursMean,14:F2}{oracleMean,15:F2}{share,13:F1}%");
        }

        Console.WriteLine();
        Console.WriteLine("== 反事实模拟：把这些块换成 oracle 水平后的整图 PSNR ==");
        Console.WriteLine($"  当前: {PsnrFromSq(ours.BlockSq.Sum(), blockCount):F2} dB" +
                          $"    全部换成 oracle: {PsnrFromSq(oracle.BlockSq.Sum(), blockCount):F2} dB");

        // 最差 K% 块替换
        var order = Enumerable.Range(0, blockCount)
            .OrderByDescending(i => ours.BlockSq[i]).ToArray();
        foreach (int pct in new[] { 1, 2, 5, 10, 20 })
        {
            int take = Math.Max(1, blockCount * pct / 100);
            // 把这批最差块换成 oracle 的误差，其余保持我方
            var replaced = new HashSet<int>(order.Take(take));
            double total = 0;
            for (int i = 0; i < blockCount; i++)
                total += replaced.Contains(i) ? oracle.BlockSq[i] : ours.BlockSq[i];
            Console.WriteLine($"  最差 {pct,2}% 块（{take} 块）: {PsnrFromSq(total, blockCount):F2} dB");
        }

        // 按块类别替换
        Console.WriteLine();
        foreach (var (name, kind) in new[]
                 {
                     ("仅边缘块(含透明+不透明)", KindEdge),
                     ("仅含半透明块", KindSemi),
                     ("仅全不透明块", KindOpaque),
                 })
        {
            double total = 0; int count = 0;
            for (int i = 0; i < blockCount; i++)
            {
                bool sel = kind == KindSemi
                    ? ours.BlockKind[i] is KindSemi or KindEdge
                    : ours.BlockKind[i] == kind;
                total += sel ? oracle.BlockSq[i] : ours.BlockSq[i];
                if (sel) count++;
            }
            Console.WriteLine($"  {name}: {PsnrFromSq(total, blockCount):F2} dB（{count} 块）");
        }

        // 按 oracle 模式替换（回答“某模式值不值”）
        Console.WriteLine();
        foreach (var kv in groups.OrderBy(kv => kv.Key))
        {
            var set = new HashSet<int>(kv.Value);
            double total = 0;
            for (int i = 0; i < blockCount; i++)
                total += set.Contains(i) ? oracle.BlockSq[i] : ours.BlockSq[i];
            Console.WriteLine($"  只把 mode {kv.Key} 的块换成 oracle: {PsnrFromSq(total, blockCount):F2} dB（{kv.Value.Count} 块）");
        }
    }

    private static double PsnrFromSq(double sq, int blockCount)
    {
        double mse = sq / (blockCount * 16 * 4.0);
        return mse > 0 ? 10 * Math.Log10(255.0 * 255.0 / mse) : 99;
    }

    /// <summary>只在“页名恰好匹配这个 PNG”的 atlas 里找尺寸，避免同目录多张 atlas 时取错。</summary>
    private static string FindAtlas(string pngPath)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(pngPath));
        if (dir == null || !Directory.Exists(dir)) return null;

        string name = Path.GetFileName(pngPath);
        foreach (var atlas in Directory.EnumerateFiles(dir, "*.atlas").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            AtlasInfo info;
            try { info = AtlasInfo.Load(atlas); }
            catch { continue; }

            foreach (var page in info.ValidPages)
                if (string.Equals(page.Name, name, StringComparison.OrdinalIgnoreCase))
                    return atlas;
        }

        return null;
    }

    private static AtlasPageInfo FindPage(string atlasPath, string pngPath)
    {
        AtlasInfo atlas;
        try { atlas = AtlasInfo.Load(atlasPath); }
        catch { return null; }

        string name = Path.GetFileName(pngPath);
        foreach (var page in atlas.ValidPages)
            if (string.Equals(page.Name, name, StringComparison.OrdinalIgnoreCase)) return page;

        return null;
    }

    private static Result Score(string key, string name, double seconds, RgbaImage image, byte[] blocks, bool spec)
    {
        int expected = DdsFile.LevelBytes(image.Width, image.Height, 16);
        if (blocks.Length != expected)
            throw new InvalidOperationException($"{name} 输出 {blocks.Length} 字节，期望 {expected}");

        var decoded = new BcDecoder().DecodeRaw(blocks, image.Width, image.Height, CompressionFormat.Bc7);
        return Compute(key, name, seconds, image, decoded, blocks, spec);
    }

    /// <summary>BC7 块内的模式号 = 首字节最低置位的位置（mode 6 → 0x40）。</summary>
    internal static int BlockModeOf(byte[] blocks, int blockIndex)
    {
        byte b = blocks[blockIndex * 16];
        for (int m = 0; m < 8; m++)
            if (((b >> m) & 1) != 0) return m;
        return 8;
    }

    private static Result Compute(string key, string name, double seconds, RgbaImage img, ColorRgba32[] decoded, byte[] blocks, bool spec)
    {
        int w = img.Width, h = img.Height;
        long n = (long)w * h;
        int blocksX = w / 4, blocksY = h / 4;
        int blockCount = blocksX * blocksY;

        double[] sumAbs = new double[4];
        double seRgba = 0, seRgb = 0;
        double compWhite = 0, compBlack = 0;
        int compMax = 0;
        int maxError = 0;
        long rgbCount = 0;

        var blockSq = new double[blockCount];
        var blockAbs = new double[blockCount];
        var blockKind = new byte[blockCount];

        double edgeSum = 0;
        int edgeBlocks = 0;

        for (int by = 0; by < h; by += 4)
        {
            for (int bx = 0; bx < w; bx += 4)
            {
                int bi = (by / 4) * blocksX + (bx / 4);
                double blockSqSum = 0, blockAbsSum = 0;
                int blockPixels = 0;
                int transparent = 0, opaque = 0, semi = 0;

                for (int y = by; y < Math.Min(by + 4, h); y++)
                {
                    for (int x = bx; x < Math.Min(bx + 4, w); x++)
                    {
                        int i = y * w + x;
                        int o = i * 4;
                        var d = decoded[i];

                        int dr = Math.Abs(d.r - img.Pixels[o]);
                        int dg = Math.Abs(d.g - img.Pixels[o + 1]);
                        int db = Math.Abs(d.b - img.Pixels[o + 2]);
                        int da = Math.Abs(d.a - img.Pixels[o + 3]);

                        sumAbs[0] += dr; sumAbs[1] += dg; sumAbs[2] += db; sumAbs[3] += da;
                        seRgba += (double)dr * dr + dg * dg + db * db + da * da;

                        // 合成误差：按游戏里的 alpha 混合把两边都合到背景上再比，
                        // 这样 alpha=0 的 RGB 差异不计入（屏幕上根本看不见）
                        int sa = img.Pixels[o + 3], da2 = d.a;
                        for (int bg = 0; bg < 2; bg++)
                        {
                            int back = bg == 0 ? 255 : 0;
                            int srcC0 = (img.Pixels[o] * sa + back * (255 - sa)) / 255;
                            int srcC1 = (img.Pixels[o + 1] * sa + back * (255 - sa)) / 255;
                            int srcC2 = (img.Pixels[o + 2] * sa + back * (255 - sa)) / 255;
                            int decC0 = (d.r * da2 + back * (255 - da2)) / 255;
                            int decC1 = (d.g * da2 + back * (255 - da2)) / 255;
                            int decC2 = (d.b * da2 + back * (255 - da2)) / 255;
                            double e = Math.Abs(srcC0 - decC0) + Math.Abs(srcC1 - decC1) + Math.Abs(srcC2 - decC2);
                            if (bg == 0) compWhite += e; else compBlack += e;
                            int em = (int)Math.Round(e / 3.0);
                            if (em > compMax) compMax = em;
                        }

                        if (img.Pixels[o + 3] > 0)
                        {
                            seRgb += (double)dr * dr + dg * dg + db * db;
                            rgbCount += 3;
                        }

                        int m = Math.Max(Math.Max(dr, dg), Math.Max(db, da));
                        if (m > maxError) maxError = m;

                        int alpha = img.Pixels[o + 3];
                        if (alpha == 0) transparent++;
                        else if (alpha == 255) opaque++;
                        else semi++;

                        blockSqSum += (double)dr * dr + dg * dg + db * db + da * da;
                        blockAbsSum += (dr + dg + db + da) / 4.0;
                        blockPixels++;
                    }
                }

                blockSq[bi] = blockSqSum;
                blockAbs[bi] = blockAbsSum / blockPixels;
                blockKind[bi] = transparent > 0 && opaque > 0 ? KindEdge
                    : semi > 0 ? KindSemi
                    : transparent > 0 ? KindTransparent
                    : KindOpaque;

                if (blockKind[bi] == KindEdge)
                {
                    edgeSum += blockAbs[bi];
                    edgeBlocks++;
                }
            }
        }

        var sorted = (double[])blockAbs.Clone();
        Array.Sort(sorted);
        double p95 = sorted.Length > 0 ? sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.95))] : 0;

        double mseRgba = seRgba / (n * 4);
        double mseRgb = rgbCount > 0 ? seRgb / rgbCount : 0;

        var modes = new byte[blockCount];
        for (int i = 0; i < blockCount; i++) modes[i] = (byte)BlockModeOf(blocks, i);

        double specSse = 0;
        int specFallback = 0;
        if (spec)
        {
            var block = new byte[16];
            for (int by = 0; by < h; by += 4)
            {
                for (int bx = 0; bx < w; bx += 4)
                {
                    int bi = (by / 4) * blocksX + (bx / 4);
                    Buffer.BlockCopy(blocks, bi * 16, block, 0, 16);
                    byte[] specPix;
                    try
                    {
                        specPix = Bc7V5Encoder.DecodeBlockSpec(block);
                    }
                    catch (InvalidOperationException)
                    {
                        specFallback++;
                        specSse += blockSq[bi];
                        continue;
                    }
                    for (int y = 0; y < 4 && by + y < h; y++)
                    {
                        for (int x = 0; x < 4 && bx + x < w; x++)
                        {
                            int o = ((by + y) * w + (bx + x)) * 4;
                            int s = (y * 4 + x) * 4;
                            for (int c = 0; c < 4; c++)
                            {
                                double d = specPix[s + c] - img.Pixels[o + c];
                                specSse += d * d;
                            }
                        }
                    }
                }
            }
        }
        double specMse = n > 0 ? specSse / (n * 4) : 0;

        return new Result
        {
            Key = key,
            Name = name,
            Seconds = seconds,
            PsnrRgba = mseRgba > 0 ? 10 * Math.Log10(255.0 * 255.0 / mseRgba) : 99,
            PsnrRgb = mseRgb > 0 ? 10 * Math.Log10(255.0 * 255.0 / mseRgb) : 99,
            MaeR = sumAbs[0] / n,
            MaeG = sumAbs[1] / n,
            MaeB = sumAbs[2] / n,
            MaeA = sumAbs[3] / n,
            MaxError = maxError,
            BlockP95 = p95,
            EdgeBlockError = edgeBlocks > 0 ? edgeSum / edgeBlocks : 0,
            CompWhite = compWhite / (n * 3),
            CompBlack = compBlack / (n * 3),
            CompMax = compMax,
            EdgeBlocks = edgeBlocks,
            BlockSq = blockSq,
            BlockAbs = blockAbs,
            BlockMode = modes,
            BlockKind = blockKind,
            BlockBytes = blocks,
            SpecPsnrRgba = spec && specMse > 0 ? 10 * Math.Log10(255.0 * 255.0 / specMse) : 99,
            SpecFallbackBlocks = specFallback,
        };
    }

    /// <summary>
    /// 块级 SSE 对照：把 newer 相对 older 的逐块质量变化打出来。
    /// 用于验证"逐块不劣于"类保证，以及统计"显著劣化块"占比（float/SIMD 路径验收用）。
    /// </summary>
    private static void PrintBlockCompare(Result older, Result newer)
    {
        int n = older.BlockSq.Length;
        if (n == 0 || newer.BlockSq.Length != n) return;

        double totalA = 0, totalB = 0;
        int better = 0, worse = 0, same = 0, significant = 0, byteDiff = 0;
        bool haveBytes = older.BlockBytes.Length == n * 16 && newer.BlockBytes.Length == n * 16;
        for (int i = 0; i < n; i++)
        {
            double sa = older.BlockSq[i], sb = newer.BlockSq[i];
            totalA += sa; totalB += sb;
            double d = sb - sa;
            if (d < -1e-9) better++;
            else if (d > 1e-9) worse++;
            else same++;
            if (d > Math.Max(2.0, 0.005 * sa)) significant++;
            if (haveBytes)
            {
                for (int k = 0; k < 16; k++)
                    if (older.BlockBytes[i * 16 + k] != newer.BlockBytes[i * 16 + k]) { byteDiff++; break; }
            }
        }

        Console.WriteLine();
        Console.WriteLine($"== 块级对照：{newer.Name} 相对 {older.Name} ==");
        Console.WriteLine($"  总 SSE {totalA:F0} → {totalB:F0}（{(totalA > 0 ? (totalB / totalA - 1) * 100 : 0):+0.00;-0.00}%），" +
                          $"整图 PSNR {PsnrFromSq(totalA, n):F3} → {PsnrFromSq(totalB, n):F3} dB" +
                          $"（{PsnrFromSq(totalB, n) - PsnrFromSq(totalA, n):+0.000;-0.000}）");
        Console.WriteLine($"  逐块 SSE：更优 {better}，更差 {worse}，相同 {same}；" +
                          $"显著劣化(>{maxSignificantHint}) {significant}（{100.0 * significant / n:F4}%）");
        if (haveBytes)
            Console.WriteLine($"  输出逐字节差异块 {byteDiff}（{100.0 * byteDiff / n:F1}%）");
    }

    private const string maxSignificantHint = "max(2, 旧块SSE 的 0.5%)";

    /// <summary>
    /// 在 4px 网格上滑窗找 alpha 方差最大的 size×size 裁切（含面积方差，平局取最小 y 再 x）。
    /// 让"512² 最大 alpha 方差裁切"这类评测在多台机器上可复现。
    /// </summary>
    private static RgbaImage CropMaxAlphaVariance(RgbaImage src, int size, out int bestX, out int bestY, out double bestVar)
    {
        int w = src.Width, h = src.Height;
        int sw = w + 1;
        double[] sa = new double[sw * (h + 1)];
        double[] sa2 = new double[sw * (h + 1)];
        for (int y = 0; y < h; y++)
        {
            double rowA = 0, rowA2 = 0;
            for (int x = 0; x < w; x++)
            {
                double a = src.Pixels[(y * w + x) * 4 + 3];
                rowA += a;
                rowA2 += a * a;
                sa[(y + 1) * sw + (x + 1)] = sa[y * sw + (x + 1)] + rowA;
                sa2[(y + 1) * sw + (x + 1)] = sa2[y * sw + (x + 1)] + rowA2;
            }
        }

        double area = (double)size * size;
        bestVar = -1;
        bestX = bestY = 0;
        for (int y = 0; y + size <= h; y += 4)
        {
            for (int x = 0; x + size <= w; x += 4)
            {
                double s = sa[(y + size) * sw + (x + size)] - sa[y * sw + (x + size)]
                         - sa[(y + size) * sw + x] + sa[y * sw + x];
                double s2 = sa2[(y + size) * sw + (x + size)] - sa2[y * sw + (x + size)]
                          - sa2[(y + size) * sw + x] + sa2[y * sw + x];
                double mean = s / area;
                double v = s2 / area - mean * mean;
                if (v > bestVar) { bestVar = v; bestX = x; bestY = y; }
            }
        }

        var dst = new RgbaImage(size, size);
        for (int y = 0; y < size; y++)
            Buffer.BlockCopy(src.Pixels, ((bestY + y) * w + bestX) * 4, dst.Pixels, y * size * 4, size * 4);
        return dst;
    }
}
