using System;
using System.Text;
using BCnEncoder.Encoder;

namespace DdsPacker;

public static class Program
{
    public static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { /* 老控制台不支持就算了 */ }

        if (args.Length == 0)
        {
            PrintHelp();
            return 1;
        }

        string command = args[0].ToLowerInvariant();

        switch (command)
        {
            case "help":
            case "-h":
            case "--help":
            case "/?":
                PrintHelp();
                return 0;

            case "version":
            case "--version":
            case "-v":
                Console.WriteLine("DdsPacker 1.0.1");
                return 0;

            case "selftest":
                return SelfTest.Run(args.Length > 1 && args[1] is "--perf");

            case "verify":
                return RunVerify(args[1..]);

            case "bench":
                return Bench.Run(args[1..]);

            case "pack":
                return RunPack(args[1..]);

            default:
                // 允许省略 pack：DdsPacker <目录>
                return RunPack(args);
        }
    }

    private static int RunPack(string[] args)
    {
        var opts = new PackOptions();
        bool encoderExplicit = false;
        string input = null;

        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (!arg.StartsWith("-"))
                {
                    if (input != null)
                    {
                        Console.WriteLine($"多余参数: {arg}");
                        return 1;
                    }
                    input = arg;
                    continue;
                }

                string key = arg;
                string inline = null;
                int eq = arg.IndexOf('=');
                if (eq > 0)
                {
                    key = arg[..eq];
                    inline = arg[(eq + 1)..];
                }

                string Take(string optionName)
                {
                    if (inline != null) return inline;
                    if (i + 1 >= args.Length) throw new ArgumentException($"{optionName} 缺少值");
                    return args[++i];
                }

                switch (key)
                {
                    case "--format":
                    {
                        string v = Take(key).ToLowerInvariant();
                        if (v is "bc7" or "b7") opts.Bc7 = true;
                        else if (v is "dxt5" or "bc3" or "dxt") opts.Bc7 = false;
                        else throw new ArgumentException($"--format 只能是 bc7 或 dxt5，收到 {v}");
                        break;
                    }
                    case "--quality":
                    {
                        string v = Take(key).ToLowerInvariant();
                        opts.Quality = v switch
                        {
                            "fast" => CompressionQuality.Fast,
                            "balanced" or "normal" => CompressionQuality.Balanced,
                            "best" or "bestquality" => CompressionQuality.BestQuality,
                            _ => throw new ArgumentException($"--quality 只能是 fast/balanced/best，收到 {v}")
                        };
                        break;
                    }
                    case "--encoder":
                    {
                        string v = Take(key).ToLowerInvariant();
                        if (v is "v2" or "fast" or "mode6") opts.Encoder = "v2";
                        else if (v is "v3" or "multi" or "mode64") opts.Encoder = "v3";
                        else if (v is "v4" or "balanced" or "proj") opts.Encoder = "v4";
                        else if (v is "v5") opts.Encoder = "v5";
                        else if (v is "v6") opts.Encoder = "v6";
                        else if (v is "v7") opts.Encoder = "v7";
                        else if (v is "v8") opts.Encoder = "v8";
                        else throw new ArgumentException($"--encoder 只能是 v2/v3/v4/v5/v6/v7/v8，收到 {v}");
                        encoderExplicit = true;
                        break;
                    }
                    case "--zstd-level":
                    {
                        string v = Take(key);
                        if (!int.TryParse(v, out int level) || level < 1 || level > 22)
                            throw new ArgumentException($"--zstd-level 必须是 1-22，收到 {v}");
                        opts.ZstdLevel = level;
                        break;
                    }
                    case "--out-dir":
                        opts.OutDir = Take(key);
                        break;
                    case "--keep-dds":
                        opts.KeepDds = true;
                        break;
                    case "--no-zstd":
                        opts.WriteZstd = false;
                        break;
                    case "--pad":
                        opts.Pad = true;
                        break;
                    case "--allow-npot":
                        opts.AllowNpot = true;
                        break;
                    case "--no-mipmaps":
                        opts.Mipmaps = false;
                        break;
                    case "--overwrite":
                    case "-f":
                    case "--force":
                        opts.Overwrite = true;
                        break;
                    case "--dry-run":
                        opts.DryRun = true;
                        break;
                    case "--profile":
                        opts.Profile = true;
                        break;
                    case "--skip-missing":
                        opts.SkipMissing = true;
                        break;
                    case "--strip-ext":
                        opts.StripExtension = true;
                        break;
                    default:
                        Console.WriteLine($"未知参数: {key}（用 DdsPacker help 查看用法）");
                        return 1;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("参数错误: " + ex.Message);
            return 1;
        }

        if (input == null)
        {
            Console.WriteLine("用法: DdsPacker pack <目录|.atlas|.png> [选项]");
            Console.WriteLine("用 DdsPacker help 查看完整说明。");
            return 1;
        }

        // 只在用户显式指定 --encoder 且当前配置不适用时告警；默认编码器不触发（默认切 v7 后 DXT5 包不应刷警告）。
        if (encoderExplicit && (!opts.Bc7 || opts.Quality == CompressionQuality.BestQuality))
        {
            string reason = !opts.Bc7 ? "目标格式是 DXT5" : "--quality best 走 BCnEncoder";
            Log.Warn($"--encoder {opts.Encoder} 只对 BC7 的 fast/balanced 生效，当前{reason}，将忽略 --encoder {opts.Encoder}");
        }

        return Packer.Pack(input, opts);
    }

    private static int RunVerify(string[] args)
    {
        string input = null;
        bool deep = false;

        foreach (var arg in args)
        {
            if (arg is "--deep" or "-d") deep = true;
            else if (arg is "--help" or "-h") { PrintHelp(); return 0; }
            else if (arg.StartsWith("-")) { Console.WriteLine($"未知参数: {arg}"); return 1; }
            else if (input == null) input = arg;
            else { Console.WriteLine($"多余参数: {arg}"); return 1; }
        }

        if (input == null)
        {
            Console.WriteLine("用法: DdsPacker verify <目录|.atlas> [--deep]");
            return 1;
        }

        return Verifier.Run(input, deep);
    }

    private static void PrintHelp()
    {
        Console.WriteLine(@"DdsPacker — 离线纹理打包器（PNG → BC7/DXT5 DDS → zstd）

用法:
  DdsPacker pack <目录|.atlas|.png> [选项]   把 PNG 打成 .dds.zstd
  DdsPacker verify <目录|.atlas> [--deep]    校验尺寸 / mip / Alpha；--out-dir 产物按输出目录的
                                             dds_packer_manifest.json 校验
  DdsPacker bench <png> [--with-best] [--blocks] [--stats] [--no-cache] [--compare] [--ours v2|v3|v4|v5|v6|v7|v8] [--spec] [--crop-alpha N] [--repeat N]
  DdsPacker bench <png> --pair v6,v7 [--repeat N] [--no-cache]
                                比较 v1/v2/v3/v4/v5/v6（可选 BCn）编码器；--ours v7 时加入 v7（默认矩阵仍只跑 v1~v6）；
                                --pair v6,v7 为 ABBA 配对计时（2 预热 pass + N=8 记录 pass），其它组合如 v4,v8 走通用配对（仅计时展示）；--stats 打印支持项分阶段耗时，
                                --no-cache 关闭块缓存，--compare 块级 SSE 对照，--crop-alpha 取 alpha 方差最大裁切，--repeat 交替重复取最短耗时
  DdsPacker selftest                         自检（不需要游戏资源）
  DdsPacker help                             显示本帮助

pack 选项:
  --format bc7|dxt5            目标格式，默认 bc7（老显卡不支持 BC7 时用 dxt5）
  --quality fast|balanced|best 默认 balanced。fast/balanced 用内置 BC7 编码器（对 BC7 当前两者等价）；
                               best 用 BCnEncoder 的 BC7 高质量模式，一张 2048 图要几分钟
  --encoder v8|v7|v6|v5|v4|v3|v2 BC7 快速编码器版本：v7 = 等价加速档（当前默认；与 v6 同机同 JIT 输出逐字节一致）；
                               v8 = 分段预算 MoE 稀疏专家路由档（R3，可选档；默认编码器仍为 v7；重残差 frob 判别 + 模式 4 专家池；浮点路径跨 JIT 不保证逐字节一致）；
                               v6 = 性价比档（基于 v5 校准核心、
                               模式 4 候选 4→2 + 删除无效 refit + 合并双口径解码；固定语料实测整图 PSNR ≥ v2（不保证任意输入/逐块），
                               耗时低于 v2/v3；不保证逐块不劣于 v2/v3，跨硬件不逐字节一致）；
                               v2 = 纯模式 6（最稳）；v3 = 模式 6+4 混合（v2 的逐块 SSE 不劣保证、
                               确定性路径；需要跨架构逐字节一致时用 v3）；
                               v4 = 平衡档（v3 + 精确投影索引 + 模式 4 选择器双试，无逐块不劣保证）；
                               v5 = 第五代官方权重表校准档（拟合=官方表 37/46；双口径采纳门；只输出模式 6/4）
  --zstd-level N               zstd 压缩等级 1-22，默认 3（速度/体积平衡；更高更小更慢）
  --out-dir DIR                输出到指定目录（镜像输入目录结构），并写输出清单
                               dds_packer_manifest.json 供 verify <DIR> --deep 使用
  --keep-dds                   同时保留未压缩的 .dds
  --no-zstd                    只输出 .dds，不做 zstd 压缩
  --pad                        PNG 比 atlas 小时用透明像素补齐到 atlas 尺寸
  --allow-npot                 尺寸不是 4 的倍数也强行打包（不推荐）
  --no-mipmaps                 只生成 1 级 mip（Trilinear 会退化成 Bilinear）
  --strip-ext                  输出 foo.dds.zstd 而不是 foo.png.dds.zstd
  --overwrite, -f              覆盖已有输出
  --dry-run                    只试算，不写文件
  --profile                    打印端到端分阶段耗时（PNG inflate/unfilter/转RGBA/mip/DDS/zstd/写盘）
  --skip-missing               atlas 中有页面但缺 PNG 时跳过而不报错

核心规则（红线）:
  · 输出 DDS 的宽高严格等于 .atlas 里的 size，绝不按 PNG 偷懒
  · BC7/DXT5 都保留 Alpha；默认生成完整 mip 链，缩小不糊
  · 默认输出文件名 = 原 PNG 路径 + "".dds.zstd""（运行时优先按这个约定找，
    找不到还会尝试去掉 .png 的写法）

典型用法:
  DdsPacker pack D:\games\mygame\StreamingAssets\textures --format bc7 --out-dir out
  DdsPacker verify out --deep
  DdsPacker selftest");
    }
}
