using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using BCnEncoder.Encoder;

namespace DdsPacker;

internal sealed class PackOptions
{
    public bool Bc7 = true;
    public CompressionQuality Quality = CompressionQuality.Balanced;
    /// <summary>BC7 快速编码器版本：v7（当前默认，V6 等价加速版，同机同 JIT 输出逐字节一致）、v6（性价比档：基于 v5 校准核心、模式 4 候选裁剪；固定语料实测整图 PSNR ≥ v2，不保证任意输入/逐块）、v2（纯模式 6）、v3（模式 6+4 混合、确定性）、v4（平衡档）、v5（官方权重表校准档）、v8（分段预算 MoE 稀疏专家档，需显式指定）。</summary>
    public string Encoder = "v7";
    public int ZstdLevel = 3;
    public bool WriteZstd = true;
    public bool KeepDds = false;
    public string OutDir;
    public bool Pad;
    public bool AllowNpot;
    public bool Overwrite;
    public bool DryRun;
    public bool Profile;
    public bool Mipmaps = true;
    public bool SkipMissing;
    public bool StripExtension;
}

internal sealed class PackStats
{
    public int Succeeded;
    public int Skipped;
    public int Failed;
    public long InputBytes;
    public long OutputBytes;
    public readonly List<string> Errors = new();
    // --profile 分阶段累计毫秒：[0] PNG inflate [1] unfilter [2] 转 RGBA [3] PNG 读文件+块解析/CRC
    // [4] mip 生成 [5] 编码器 [6] DDS 构建+头部自检 [7] zstd [8] 写盘 [9] 其它
    public readonly double[] ProfileMs = new double[10];
}

internal sealed class PageJob
{
    public string AtlasPath;
    public AtlasPageInfo Page; // null = 没有 atlas，按 PNG 自身尺寸打包
    public string PngPath;
    public string BaseDir;
}

internal static class Packer
{
    public static int Pack(string input, PackOptions opts)
    {
        var stats = new PackStats();
        var sw = Stopwatch.StartNew();
        var jobs = new List<PageJob>();
        string outDir = string.IsNullOrEmpty(opts.OutDir) ? null : Path.GetFullPath(opts.OutDir);
        var manifestEntries = new List<PackManifestEntry>();

        if (File.Exists(input))
        {
            string ext = Path.GetExtension(input).ToLowerInvariant();
            string dir = Path.GetDirectoryName(Path.GetFullPath(input));
            if (ext == ".atlas") AddAtlasJobs(input, dir, opts, jobs, stats);
            else if (ext == ".png") jobs.Add(new PageJob { PngPath = Path.GetFullPath(input), BaseDir = dir });
            else
            {
                Log.Error($"不支持的文件类型: {input}（只接受 .atlas / .png / 目录）");
                return 1;
            }
        }
        else if (Directory.Exists(input))
        {
            string root = Path.GetFullPath(input);
            var atlases = Directory.EnumerateFiles(root, "*.atlas", SearchOption.AllDirectories)
                                   .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                                   .ToList();

            if (atlases.Count > 0)
            {
                foreach (var atlas in atlases)
                    AddAtlasJobs(atlas, root, opts, jobs, stats);
            }
            else
            {
                var pngs = Directory.EnumerateFiles(root, "*.png", SearchOption.AllDirectories)
                                    .Where(p => !p.EndsWith(".dds.png", StringComparison.OrdinalIgnoreCase))
                                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                                    .ToList();
                if (pngs.Count == 0)
                {
                    Log.Error($"目录里既没有 .atlas 也没有 .png: {root}");
                    return 1;
                }
                Log.Warn("目录里没有 .atlas：将按 PNG 自身尺寸打包。");
                Log.Warn("注意：这绕过了「尺寸必须等于 .atlas 的 size」这条红线，只适合已知尺寸一致的情况。");
                foreach (var png in pngs)
                    jobs.Add(new PageJob { PngPath = png, BaseDir = root });
            }
        }
        else
        {
            Log.Error($"路径不存在: {input}");
            return 1;
        }

        if (jobs.Count == 0)
        {
            Log.Error("没有任何可打包的页面。");
            return 1;
        }

        Console.WriteLine($"共 {jobs.Count} 张纹理待处理，格式 {(opts.Bc7 ? "BC7" : "BC3/DXT5")}，" +
                          $"mipmap {(opts.Mipmaps ? "开" : "关")}，zstd 等级 {opts.ZstdLevel}");
        Console.WriteLine(new string('-', 78));

        int index = 0;
        foreach (var job in jobs)
        {
            index++;
            try
            {
                PackOne(job, opts, stats, index, jobs.Count, outDir, manifestEntries);
            }
            catch (Exception ex)
            {
                stats.Failed++;
                string msg = $"{Path.GetFileName(job.PngPath)}: {ex.Message}";
                stats.Errors.Add(msg);
                Log.Error($"[{index}/{jobs.Count}] {msg}");
            }
        }

        if (outDir != null && !opts.DryRun)
        {
            try
            {
                ManifestStore.SaveMerged(outDir, manifestEntries);
            }
            catch (Exception ex)
            {
                string msg = $"写输出清单 {ManifestStore.FileName} 失败: {ex.Message}";
                stats.Failed++;
                stats.Errors.Add(msg);
                Log.Error(msg);
            }
        }

        sw.Stop();
        Console.WriteLine(new string('-', 78));
        Console.WriteLine($"完成：成功 {stats.Succeeded}，跳过 {stats.Skipped}，失败 {stats.Failed}，用时 {sw.Elapsed.TotalSeconds:F1}s");
        if (opts.Profile) PrintProfile(stats, opts);

        if (stats.OutputBytes > 0)
        {
            double inMb = stats.InputBytes / 1024.0 / 1024.0;
            double outMb = stats.OutputBytes / 1024.0 / 1024.0;
            Console.WriteLine($"读入 PNG {inMb:F1} MB → 输出 {outMb:F1} MB");
        }

        if (stats.Errors.Count > 0)
        {
            Console.WriteLine("失败列表：");
            foreach (var e in stats.Errors) Console.WriteLine("  - " + e);
        }

        return stats.Failed > 0 ? 1 : 0;
    }

