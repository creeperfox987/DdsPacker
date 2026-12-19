using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;

namespace DdsPacker;

/// <summary>
/// 只读校验：把已经生成的 .dds/.dds.zstd 读回来，确认
///  · 宽高与 .atlas 的 size（或 --out-dir 输出清单记录的尺寸）完全一致（核心红线）
///  · mip 数与数据长度自洽
///  · 格式能被游戏侧识别（BC7 / BC3）
/// --deep 时还会真正解码第 0 级 mip，确认 Alpha 通道没有在压缩中丢失。
///
/// 发现顺序：输入 .atlas → 直接按 atlas；输入目录且有 dds_packer_manifest.json → 按清单校验
/// --out-dir 产物；否则按目录里的 .atlas 就地校验（旧行为）。
/// </summary>
internal static class Verifier
{
    private sealed class Target
    {
        public string SourcePng;
        public AtlasPageInfo Page;
        public string AtlasPath;
        public string OutputPath; // 清单给出的精确产物路径；null = 按 SourcePng 旁的文件名规则探测
        public string Label;
    }

    public static int Run(string input, bool deep)
    {
        var targets = new List<Target>();

        if (!TryDiscover(input, targets))
            return 1;

        if (targets.Count == 0)
        {
            Log.Error("没有找到可校验的页面。");
            return 1;
        }

        int pass = 0, fail = 0;
        Console.WriteLine($"校验 {targets.Count} 个页面（--deep {(deep ? "开" : "关")}）");
        Console.WriteLine(new string('-', 78));

        foreach (var t in targets)
        {
            string label = string.IsNullOrEmpty(t.Label) ? Path.GetFileName(t.SourcePng ?? "") : t.Label;
            try
            {
                if (t.Page == null || t.Page.Width <= 0 || t.Page.Height <= 0)
                {
                    Console.WriteLine($"FAIL  {label}  尺寸基准非法（清单或 atlas 缺少合法 size）");
                    fail++;
                    continue;
                }

                string source;
                if (!string.IsNullOrEmpty(t.OutputPath))
                {
                    source = t.OutputPath;
                }
                else
                {
                    string png = t.SourcePng ?? "";
                    string ddsZstd = png + ".dds.zstd";
                    string ddsRaw = png + ".dds";
                    source = File.Exists(ddsZstd) ? ddsZstd
                        : File.Exists(ddsRaw) ? ddsRaw
                        : File.Exists(Path.ChangeExtension(png, ".dds.zstd")) ? Path.ChangeExtension(png, ".dds.zstd")
                        : File.Exists(Path.ChangeExtension(png, ".dds")) ? Path.ChangeExtension(png, ".dds")
                        : null;

                    if (source == null)
                    {
                        Console.WriteLine($"FAIL  {label}  缺少 {Path.GetFileName(ddsZstd)}");
                        fail++;
                        continue;
                    }
                }

                if (!File.Exists(source))
                {
                    Console.WriteLine($"FAIL  {label}  缺少产物 {source}");
                    fail++;
                    continue;
                }

                byte[] dds = ReadDds(source, t.Page.Width, t.Page.Height);
                var info = DdsFile.Parse(dds);

                var problems = new List<string>();
                if (!info.DimensionsValid) problems.Add(info.HeaderProblem ?? "尺寸非法");
                if (info.DimensionsValid && (info.Width != t.Page.Width || info.Height != t.Page.Height))
                    problems.Add($"尺寸不符：DDS {info.Width}x{info.Height} vs atlas {t.Page.Width}x{t.Page.Height}");
                if (info.HeaderProblem == null && !info.PayloadMatches)
                    problems.Add($"mip 数据长度不符：实际 {info.PayloadLength} vs 期望 {info.ExpectedPayloadLength}");
                if (info.MipCount < 1) problems.Add("mip 数为 0");
                if (info.HeaderProblem == null && !info.IsBc7 && info.FormatName != "BC3/DXT5")
                    problems.Add($"格式 {info.FormatName} 不是 BC7/DXT5");

                string alphaNote = "";
                if (deep && problems.Count == 0)
                {
                    alphaNote = DeepAlphaCheck(t.SourcePng, dds, info, problems);
                }

                if (problems.Count == 0)
                {
                    Console.WriteLine($"PASS  {label}  {info.Width}x{info.Height} {info.FormatName} " +
                                      $"mips={info.MipCount} dds={dds.Length / 1024.0:F0}KB{alphaNote}");
                    pass++;
                }
                else
                {
                    Console.WriteLine($"FAIL  {label}  " + string.Join("；", problems));
                    fail++;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAIL  {label}  {ex.Message}");
                fail++;
            }
        }

        Console.WriteLine(new string('-', 78));
        Console.WriteLine($"校验结果：通过 {pass}，失败 {fail}");
        return fail == 0 ? 0 : 1;
    }

    private static string DeepAlphaCheck(string pngPath, byte[] dds, DdsInfo info, List<string> problems)
    {
        if (string.IsNullOrEmpty(pngPath) || !File.Exists(pngPath))
        {
            problems.Add("缺少源 PNG，无法做 --deep 对比");
            return "";
        }

        var sourceImage = PngCodec.Decode(pngPath);
        if (sourceImage.Width == info.Width && sourceImage.Height == info.Height)
        {
            // 尺寸一致，直接比较
        }
        else if (sourceImage.Width <= info.Width && sourceImage.Height <= info.Height)
        {
            // --pad 产物：源 PNG 比 atlas/DDS 小，按打包时的规则右下补透明后再比较。
            sourceImage = sourceImage.PadTo(info.Width, info.Height);
        }
        else
        {
            problems.Add($"PNG {sourceImage.Width}x{sourceImage.Height} 比 DDS {info.Width}x{info.Height} 大，无法对比");
            return "";
        }

        var srcAlpha = sourceImage.GetAlphaStats();
        if (!srcAlpha.HasAlpha)
            return "  alpha=不透明源图";

        int level0 = DdsFile.LevelBytes(info.Width, info.Height, info.BlockSize);
        var payload = new byte[level0];
        Buffer.BlockCopy(dds, info.DataOffset, payload, 0, level0);

        var format = info.IsBc7 ? CompressionFormat.Bc7 : (info.BlockSize == 8 ? CompressionFormat.Bc1 : CompressionFormat.Bc3);
        var decoded = new BcDecoder().DecodeRaw(payload, info.Width, info.Height, format);

        long semi = 0;
        long error = 0;
        int minA = 255;
        for (int y = 0; y < info.Height; y++)
        {
            for (int x = 0; x < info.Width; x++)
            {
                int i = y * info.Width + x;
                int a = decoded[i].a;
                if (a < minA) minA = a;
                if (a > 0 && a < 255) semi++;
                int sa = sourceImage.Pixels[i * 4 + 3];
                error += Math.Abs(a - sa);
            }
        }

        double avgError = (double)error / (info.Width * info.Height);
        if (minA >= 255)
            problems.Add("源图有 Alpha，但解码结果全不透明（Alpha 丢失）");
        else if (avgError > 24)
            problems.Add($"Alpha 平均误差 {avgError:F1} 偏大（可能编码异常）");

        return $"  alpha: 最小 {minA}, 半透明 {semi} px, 平均误差 {avgError:F1}";
    }

    private static byte[] ReadDds(string path, int atlasW, int atlasH)
    {
        byte[] raw = File.ReadAllBytes(path);
        if (!path.EndsWith(".zstd", StringComparison.OrdinalIgnoreCase)) return raw;

        // 生成器写满整条 mip 链，这里给一个足够大的上限
        int mipCount = DdsFile.MipCountFor(atlasW, atlasH);
        long cap = DdsFile.HeaderSize + DdsFile.Dx10HeaderSize + DdsFile.PayloadBytes(atlasW, atlasH, mipCount, 16);
        cap = cap * 2 + 1024 * 1024;
        return ZstdCodec.Decompress(raw, (int)Math.Min(cap, int.MaxValue));
    }

    private static bool TryDiscover(string input, List<Target> targets)
    {
        if (File.Exists(input))
        {
            string ext = Path.GetExtension(input).ToLowerInvariant();
            if (ext == ".atlas")
            {
                AddAtlas(input, targets);
                return true;
            }
            Log.Error($"verify 只接受目录或 .atlas 文件: {input}");
            return false;
        }

        if (!Directory.Exists(input))
        {
            Log.Error($"路径不存在: {input}");
            return false;
        }

        string root = Path.GetFullPath(input);

        // --out-dir 产物目录：有清单就按清单校验（不依赖源目录里的 atlas/PNG）。
        if (ManifestStore.Exists(root))
        {
            PackManifest manifest;
            try
            {
                manifest = ManifestStore.Load(root);
            }
            catch (Exception ex)
            {
                Log.Error($"输出清单无效: {ex.Message}");
                return false;
            }

            if (manifest.Entries.Count == 0)
            {
                Log.Error("输出清单里没有任何条目，无法校验。");
                return false;
            }

            foreach (var e in manifest.Entries)
            {
                string outPath = Path.GetFullPath(Path.Combine(root, e.Output));
                string png = string.IsNullOrEmpty(e.SourcePng) ? null : Path.GetFullPath(Path.Combine(root, e.SourcePng));
                targets.Add(new Target
                {
                    SourcePng = png,
                    AtlasPath = string.IsNullOrEmpty(e.Atlas) ? null : Path.GetFullPath(Path.Combine(root, e.Atlas)),
                    OutputPath = outPath,
                    Page = new AtlasPageInfo
                    {
                        Name = e.Page ?? "",
                        Width = e.Width,
                        Height = e.Height,
                        HasSize = e.Width > 0 && e.Height > 0
                    },
                    Label = Path.GetFileName(outPath)
                });
            }
            return true;
        }

        var atlases = Directory.EnumerateFiles(root, "*.atlas", SearchOption.AllDirectories).ToList();
        if (atlases.Count == 0)
        {
            Log.Error("目录里没有 .atlas，也没有 dds_packer_manifest.json：无法确认尺寸红线，拒绝盲目校验。" +
                      "（对 --out-dir 产物请确认输出目录里有打包时生成的输出清单）");
            return false;
        }

        foreach (var atlas in atlases) AddAtlas(atlas, targets);
        return true;
    }

    private static void AddAtlas(string atlasPath, List<Target> targets)
    {
        var atlas = AtlasInfo.Load(atlasPath);
        string dir = Path.GetDirectoryName(Path.GetFullPath(atlasPath));
        foreach (var page in atlas.Pages)
        {
            if (!page.HasSize)
            {
                Log.Warn($"{Path.GetFileName(atlasPath)} 里的页 '{page.Name}' 缺少合法的 size，已忽略");
                continue;
            }
            string png = ResolvePng(dir, page.Name);
            string pngPath = png ?? Path.Combine(dir, page.Name);
            targets.Add(new Target
            {
                SourcePng = pngPath,
                Page = page,
                AtlasPath = atlasPath,
                OutputPath = null,
                Label = Path.GetFileName(pngPath)
            });
        }
    }

    private static string ResolvePng(string dir, string pageName)
    {
        string direct = Path.Combine(dir, pageName);
        if (File.Exists(direct)) return Path.GetFullPath(direct);

        string nameOnly = Path.GetFileName(pageName);
        if (Directory.Exists(dir))
            foreach (var f in Directory.EnumerateFiles(dir))
                if (string.Equals(Path.GetFileName(f), nameOnly, StringComparison.OrdinalIgnoreCase))
                    return Path.GetFullPath(f);

        return null;
    }
}