    private static void AddAtlasJobs(string atlasPath, string baseDir, PackOptions opts, List<PageJob> jobs, PackStats stats)
    {
        AtlasInfo atlas;
        try
        {
            atlas = AtlasInfo.Load(atlasPath);
        }
        catch (Exception ex)
        {
            Log.Error($"读取 atlas 失败 {atlasPath}: {ex.Message}");
            stats.Failed++;
            return;
        }

        string atlasDir = Path.GetDirectoryName(Path.GetFullPath(atlasPath));

        foreach (var bad in atlas.Pages)
        {
            if (!bad.HasSize)
                Log.Warn($"{Path.GetFileName(atlasPath)} 里的页 '{bad.Name}' 缺少合法的 size，已忽略（请检查 atlas 是否完整）");
        }

        if (!atlas.ValidPages.Any())
        {
            string msg = $"{Path.GetFileName(atlasPath)} 里没有任何带合法 size 的页";
            Log.Error(msg);
            stats.Errors.Add(msg);
            stats.Failed++;
            return;
        }

        foreach (var page in atlas.ValidPages)
        {
            string png = ResolvePagePng(atlasDir, page.Name, baseDir);
            if (png == null)
            {
                string msg = $"{Path.GetFileName(atlasPath)} 里的页 '{page.Name}' 找不到对应 PNG（应在 {atlasDir}）";
                if (opts.SkipMissing)
                {
                    Log.Warn(msg + " —— 已按 --skip-missing 跳过");
                    stats.Skipped++;
                }
                else
                {
                    Log.Error(msg);
                    stats.Errors.Add(msg);
                    stats.Failed++;
                }
                continue;
            }

            jobs.Add(new PageJob
            {
                AtlasPath = atlasPath,
                Page = page,
                PngPath = png,
                BaseDir = baseDir
            });
        }
    }

    private static string ResolvePagePng(string atlasDir, string pageName, string baseDir)
    {
        // 1) 常规：atlas 同目录下的页名
        string direct = Path.Combine(atlasDir, pageName);
        if (File.Exists(direct)) return Path.GetFullPath(direct);

        // 2) 页名没带扩展名时补 .png
        if (!pageName.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            string withExt = Path.Combine(atlasDir, pageName + ".png");
            if (File.Exists(withExt)) return Path.GetFullPath(withExt);
        }

        // 3) 同目录大小写不敏感
        string nameOnly = Path.GetFileName(pageName);
        if (Directory.Exists(atlasDir))
        {
            foreach (var f in Directory.EnumerateFiles(atlasDir))
                if (string.Equals(Path.GetFileName(f), nameOnly, StringComparison.OrdinalIgnoreCase))
                    return Path.GetFullPath(f);
        }

        // 4) 退而求其次：在输入根目录里递归找同名文件。
        //    收集全部候选后排序：唯一才静默采用；多个时报警告并固定取第一个，避免枚举顺序导致偶发选错。
        if (Directory.Exists(baseDir))
        {
            var matches = Directory.EnumerateFiles(baseDir, "*", SearchOption.AllDirectories)
                .Where(f => string.Equals(Path.GetFileName(f), nameOnly, StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetFullPath)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (matches.Count == 1) return matches[0];
            if (matches.Count > 1)
            {
                Log.Warn($"页 '{pageName}' 在 {baseDir} 下找到 {matches.Count} 个同名 PNG，按路径排序取第一个；" +
                         $"推荐把 PNG 放到 atlas 同目录（{atlasDir}）以消除歧义: " + string.Join(" | ", matches));
                return matches[0];
            }
        }

        return null;
    }

    private static void PackOne(PageJob job, PackOptions opts, PackStats stats, int index, int total,
                                string outDir, List<PackManifestEntry> manifestEntries)
    {
        string tag = $"[{index}/{total}] {Path.GetFileName(job.PngPath)}";
        string ddsPath = OutputPath(job, opts, zstd: false);
        string zstdPath = OutputPath(job, opts, zstd: true);
        string primaryPath = opts.WriteZstd ? zstdPath : ddsPath;

        // 只有本次要求的所有产物都存在才算“已存在可跳过”：--keep-dds 时缺 .dds 仍要重新生成。
        bool needDds = opts.KeepDds || !opts.WriteZstd;
        bool needZstd = opts.WriteZstd;
        bool allOutputsExist = (!needDds || File.Exists(ddsPath)) && (!needZstd || File.Exists(zstdPath));
        if (!opts.Overwrite && allOutputsExist)
        {
            Log.Info($"{tag} 已存在，跳过（--overwrite 可覆盖）");
            stats.Skipped++;
            int skipW = 0, skipH = 0;
            if (job.Page != null) { skipW = job.Page.Width; skipH = job.Page.Height; }
            else PngCodec.TryReadSize(job.PngPath, out skipW, out skipH);
            if (skipW > 0 && skipH > 0)
                RecordManifest(job, outDir, manifestEntries, primaryPath, skipW, skipH);
            return;
        }

        var sw = Stopwatch.StartNew();
        var pngBytes = new FileInfo(job.PngPath).Length;
        Stopwatch prof = opts.Profile ? Stopwatch.StartNew() : null;
        RgbaImage image;
        double pngDecodeMs = 0, inflateMs = 0, unfilterMs = 0, expandMs = 0;
        if (opts.Profile)
        {
            PngCodec.Profile = true;
            try { image = PngCodec.Decode(job.PngPath); }
            finally { PngCodec.Profile = false; }
            pngDecodeMs = prof.Elapsed.TotalMilliseconds;
            inflateMs = Math.Max(0, PngCodec.LastInflateMs);
            unfilterMs = Math.Max(0, PngCodec.LastUnfilterMs);
            expandMs = Math.Max(0, PngCodec.LastExpandMs);
        }
        else
        {
            image = PngCodec.Decode(job.PngPath);
        }

        int targetW = image.Width, targetH = image.Height;
        if (job.Page != null)
        {
            targetW = job.Page.Width;
            targetH = job.Page.Height;

            if (image.Width != targetW || image.Height != targetH)
            {
                if (opts.Pad && image.Width <= targetW && image.Height <= targetH)
                {
                    Log.Warn($"{tag} PNG {image.Width}x{image.Height} != atlas {targetW}x{targetH}，按 --pad 用透明像素补齐");
                    image = image.PadTo(targetW, targetH);
                }
                else
                {
                    throw new InvalidDataException(
                        $"PNG 尺寸 {image.Width}x{image.Height} 与 .atlas 的 size {targetW}x{targetH} 不一致。" +
                        (opts.Pad ? "（PNG 比 atlas 大，无法安全补齐）" : "用 --pad 可自动补透明边（仅限 PNG 更小的情况）"));
                }
            }
        }
        else
        {
            Log.Warn($"{tag} 没有 .atlas，使用 PNG 自身尺寸 {targetW}x{targetH}");
        }

        if ((targetW & 3) != 0 || (targetH & 3) != 0)
        {
            if (!opts.AllowNpot)
                throw new InvalidDataException(
                    $"尺寸 {targetW}x{targetH} 不是 4 的倍数，BC7/DXT5 块压缩无法安全使用。" +
                    "请让图集导出工具按 4 的倍数出图，或加 --allow-npot 强行打包（Unity 可能拒绝）。");
            Log.Warn($"{tag} 尺寸 {targetW}x{targetH} 不是 4 的倍数，--allow-npot 强行打包");
        }

        var alpha = image.GetAlphaStats();
        string pma = job.Page?.Premultiplied == true ? "预乘" : "直通";

        double mipMs = 0, encodeMs = 0, ddsMs = 0, zstdMs = 0, writeMs = 0;
        if (prof != null) prof.Restart();
        var mips = BuildMipChain(image, job.Page?.Premultiplied == true, opts.Mipmaps);
        if (prof != null) { mipMs = prof.Elapsed.TotalMilliseconds; prof.Restart(); }
        var levels = new List<byte[]>(mips.Count);
        var encoder = new BlockEncoder(opts.Bc7, opts.Quality, opts.Encoder);
        foreach (var mip in mips)
            levels.Add(encoder.EncodeLevel(mip.Pixels, mip.Width, mip.Height));
        if (prof != null) { encodeMs = prof.Elapsed.TotalMilliseconds; prof.Restart(); }

        byte[] dds = DdsFile.Build(opts.Bc7, targetW, targetH, levels, job.Page?.Premultiplied == true);

        // 写完前先自检头部，防止“文件写出来了但尺寸是错的”这种最致命的问题
        var check = DdsFile.Parse(dds);
        if (!check.DimensionsValid || check.Width != targetW || check.Height != targetH || !check.PayloadMatches)
            throw new InvalidOperationException(
                $"内部自检失败：头部 {check.Width}x{check.Height} mips={check.MipCount} " +
                $"payload={check.PayloadLength}/{check.ExpectedPayloadLength}");
        if (prof != null) { ddsMs = prof.Elapsed.TotalMilliseconds; prof.Restart(); }

        long written = dds.Length;
        if (!opts.DryRun)
        {
            if (opts.KeepDds || !opts.WriteZstd) WriteAtomic(ddsPath, dds);
            if (prof != null) { writeMs += prof.Elapsed.TotalMilliseconds; prof.Restart(); }
            if (opts.WriteZstd)
            {
                byte[] compressed = ZstdCodec.Compress(dds, opts.ZstdLevel);
                if (prof != null) { zstdMs = prof.Elapsed.TotalMilliseconds; prof.Restart(); }
                WriteAtomic(zstdPath, compressed);
                if (prof != null) writeMs += prof.Elapsed.TotalMilliseconds;
                written = compressed.Length;
            }
            stats.OutputBytes += written;
        }

        stats.InputBytes += pngBytes;
        stats.Succeeded++;
        RecordManifest(job, outDir, manifestEntries, primaryPath, targetW, targetH);
        sw.Stop();
        if (prof != null)
        {
            double pngOtherMs = Math.Max(0, pngDecodeMs - inflateMs - unfilterMs - expandMs);
            double named = inflateMs + unfilterMs + expandMs + pngOtherMs + mipMs + encodeMs + ddsMs + zstdMs + writeMs;
            stats.ProfileMs[0] += inflateMs;
            stats.ProfileMs[1] += unfilterMs;
            stats.ProfileMs[2] += expandMs;
            stats.ProfileMs[3] += pngOtherMs;
            stats.ProfileMs[4] += mipMs;
            stats.ProfileMs[5] += encodeMs;
            stats.ProfileMs[6] += ddsMs;
            stats.ProfileMs[7] += zstdMs;
            stats.ProfileMs[8] += writeMs;
            stats.ProfileMs[9] += Math.Max(0, sw.Elapsed.TotalMilliseconds - named);
        }

        double ratio = 100.0 * written / dds.Length;
        string alphaNote = alpha.HasAlpha
            ? $"alpha: 半透明 {alpha.SemiTransparent} px / 全透明 {alpha.FullyTransparent} px"
            : "alpha: 全不透明";

        Console.WriteLine(
            $"{tag} {targetW}x{targetH} {(opts.Bc7 ? "BC7" : "BC3")} mips={levels.Count} " +
            $"DDS {dds.Length / 1024.0:F0}KB → {written / 1024.0:F0}KB ({ratio:F0}%) ({pma}) {alphaNote} {sw.Elapsed.TotalSeconds:F1}s" +
            (opts.DryRun ? " [dry-run]" : ""));
    }

    private static List<RgbaImage> BuildMipChain(RgbaImage source, bool premultiplied, bool withMips)
    {
        var list = new List<RgbaImage> { source };
        if (!withMips) return list;

        var current = source;
        while (current.Width > 1 || current.Height > 1)
        {
            current = current.DownscaleHalf(premultiplied);
            list.Add(current);
        }
        return list;
    }

    private static readonly string[] ProfileLabels =
    {
        "PNG inflate", "PNG unfilter", "PNG → RGBA", "PNG 读文件+块解析/CRC",
        "mip 生成", "编码器（全部 mip）", "DDS 构建+头部自检", "zstd 压缩", "写盘",
        "其它（alpha 统计/尺寸校验/清单等）"
    };

    private static void PrintProfile(PackStats stats, PackOptions opts)
    {
        double total = 0;
        for (int i = 0; i < stats.ProfileMs.Length; i++) total += stats.ProfileMs[i];
        Console.WriteLine();
        Console.WriteLine($"分阶段耗时（--profile，成功页面累计；编码器 {opts.Encoder}，zstd 等级 {opts.ZstdLevel}，" +
                          $"mipmap {(opts.Mipmaps ? "开" : "关")}）：");
        for (int i = 0; i < ProfileLabels.Length; i++)
        {
            double ms = stats.ProfileMs[i];
            double pct = total > 0 ? 100.0 * ms / total : 0;
            Console.WriteLine($"  {ProfileLabels[i]}：{ms:F2} ms（{pct:F1}%）");
        }
        Console.WriteLine($"  合计：{total:F2} ms（100.0%）");
    }

    private static string OutputPath(PageJob job, PackOptions opts, bool zstd)
    {
        string suffix = zstd ? ".dds.zstd" : ".dds";
        string baseName = opts.StripExtension
            ? Path.GetFileNameWithoutExtension(job.PngPath)
            : Path.GetFileName(job.PngPath);
        string fileName = baseName + suffix;

        if (string.IsNullOrEmpty(opts.OutDir))
        {
            // 就地输出到 PNG 旁边（否则 --strip-ext 会被忽略）
            string dir = Path.GetDirectoryName(job.PngPath);
            return string.IsNullOrEmpty(dir) ? fileName : Path.Combine(dir, fileName);
        }

        string relativeDir;
        try { relativeDir = Path.GetRelativePath(job.BaseDir, Path.GetDirectoryName(job.PngPath)); }
        catch { relativeDir = "."; }

        if (relativeDir == "." || relativeDir.StartsWith("..")) relativeDir = "";
        return Path.Combine(Path.GetFullPath(opts.OutDir), relativeDir, fileName);
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string tmp = path + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>记录一条 --out-dir 输出清单条目（outDir 为空时不做任何事）。</summary>
    private static void RecordManifest(PageJob job, string outDir, List<PackManifestEntry> entries,
                                       string primaryPath, int width, int height)
    {
        if (outDir == null || entries == null) return;
        try
        {
            entries.Add(new PackManifestEntry
            {
                Output = Path.GetRelativePath(outDir, primaryPath),
                SourcePng = Path.GetRelativePath(outDir, job.PngPath),
                Atlas = job.AtlasPath != null ? Path.GetRelativePath(outDir, job.AtlasPath) : null,
                Page = job.Page?.Name,
                Width = width,
                Height = height
            });
        }
        catch (Exception ex)
        {
            Log.Warn($"记录输出清单条目失败（不影响打包）: {ex.Message}");
        }
    }
}
