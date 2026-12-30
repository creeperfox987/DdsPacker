using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;

namespace DdsPacker;

/// <summary>
/// 自带回归测试：不需要游戏资源，自己造 PNG + .atlas，跑完整条
/// PNG → BC7/DXT5 → DDS → zstd → 读回校验 的链路。
/// 玩家在没条件进游戏验证时，跑这个就能确认打包器本身是好的。
/// </summary>
internal static class SelfTest
{
    private static int _failures;

    public static int Run(bool perf = false)
    {
        _failures = 0;
        string root = Path.Combine(Path.GetTempPath(), "dds_packer_selftest_" + Environment.ProcessId);
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);

        Console.WriteLine("== DdsPacker 自检 ==");
        Console.WriteLine("临时目录: " + root);
        Console.WriteLine();

        try
        {
            var src = new RgbaImage(128, 128);
            var opaque = new RgbaImage(64, 64);
            var small = new RgbaImage(300, 200);
            var npot = new RgbaImage(302, 200);

            FillGradient(src, withAlpha: true, transparentBorder: 6);
            FillGradient(opaque, withAlpha: false, transparentBorder: 0);
            FillGradient(small, withAlpha: false, transparentBorder: 0);
            FillGradient(npot, withAlpha: false, transparentBorder: 0);

            // ---------------- 场景 A：BC7 + mipmap + 多页 atlas ----------------
            string a = Path.Combine(root, "bc7");
            Directory.CreateDirectory(a);
            PngCodec.Write(Path.Combine(a, "alpha.png"), src);
            PngCodec.Write(Path.Combine(a, "opaque.png"), opaque);
            PngCodec.Write(Path.Combine(a, "premul.png"), opaque);
            File.WriteAllText(Path.Combine(a, "sheet.atlas"), BuildAtlas(
                ("alpha.png", 128, 128, false),
                ("opaque.png", 64, 64, false),
                ("premul.png", 64, 64, true)));

            int rc = Packer.Pack(a, new PackOptions { Bc7 = true, ZstdLevel = 3, KeepDds = true });
            Check("BC7 打包成功", rc == 0, $"退出码 {rc}");

            string alphaZstd = Path.Combine(a, "alpha.png.dds.zstd");
            Check("生成 .dds.zstd", File.Exists(alphaZstd));

            if (File.Exists(alphaZstd))
            {
                byte[] dds = ZstdCodec.Decompress(File.ReadAllBytes(alphaZstd), 32 * 1024 * 1024);
                var info = DdsFile.Parse(dds);
                Check("BC7 头部可解析", info.HeaderProblem == null, info.HeaderProblem ?? "");
                Check("BC7 尺寸 == atlas 128x128", info.Width == 128 && info.Height == 128, $"{info.Width}x{info.Height}");
                Check("BC7 mip 链完整", info.MipCount == 8, $"mips={info.MipCount}");
                Check("BC7 mip 数据自洽", info.PayloadMatches, $"{info.PayloadLength}/{info.ExpectedPayloadLength}");

                var (avgErr, minA, semi) = DecodeAlpha(dds, info, src);
                Check("BC7 保留 Alpha", minA < 128 && semi > 0, $"最小 alpha={minA}, 半透明={semi}, 平均误差={avgErr:F1}");
                Check("BC7 Alpha 精度", avgErr < 10, $"平均误差={avgErr:F1}");

                double colorErr = ColorError(dds, info, src);
                Check("BC7 颜色误差", colorErr < 12, $"平均误差={colorErr:F1}");

                // 用第三方解析器（BCnEncoder）独立读一遍我们写的 DDS 头，
                // 避免“自己的写入器和自己的解析器一起错”这种自洽假象
                string rawDdsPath = Path.Combine(a, "alpha.png.dds");
                if (File.Exists(rawDdsPath))
                {
                    using var fs = File.OpenRead(rawDdsPath);
                    var parsed = BCnEncoder.Shared.ImageFiles.DdsFile.Load(fs);
                    Check("第三方解析器认可 DDS 头",
                        parsed.header.dwWidth == 128 && parsed.header.dwHeight == 128,
                        $"{parsed.header.dwWidth}x{parsed.header.dwHeight}");
                    Check("第三方解析器认可 mip 数", parsed.header.dwMipMapCount == 8,
                        $"mips={parsed.header.dwMipMapCount}");
                }
                else
                {
                    Check("保留 .dds 供第三方解析", false, "没有生成 .dds");
                }
            }

            string opaqueZstd = Path.Combine(a, "opaque.png.dds.zstd");
            if (File.Exists(opaqueZstd))
            {
                byte[] dds = ZstdCodec.Decompress(File.ReadAllBytes(opaqueZstd), 32 * 1024 * 1024);
                var info = DdsFile.Parse(dds);
                var (_, minA, _) = DecodeAlpha(dds, info, opaque);
                // BCnEncoder 的解码器在 255 上会有 1 的浮点取整误差（GPU 上精确为 255），
                // 所以这里允许 253+，真正要防的是 alpha 被整体丢失/压成半透明。
                Check("不透明图保持不透明", minA >= 253, $"最小 alpha={minA}");
            }

            Check("pma 页也能打包", File.Exists(Path.Combine(a, "premul.png.dds.zstd")));

            // ---------------- 场景 B：DXT5 ----------------
            string b = Path.Combine(root, "dxt5");
            Directory.CreateDirectory(b);
            PngCodec.Write(Path.Combine(b, "alpha.png"), src);
            File.WriteAllText(Path.Combine(b, "sheet.atlas"), BuildAtlas(("alpha.png", 128, 128, false)));

            int rcB = Packer.Pack(b, new PackOptions { Bc7 = false, ZstdLevel = 3 });
            Check("DXT5 打包成功", rcB == 0, $"退出码 {rcB}");

            string dxt5Path = Path.Combine(b, "alpha.png.dds.zstd");
            if (File.Exists(dxt5Path))
            {
                byte[] dds = ZstdCodec.Decompress(File.ReadAllBytes(dxt5Path), 32 * 1024 * 1024);
                var info = DdsFile.Parse(dds);
                Check("DXT5 头部格式", info.FormatName == "BC3/DXT5", info.FormatName);
                Check("DXT5 尺寸 == atlas", info.Width == 128 && info.Height == 128, $"{info.Width}x{info.Height}");
                Check("DXT5 mip 数据自洽", info.PayloadMatches, $"{info.PayloadLength}/{info.ExpectedPayloadLength}");

                var (avgErr, minA, semi) = DecodeAlpha(dds, info, src);
                Check("DXT5 保留 Alpha", minA < 128 && semi > 0, $"最小 alpha={minA}, 半透明={semi}, 平均误差={avgErr:F1}");
                Check("DXT5 Alpha 精度可接受", avgErr < 30, $"平均误差={avgErr:F1}");

                double colorErr = ColorError(dds, info, src);
                Check("DXT5 颜色误差", colorErr < 20, $"平均误差={colorErr:F1}");
            }

            // ---------------- 场景 C：尺寸不一致 + --pad ----------------
            string c = Path.Combine(root, "pad");
            Directory.CreateDirectory(c);
            PngCodec.Write(Path.Combine(c, "sheet.png"), small);
            File.WriteAllText(Path.Combine(c, "sheet.atlas"), BuildAtlas(("sheet.png", 304, 200, false)));

            int rcNoPad = Packer.Pack(c, new PackOptions { Bc7 = true, ZstdLevel = 3 });
            Check("尺寸不符时默认拒绝", rcNoPad != 0, $"退出码 {rcNoPad}");
            Check("拒绝时不产出文件", !File.Exists(Path.Combine(c, "sheet.png.dds.zstd")));

            int rcPad = Packer.Pack(c, new PackOptions { Bc7 = true, ZstdLevel = 3, Pad = true, Overwrite = true });
            Check("--pad 后打包成功", rcPad == 0, $"退出码 {rcPad}");

            string padPath = Path.Combine(c, "sheet.png.dds.zstd");
            if (File.Exists(padPath))
            {
                byte[] dds = ZstdCodec.Decompress(File.ReadAllBytes(padPath), 32 * 1024 * 1024);
                var info = DdsFile.Parse(dds);
                Check("--pad 后尺寸 == atlas 304x200", info.Width == 304 && info.Height == 200, $"{info.Width}x{info.Height}");

                var decoded = new BcDecoder().DecodeRaw(Slice(dds, info, 0), info.Width, info.Height, CompressionFormat.Bc7);
                int corner = decoded[(info.Height - 1) * info.Width + (info.Width - 1)].a;
                Check("补齐区域是透明像素", corner == 0, $"右下角 alpha={corner}");
            }
            int padVerify = Verifier.Run(c, deep: true);
            Check("--pad 产物 verify --deep 通过", padVerify == 0, $"退出码 {padVerify}");

            // ---------------- 场景 D：非 4 倍数尺寸 ----------------
            string d = Path.Combine(root, "npot");
            Directory.CreateDirectory(d);
            PngCodec.Write(Path.Combine(d, "sheet.png"), npot);
            File.WriteAllText(Path.Combine(d, "sheet.atlas"), BuildAtlas(("sheet.png", 302, 200, false)));

            int rcNpot = Packer.Pack(d, new PackOptions { Bc7 = true, ZstdLevel = 3 });
            Check("非 4 倍数默认拒绝", rcNpot != 0, $"退出码 {rcNpot}");

            int rcNpotForce = Packer.Pack(d, new PackOptions { Bc7 = true, ZstdLevel = 3, AllowNpot = true, Overwrite = true });
            Check("--allow-npot 可强行打包", rcNpotForce == 0, $"退出码 {rcNpotForce}");

            // ---------------- 场景 E：verify ----------------
            int verify = Verifier.Run(a, deep: true);
            Check("verify 通过（BC7 目录）", verify == 0, $"退出码 {verify}");

            int verifyDxt5 = Verifier.Run(b, deep: true);
            Check("verify 通过（DXT5 目录）", verifyDxt5 == 0, $"退出码 {verifyDxt5}");

            // ---------------- 场景 E2：--out-dir 输出清单 / 跳过逻辑 / --strip-ext ----------------
            string eOut = Path.Combine(root, "outdir");
            int rcOut = Packer.Pack(a, new PackOptions { Bc7 = true, ZstdLevel = 3, OutDir = eOut });
            Check("--out-dir 打包成功", rcOut == 0, $"退出码 {rcOut}");
            Check("--out-dir 写出输出清单", File.Exists(Path.Combine(eOut, ManifestStore.FileName)));
            int verifyOut = Verifier.Run(eOut, deep: true);
            Check("verify <out-dir> --deep 通过（按清单）", verifyOut == 0, $"退出码 {verifyOut}");

            string outAlpha = Path.Combine(eOut, "alpha.png.dds.zstd");
            if (File.Exists(outAlpha))
            {
                File.Delete(outAlpha);
                int verifyOutMissing = Verifier.Run(eOut, deep: true);
                Check("清单里产物缺失时 verify 失败", verifyOutMissing != 0, $"退出码 {verifyOutMissing}");

                int rcOutAgain = Packer.Pack(a, new PackOptions { Bc7 = true, ZstdLevel = 3, OutDir = eOut });
                Check("--out-dir 产物缺失时重新生成", rcOutAgain == 0 && File.Exists(outAlpha), $"退出码 {rcOutAgain}");
                int verifyOutAgain = Verifier.Run(eOut, deep: true);
                Check("缺失产物重打包后清单校验再次通过", verifyOutAgain == 0, $"退出码 {verifyOutAgain}");
                Check("跳过的既有产物也保留在清单里",
                    File.Exists(Path.Combine(eOut, "opaque.png.dds.zstd")) && ManifestStore.Load(eOut).Entries.Count == 3,
                    $"条目数 {ManifestStore.Load(eOut).Entries.Count}");
            }

            string keepDir = Path.Combine(root, "keepdds");
            Directory.CreateDirectory(keepDir);
            PngCodec.Write(Path.Combine(keepDir, "sheet.png"), opaque);
            File.WriteAllText(Path.Combine(keepDir, "sheet.atlas"), BuildAtlas(("sheet.png", 64, 64, false)));
            int rcKeep1 = Packer.Pack(keepDir, new PackOptions { Bc7 = true, ZstdLevel = 3, KeepDds = true });
            string keepDds = Path.Combine(keepDir, "sheet.png.dds");
            string keepZstd = keepDds + ".zstd";
            Check("--keep-dds 首次产出 zstd+dds", rcKeep1 == 0 && File.Exists(keepDds) && File.Exists(keepZstd), $"退出码 {rcKeep1}");
            if (File.Exists(keepDds)) File.Delete(keepDds);
            int rcKeep2 = Packer.Pack(keepDir, new PackOptions { Bc7 = true, ZstdLevel = 3, KeepDds = true });
            Check("--keep-dds 缺 dds 时不跳过", rcKeep2 == 0 && File.Exists(keepDds), $"退出码 {rcKeep2}");

            string stripSrc = Path.Combine(root, "stripsrc");
            string stripOut = Path.Combine(root, "stripout");
            Directory.CreateDirectory(stripSrc);
            PngCodec.Write(Path.Combine(stripSrc, "sheet.png"), opaque);
            File.WriteAllText(Path.Combine(stripSrc, "sheet.atlas"), BuildAtlas(("sheet.png", 64, 64, false)));
            int rcStrip = Packer.Pack(stripSrc, new PackOptions { Bc7 = true, ZstdLevel = 3, StripExtension = true, OutDir = stripOut });
            int verifyStrip = rcStrip == 0 ? Verifier.Run(stripOut, deep: true) : -1;
            Check("--strip-ext --out-dir 清单校验通过", rcStrip == 0 && verifyStrip == 0, $"pack={rcStrip} verify={verifyStrip}");

            // ---------------- 场景 F：zstd 往返 / 损坏数据 ----------------
            var rnd = new Random(12345);
            byte[] noise = new byte[100_000];
            rnd.NextBytes(noise);
            byte[] packed = ZstdCodec.Compress(noise, 5);
            byte[] restored = ZstdCodec.Decompress(packed, noise.Length + 1024);
            Check("zstd 往返一致", restored.SequenceEqual(noise), $"{packed.Length} 字节");

            var bad = DdsFile.Parse(new byte[10]);
            Check("垃圾数据不会误判为合法 DDS", bad.HeaderProblem != null, bad.HeaderProblem ?? "");

            // ---------------- 场景 G：v2 编码器 vs v1（回归护栏） ----------------
            // G1 普通渐变图：v2 不得比 v1 差
            double v1Err = EncodedError(Bc7BoxEncoder.Encode(src.Pixels, src.Width, src.Height), src);
            double v2Err = EncodedError(Bc7FastEncoder.Encode(src.Pixels, src.Width, src.Height), src);
            Check("v2 在渐变图上不劣于 v1", v2Err <= v1Err * 1.02, $"v1={v1Err:F2} v2={v2Err:F2}");

            // G2 硬边缘块：取真实立绘里 v1 会“整块褪成灰”的那个 4x4 块平铺成 64x64。
            // 关注 RGB：v1 在这种块上误差约是 v2 的两倍。
            var edge = new RgbaImage(64, 64);
            FillHardEdgeBlock(edge);
            PngCodec.Write(Path.Combine(root, "edge.png"), edge);
            double e1Rgb = EncodedRgbError(Bc7BoxEncoder.Encode(edge.Pixels, edge.Width, edge.Height), edge);
            double e2Rgb = EncodedRgbError(Bc7FastEncoder.Encode(edge.Pixels, edge.Width, edge.Height), edge);
            Check("v2 在硬边缘块上 RGB 误差显著更低", e2Rgb < e1Rgb * 0.75, $"v1={e1Rgb:F2} v2={e2Rgb:F2}");

            // G3 半透明块上的 Alpha 精度：v2 也不得退化
            double a1 = EncodedAlphaError(Bc7BoxEncoder.Encode(src.Pixels, src.Width, src.Height), src);
            double a2 = EncodedAlphaError(Bc7FastEncoder.Encode(src.Pixels, src.Width, src.Height), src);
            Check("v2 的 Alpha 精度不差于 v1", a2 <= a1 * 1.05, $"v1={a1:F2} v2={a2:F2}");

            byte[] v2Blocks = Bc7FastEncoder.Encode(src.Pixels, src.Width, src.Height);
            bool allMode6 = true;
            for (int off = 0; off + 16 <= v2Blocks.Length; off += 16)
            {
                int mode = v2Blocks[off] & 0x7f;
                if (mode != 0x40) { allMode6 = false; break; }
            }
            Check("v2 输出仍是纯模式 6 块", allMode6);
            Check("v2 输出长度正确", v2Blocks.Length == DdsFile.LevelBytes(src.Width, src.Height, 16),
                $"{v2Blocks.Length} 字节");

            // ---------------- 场景 H：v3 编码器（模式 6+4 混合） ----------------
            // H0 黄金向量（精确断言，无拟合参与）：端点固定 颜色 黑→白、alpha 0→255，
            //   索引 uniform：颜色槽 w=21（2bit 流 idx=1 → 84）或 w=27（3bit 流 idx=3 → 108）。
            //   语义（已实证）：selector=0 → 颜色=2bit 流/alpha 槽=3bit 流；selector=1 互换；
            //   rotation 决定 alpha 槽驱动哪个输出通道：0=A、1=R、2=G、3=B。
            Check("模式 4 黄金向量 r0s0 颜色2bit/alpha3bit",
                DecodeBlockText(CraftMode4Vector(0, 0, 1, 3)).Contains("t0=(84,84,84,108)"),
                DecodeBlockText(CraftMode4Vector(0, 0, 1, 3)));
            Check("模式 4 黄金向量 r0s1 颜色3bit/alpha2bit",
                DecodeBlockText(CraftMode4Vector(0, 1, 1, 3)).Contains("t0=(108,108,108,84)"),
                DecodeBlockText(CraftMode4Vector(0, 1, 1, 3)));
            Check("模式 4 黄金向量 r1 alpha槽→R",
                DecodeBlockText(CraftMode4Vector(1, 0, 1, 3)).Contains("t0=(108,84,84,84)"),
                DecodeBlockText(CraftMode4Vector(1, 0, 1, 3)));
            Check("模式 4 黄金向量 r2 alpha槽→G",
                DecodeBlockText(CraftMode4Vector(2, 0, 1, 3)).Contains("t0=(84,108,84,84)"),
                DecodeBlockText(CraftMode4Vector(2, 0, 1, 3)));
            Check("模式 4 黄金向量 r3 alpha槽→B",
                DecodeBlockText(CraftMode4Vector(3, 0, 1, 3)).Contains("t0=(84,84,108,84)"),
                DecodeBlockText(CraftMode4Vector(3, 0, 1, 3)));

            // H1 编码器往返（模式 4 友好夹具：颜色单线 + alpha 独立线），
            //   只测 rotation=0 的两种 selector；r>0 的通道映射已由 H0 黄金向量精确覆盖。
            var sem2 = new byte[16 * 4];
            for (int x = 0; x < 4; x++)
            {
                for (int y = 0; y < 4; y++)
                {
                    int o = (y * 4 + x) * 4;
                    byte v = (byte)(x * 85);
                    sem2[o] = v; sem2[o + 1] = v; sem2[o + 2] = v;   // 颜色 = 灰阶单线
                    sem2[o + 3] = (byte)(255 - x * 85);              // alpha = 反向独立线
                }
            }
            double rt0 = BlockMeanAbsErr(Bc7MultiModeEncoder.EncodeSingleBlockMode4(sem2, 0, 0), sem2);
            double rt1 = BlockMeanAbsErr(Bc7MultiModeEncoder.EncodeSingleBlockMode4(sem2, 0, 1), sem2);
            Check("模式 4 编码往返 r0s0", rt0 < 8.0, $"平均误差 {rt0:F2}");
            Check("模式 4 编码往返 r0s1", rt1 < 8.0, $"平均误差 {rt1:F2}");

            // H2 反相关夹具：块内颜色与 alpha 反方向、两条独立“线”——模式 4 的主场。
            var anti = new RgbaImage(64, 64);
            FillAntiCorrelated(anti);
            double anti2 = EncodedError(Bc7FastEncoder.Encode(anti.Pixels, anti.Width, anti.Height), anti);
            double anti3 = EncodedError(Bc7MultiModeEncoder.Encode(anti.Pixels, anti.Width, anti.Height), anti);
            Check("v3 在反相关 alpha 块上明显优于 v2", anti3 < anti2, $"v2={anti2:F2} v3={anti3:F2}");

            byte[] v3Blocks = Bc7MultiModeEncoder.Encode(anti.Pixels, anti.Width, anti.Height);
            int mode4Count = 0;
            bool headersOk = true;
            for (int off = 0; off + 16 <= v3Blocks.Length; off += 16)
            {
                int b0 = v3Blocks[off] & 0x1f;
                if (b0 == 0x10) mode4Count++;
                else if ((v3Blocks[off] & 0x7f) != 0x40) headersOk = false;
            }
            Check("v3 只输出模式 6/4 块", headersOk);
            Check("v3 在反相关夹具上实际采用了模式 4", mode4Count > 0, $"{mode4Count}/{v3Blocks.Length / 16} 块");

            // H3 整体回归：v3 不劣于 v2（架构上保证：模式 4 仅在误差严格更小时采纳）
            double s2Err = EncodedError(Bc7FastEncoder.Encode(src.Pixels, src.Width, src.Height), src);
            double s3Err = EncodedError(Bc7MultiModeEncoder.Encode(src.Pixels, src.Width, src.Height), src);
            Check("v3 在渐变图上不劣于 v2", s3Err <= s2Err * 1.02, $"v2={s2Err:F2} v3={s3Err:F2}");

            double hAl2 = EncodedAlphaError(Bc7FastEncoder.Encode(edge.Pixels, edge.Width, edge.Height), edge);
            double hAl3 = EncodedAlphaError(Bc7MultiModeEncoder.Encode(edge.Pixels, edge.Width, edge.Height), edge);
            double hE2 = EncodedError(Bc7FastEncoder.Encode(edge.Pixels, edge.Width, edge.Height), edge);
            double hE3 = EncodedError(Bc7MultiModeEncoder.Encode(edge.Pixels, edge.Width, edge.Height), edge);
            Check("v3 在硬边缘块上总误差不劣于 v2", hE3 <= hE2 * 1.02, $"v2={hE2:F2} v3={hE3:F2}");
            // 模式 4 的设计意图：5bit RGB + 独立 6bit alpha，用少量 RGB 精度换 alpha 大幅改善
            Check("v3 在硬边缘块上 Alpha 大幅改善", hAl3 < hAl2 * 0.5, $"v2={hAl2:F2} v3={hAl3:F2}");

            // H4 常量 alpha 回归：alpha 恒定（128）、B 恒定，但 R/G 两个颜色通道各自独立伪随机变化。
            // 旧版“alpha 恒定就跳过模式 4”的门是错的：rotation 能把一条颜色通道放进 alpha 槽、
            // 拿到独立索引流，模式 4 在这类块上应被尝试并明显胜出。
            var constAlpha = new RgbaImage(64, 64);
            FillConstAlphaTwoChannelNoise(constAlpha);
            double constAlpha2 = EncodedError(Bc7FastEncoder.Encode(constAlpha.Pixels, constAlpha.Width, constAlpha.Height), constAlpha);
            byte[] constAlpha3Blocks = Bc7MultiModeEncoder.Encode(constAlpha.Pixels, constAlpha.Width, constAlpha.Height);
            double constAlpha3 = EncodedError(constAlpha3Blocks, constAlpha);
            int constAlphaMode4 = 0;
            for (int off = 0; off < constAlpha3Blocks.Length; off += 16)
                if ((constAlpha3Blocks[off] & 0x1f) == 0x10) constAlphaMode4++;
            Check("常量 alpha 双通道噪声上实际采用模式 4", constAlphaMode4 > 0, $"{constAlphaMode4}/{constAlpha3Blocks.Length / 16} 块");
            Check("常量 alpha 双通道噪声上 v3 明显优于 v2", constAlpha3 < constAlpha2 * 0.5, $"v2={constAlpha2:F2} v3={constAlpha3:F2}");

            // H5 逐块不劣于 v2：v3 的采纳裁决要求规范口径与项目内 BCnEncoder 口径的 SSE 都严格更小，
            // 这里用与 verify/bench 相同的 BCnEncoder 解码逐块核对（不设容差）。
            var fixtures = new (string name, RgbaImage img)[]
            {
                ("渐变", src), ("硬边", edge), ("反相关", anti), ("常量 alpha 双通道噪声", constAlpha)
            };
            int worseBlocks = 0, checkedBlocks = 0, mode6Mismatch = 0;
            double maxOver = 0;
            foreach (var (_, img) in fixtures)
            {
                byte[] blocks2 = Bc7FastEncoder.Encode(img.Pixels, img.Width, img.Height);
                byte[] blocks3 = Bc7MultiModeEncoder.Encode(img.Pixels, img.Width, img.Height);
                for (int k = 0; k + 16 <= blocks3.Length; k += 16)
                    if ((blocks3[k] & 0x7f) == 0x40 && !blocks2.AsSpan(k, 16).SequenceEqual(blocks3.AsSpan(k, 16)))
                        mode6Mismatch++;
                var dec2 = new BcDecoder().DecodeRaw(blocks2, img.Width, img.Height, CompressionFormat.Bc7);
                var dec3 = new BcDecoder().DecodeRaw(blocks3, img.Width, img.Height, CompressionFormat.Bc7);
                int bxCount = (img.Width + 3) / 4, byCount = (img.Height + 3) / 4;
                for (int by = 0; by < byCount; by++)
                {
                    for (int bx = 0; bx < bxCount; bx++)
                    {
                        double e2 = 0, e3 = 0;
                        for (int y = 0; y < 4; y++)
                        {
                            for (int x = 0; x < 4; x++)
                            {
                                int px = Math.Min(bx * 4 + x, img.Width - 1);
                                int py = Math.Min(by * 4 + y, img.Height - 1);
                                int i = py * img.Width + px, o = i * 4;
                                e2 += Sq(dec2[i].r - img.Pixels[o]) + Sq(dec2[i].g - img.Pixels[o + 1])
                                    + Sq(dec2[i].b - img.Pixels[o + 2]) + Sq(dec2[i].a - img.Pixels[o + 3]);
                                e3 += Sq(dec3[i].r - img.Pixels[o]) + Sq(dec3[i].g - img.Pixels[o + 1])
                                    + Sq(dec3[i].b - img.Pixels[o + 2]) + Sq(dec3[i].a - img.Pixels[o + 3]);
                            }
                        }
                        checkedBlocks++;
                        if (e3 > e2 + 1e-9) { worseBlocks++; if (e3 - e2 > maxOver) maxOver = e3 - e2; }
                    }
                }
            }
            Check("v3 逐块 SSE 均不劣于 v2（BCnEncoder 口径，无容差）", worseBlocks == 0,
                $"{checkedBlocks} 块中更差 {worseBlocks} 块，最大超出 {maxOver:F1}");
            Check("v3 未采纳模式 4 的块与 v2 逐字节一致（模式 6 路径未漂移）", mode6Mismatch == 0,
                $"{mode6Mismatch} 块不一致");

            // H6 块缓存无损：关闭缓存编码 vs 开启缓存（冷/热）编码，输出字节必须完全一致（4 个夹具）；
            //    反相关夹具每块内容相同，第二次编码应几乎全部命中缓存（缓存项不新增）。
            int cacheMismatch = 0;
            foreach (var (_, img) in fixtures)
            {
                Bc7MultiModeEncoder.BlockCacheEnabled = false;
                Bc7MultiModeEncoder.ClearBlockCache();
                byte[] noCacheBlocks = Bc7MultiModeEncoder.Encode(img.Pixels, img.Width, img.Height);
                Bc7MultiModeEncoder.BlockCacheEnabled = true;
                Bc7MultiModeEncoder.ClearBlockCache();
                byte[] coldBlocks = Bc7MultiModeEncoder.Encode(img.Pixels, img.Width, img.Height);
                byte[] warmBlocks = Bc7MultiModeEncoder.Encode(img.Pixels, img.Width, img.Height);
                if (!noCacheBlocks.AsSpan().SequenceEqual(coldBlocks) || !coldBlocks.AsSpan().SequenceEqual(warmBlocks))
                    cacheMismatch++;
            }
            Check("v3 块缓存无损（字节一致，4 夹具）", cacheMismatch == 0, $"{cacheMismatch} 个夹具不一致");

            Bc7MultiModeEncoder.BlockCacheEnabled = true;
            Bc7MultiModeEncoder.ClearBlockCache();
            byte[] coldAnti = Bc7MultiModeEncoder.Encode(anti.Pixels, anti.Width, anti.Height);
            long cacheCountCold = Bc7MultiModeEncoder.BlockCacheCount;
            byte[] warmAnti = Bc7MultiModeEncoder.Encode(anti.Pixels, anti.Width, anti.Height);
            long cacheCountWarm = Bc7MultiModeEncoder.BlockCacheCount;
            Check("v3 块缓存生效（热编码不新增缓存项）", cacheCountWarm == cacheCountCold && cacheCountCold > 0,
                $"缓存项 {cacheCountCold} → {cacheCountWarm}");
            Check("v3 块缓存热编码字节一致", coldAnti.AsSpan().SequenceEqual(warmAnti));
            Bc7MultiModeEncoder.ClearBlockCache();

            // ---------------- 场景 I：v4 编码器（平衡档 = 投影索引 + 模式 4 2×2） ----------------
            // I1 逐块（BCn 口径）不劣于 v3 + 双模式 6 块字节一致 + 模式 4 双口径门成立。
            // v4 的索引内核是 float SIMD，输出不再与 v3 逐字节一致 → 验收按统计口径
            // （固定语料总 SSE / PSNR、显著劣化块占比），不再要求逐块不劣或逐字节相同。
            int v4Checked = 0, v4Worse = 0, v4Better = 0, v4Significant = 0;
            int v4Mode4 = 0, v3Mode4 = 0, v4GateTested = 0, v4GateViolations = 0;
            bool v4HeadersOk = true;
            double v4MaxOver = 0, v3SseTotal = 0, v4SseTotal = 0;
            foreach (var (_, img) in fixtures)
            {
                byte[] b3 = Bc7MultiModeEncoder.Encode(img.Pixels, img.Width, img.Height);
                byte[] b4 = Bc7V4Encoder.Encode(img.Pixels, img.Width, img.Height);
                int bxCount = (img.Width + 3) / 4, byCount = (img.Height + 3) / 4;
                double[] e3 = DecodedBlockSse(img, b3);
                double[] e4 = DecodedBlockSse(img, b4);
                for (int by = 0; by < byCount; by++)
                {
                    for (int bx = 0; bx < bxCount; bx++)
                    {
                        int bi = by * bxCount + bx;
                        int off = bi * 16;
                        int b0 = b4[off] & 0x1f;
                        if (b0 == 0x10) v4Mode4++;
                        else if ((b4[off] & 0x7f) != 0x40) v4HeadersOk = false;
                        if ((b3[off] & 0x1f) == 0x10) v3Mode4++;

                        v4Checked++;
                        v3SseTotal += e3[bi];
                        v4SseTotal += e4[bi];
                        if (e4[bi] > e3[bi] + 1e-9) { v4Worse++; v4MaxOver = Math.Max(v4MaxOver, e4[bi] - e3[bi]); }
                        else if (e4[bi] < e3[bi] - 1e-9) v4Better++;
                        if (e4[bi] - e3[bi] > Math.Max(2.0, 0.005 * e3[bi])) v4Significant++;

                        if (b0 == 0x10)
                        {
                            byte[] px = BlockPixels(img, bx, by);
                            byte[] block = b4.AsSpan(off, 16).ToArray();
                            byte[] block6 = Bc7V4Encoder.EncodeSingleBlockMode6(px);
                            double eSpec = Bc7V4Encoder.MeasureDecodedError(px, block);
                            double eBcn = Bc7V4Encoder.MeasureDecodedErrorBcn(px, block);
                            double e6 = Bc7V4Encoder.MeasureDecodedError(px, block6);
                            v4GateTested++;
                            if (!(eSpec < e6 && eBcn < e6)) v4GateViolations++;
                        }
                    }
                }
            }
            double totalPix = v4Checked * 16.0 * 4.0;
            double v3Psnr = 10.0 * Math.Log10(255.0 * 255.0 * totalPix / Math.Max(v3SseTotal, 1e-12));
            double v4Psnr = 10.0 * Math.Log10(255.0 * 255.0 * totalPix / Math.Max(v4SseTotal, 1e-12));
            Check("v4 只输出模式 6/4 块", v4HeadersOk);
            Check("v4 固定语料总 SSE 不高于 v3", v4SseTotal <= v3SseTotal + 1e-9,
                $"SSE {v3SseTotal:F0} → {v4SseTotal:F0}，逐块更优 {v4Better}、更差 {v4Worse}（最大超出 {v4MaxOver:F1}）");
            Check("v4 固定语料 PSNR 不低于 v3−0.01dB", v4Psnr >= v3Psnr - 0.01,
                $"{v3Psnr:F3} → {v4Psnr:F3} dB（Δ {v4Psnr - v3Psnr:+0.000;-0.000}）");
            Check("v4 显著劣化块占比 <0.01%", v4Significant * 100.0 / v4Checked < 1e-4,
                $"{v4Significant}/{v4Checked}");
            Check("v4 模式 4 采纳块均双口径严格优于其模式 6 块", v4GateViolations == 0,
                $"检查 {v4GateTested} 块，违规 {v4GateViolations}");
            Check("v4 在夹具上实际采用了模式 4", v4Mode4 > 0, $"v3={v3Mode4} v4={v4Mode4}");

            // I2 块缓存无损与隔离：缓存开关不改输出字节；v4 缓存与 v3 缓存互不写入。
            int v4CacheMismatch = 0;
            foreach (var (_, img) in fixtures)
            {
                Bc7V4Encoder.BlockCacheEnabled = false;
                Bc7V4Encoder.ClearBlockCache();
                byte[] noCache4 = Bc7V4Encoder.Encode(img.Pixels, img.Width, img.Height);
                Bc7V4Encoder.BlockCacheEnabled = true;
                Bc7V4Encoder.ClearBlockCache();
                byte[] cold4 = Bc7V4Encoder.Encode(img.Pixels, img.Width, img.Height);
                byte[] warm4 = Bc7V4Encoder.Encode(img.Pixels, img.Width, img.Height);
                if (!noCache4.AsSpan().SequenceEqual(cold4) || !cold4.AsSpan().SequenceEqual(warm4))
                    v4CacheMismatch++;
            }
            Check("v4 块缓存无损（字节一致，4 夹具）", v4CacheMismatch == 0, $"{v4CacheMismatch} 个夹具不一致");

            Bc7MultiModeEncoder.ClearBlockCache();
            Bc7V4Encoder.ClearBlockCache();
            byte[] coldAnti4 = Bc7V4Encoder.Encode(anti.Pixels, anti.Width, anti.Height);
            long v4CacheCold = Bc7V4Encoder.BlockCacheCount;
            byte[] warmAnti4 = Bc7V4Encoder.Encode(anti.Pixels, anti.Width, anti.Height);
            long v4CacheWarm = Bc7V4Encoder.BlockCacheCount;
            Check("v4 块缓存生效（热编码不新增缓存项）", v4CacheWarm == v4CacheCold && v4CacheCold > 0,
                $"缓存项 {v4CacheCold} → {v4CacheWarm}");
            Check("v4 块缓存热编码字节一致", coldAnti4.AsSpan().SequenceEqual(warmAnti4));
            Check("v4 缓存与 v3 缓存隔离（v4 编码不写入 v3 缓存）",
                Bc7MultiModeEncoder.BlockCacheCount == 0 && Bc7V4Encoder.BlockCacheCount > 0,
                $"v3={Bc7MultiModeEncoder.BlockCacheCount} v4={Bc7V4Encoder.BlockCacheCount}");
            Bc7V4Encoder.ClearBlockCache();

            // ---------------- 场景 J：V5（官方权重表 + 黄金向量） ----------------
            // J0 mode4 index4/5 黄金向量：官方表 37/46 → 147/183，旧错误表 36/45 → 143/179。
            byte[] zeroPx = new byte[64];
            byte[] m4i4 = CraftMode4Vector(0, 0, 0, 4);
            byte[] m4i5 = CraftMode4Vector(0, 0, 0, 5);
            Check("官方表 mode4 索引4 黄金向量（alpha=147）",
                DecodeBlockText(m4i4).Contains("t2=(0,0,0,147)"), DecodeBlockText(m4i4).Split(' ')[2]);
            Check("官方表 mode4 索引5 黄金向量（alpha=183）",
                DecodeBlockText(m4i5).Contains("t2=(0,0,0,183)"), DecodeBlockText(m4i5).Split(' ')[2]);
            Check("官方表 mode4 索引4 黄金向量（selector=1 颜色=147）",
                DecodeBlockText(CraftMode4Vector(0, 1, 0, 4)).Contains("t2=(147,147,147,0)"),
                DecodeBlockText(CraftMode4Vector(0, 1, 0, 4)).Split(' ')[2]);
            Check("官方/旧错误表口径在索引4被区分（锚点0 + 15×147² vs 15×143²）",
                Math.Abs(Bc7V5Encoder.MeasureDecodedErrorSpec(zeroPx, m4i4) - 15.0 * 147 * 147) < 0.5 &&
                Math.Abs(Bc7V5Encoder.MeasureDecodedErrorLegacy(zeroPx, m4i4) - 15.0 * 143 * 143) < 0.5,
                $"spec={Bc7V5Encoder.MeasureDecodedErrorSpec(zeroPx, m4i4):F0} legacy={Bc7V5Encoder.MeasureDecodedErrorLegacy(zeroPx, m4i4):F0}");
            Check("官方/旧错误表口径在索引5被区分（锚点36 + 15×183² vs 36 + 15×179²）",
                Math.Abs(Bc7V5Encoder.MeasureDecodedErrorSpec(zeroPx, m4i5) - (36.0 * 36 + 15.0 * 183 * 183)) < 0.5 &&
                Math.Abs(Bc7V5Encoder.MeasureDecodedErrorLegacy(zeroPx, m4i5) - (36.0 * 36 + 15.0 * 179 * 179)) < 0.5,
                $"spec={Bc7V5Encoder.MeasureDecodedErrorSpec(zeroPx, m4i5):F0} legacy={Bc7V5Encoder.MeasureDecodedErrorLegacy(zeroPx, m4i5):F0}");

            // J1 mode6 黄金向量：p0=1/p1=0、全部索引 0 → 每个通道 (1*64+32)>>6 = 1。
            byte[] m6v = CraftMode6Vector();
            bool m6Eq = DecodeBlockText(m6v).Contains("t0=(1,1,1,1)") &&
                        DecodeTextEqualsSpec(m6v, 1, 1, 1, 1);
            Check("mode6 黄金向量（p-bit/7bit 端点/索引打包，BCn 与规范一致）", m6Eq,
                DecodeBlockText(m6v).Split(' ')[0]);

            // J2 mode7 全 64 分区黄金向量：子集0端点全 0，子集1端点全 31（+p=0 → 255），索引全 0；
            // 期望每个 texel 按分区表归属为 0 或 255，且 BCnEncoder / 规范解码逐像素一致。
            bool partOk = true, partBcnEq = true, anchorMemberOk = true;
            for (int p = 0; p < 64; p++)
            {
                var ep = new int[4][];
                for (int e2 = 0; e2 < 4; e2++) ep[e2] = e2 < 2 ? new[] { 0, 0, 0, 0 } : new[] { 31, 31, 31, 31 };
                var idx = new int[16];
                byte[] mv = CraftMode7Vector(p, ep, new[] { 0, 0, 0, 0 }, idx);
                byte[] spec = Bc7V5Encoder.DecodeBlockSpec(mv);
                var bcn = new BcDecoder().DecodeRaw(mv, 4, 4, CompressionFormat.Bc7);
                if (Bc7V5Encoder.Partition2Member(p, Bc7V5Encoder.Anchor2Of(p)) != 1) anchorMemberOk = false;
                for (int i = 0; i < 16; i++)
                {
                    int expect = Bc7V5Encoder.Partition2Member(p, i) == 0 ? 0 : 251; // raw5=31,p=0 → 62 → bit-replicate 251
                    if (bcn[i].r != expect || bcn[i].g != expect || bcn[i].b != expect || bcn[i].a != expect) partOk = false;
                    if (spec[i * 4] != bcn[i].r || spec[i * 4 + 1] != bcn[i].g ||
                        spec[i * 4 + 2] != bcn[i].b || spec[i * 4 + 3] != bcn[i].a) partBcnEq = false;
                }
            }
            Check("mode7 黄金向量：64 个分区的子集映射与 BCnEncoder 一致", partOk);
            Check("mode7 黄金向量：64 个分区的规范解码与 BCnEncoder 逐像素一致", partBcnEq);
            Check("mode7 黄金向量：64 个分区的第二锚点均属于子集1", anchorMemberOk);

            // J2b 随机向量覆盖全部 64 个分区（非零索引，锚点索引取 0/1）：锚点位置/读位若错，BCn 解码必不一致。
            var r7 = new Random(20261217);
            int m7RandMismatch = 0, m7RandBlocks = 0;
            for (int p = 0; p < 64; p++)
            {
                for (int rep = 0; rep < 4; rep++)
                {
                    var epR = new int[4][];
                    for (int e2 = 0; e2 < 4; e2++)
                    {
                        epR[e2] = new int[4];
                        for (int ch = 0; ch < 4; ch++) epR[e2][ch] = r7.Next(0, 32);
                    }
                    var pR = new[] { r7.Next(2), r7.Next(2), r7.Next(2), r7.Next(2) };
                    var idxR = new int[16];
                    for (int i = 0; i < 16; i++) idxR[i] = r7.Next(0, 4);
                    idxR[0] = r7.Next(0, 2);
                    idxR[Bc7V5Encoder.Anchor2Of(p)] = r7.Next(0, 2);
                    byte[] mvR = CraftMode7Vector(p, epR, pR, idxR);
                    byte[] specR = Bc7V5Encoder.DecodeBlockSpec(mvR);
                    var bcnR = new BcDecoder().DecodeRaw(mvR, 4, 4, CompressionFormat.Bc7);
                    for (int i = 0; i < 16; i++)
                        if (specR[i * 4] != bcnR[i].r || specR[i * 4 + 1] != bcnR[i].g ||
                            specR[i * 4 + 2] != bcnR[i].b || specR[i * 4 + 3] != bcnR[i].a) m7RandMismatch++;
                    m7RandBlocks++;
                }
            }
            Check("mode7 随机向量：64 分区/随机端点/p-bit/非零索引 规范解码与 BCn 逐 texel 一致",
                m7RandMismatch == 0, $"{m7RandBlocks} 块，不一致 texel {m7RandMismatch}");

            // J3 mode7 端点顺序/p-bit/索引测试：分区 0，锚点 15；t0 期望 (45,83,121,158)。
            var ep7 = new int[4][]
            {
                new[] { 0, 5, 10, 15 }, new[] { 16, 20, 24, 28 },
                new[] { 31, 26, 21, 16 }, new[] { 3, 8, 13, 18 }
            };
            var p7 = new[] { 1, 0, 1, 0 };
            var idx7 = new int[16];
            for (int i = 0; i < 16; i++) idx7[i] = i == 15 ? 0 : i % 4;
            idx7[0] = 1;
            byte[] m7v = CraftMode7Vector(0, ep7, p7, idx7);
            byte[] spec7 = Bc7V5Encoder.DecodeBlockSpec(m7v);
            var bcn7 = new BcDecoder().DecodeRaw(m7v, 4, 4, CompressionFormat.Bc7);
            bool m7FullEq = spec7[0] == bcn7[0].r && spec7[1] == bcn7[0].g && spec7[2] == bcn7[0].b && spec7[3] == bcn7[0].a;
            for (int i = 0; i < 16; i++)
                m7FullEq &= spec7[i * 4] == bcn7[i].r && spec7[i * 4 + 1] == bcn7[i].g &&
                            spec7[i * 4 + 2] == bcn7[i].b && spec7[i * 4 + 3] == bcn7[i].a;
            Check("mode7 黄金向量：端点顺序/p-bit/2bit 权重（t0=45,83,121,158，BCn 与规范一致）",
                m7FullEq && bcn7[0].r == 45 && bcn7[0].g == 83 && bcn7[0].b == 121 && bcn7[0].a == 158,
                $"BCn t0=({bcn7[0].r},{bcn7[0].g},{bcn7[0].b},{bcn7[0].a})");

            // J4 mode7 锚点交换严格等价：原锚点索引 3（不可直接打包）→ 交换子集1端点/p-bit、索引翻转为 0。
            // 用原端点+原索引按规范做数学期望，再与打包后的交换块解码结果比对。
            var idxOrig = new int[16];
            for (int i = 0; i < 16; i++) idxOrig[i] = i % 4;
            idxOrig[15] = 3;
            var epSw = new int[4][]
            {
                (int[])ep7[0].Clone(), (int[])ep7[1].Clone(), (int[])ep7[3].Clone(), (int[])ep7[2].Clone()
            };
            var pSw = new[] { p7[0], p7[1], p7[3], p7[2] };
            var idxSw = new int[16];
            for (int i = 0; i < 16; i++) idxSw[i] = Bc7V5Encoder.Partition2Member(0, i) == 1 ? 3 - idxOrig[i] : idxOrig[i];
            byte[] m7sw = CraftMode7Vector(0, epSw, pSw, idxSw);
            byte[] specSw = Bc7V5Encoder.DecodeBlockSpec(m7sw);
            var bcnSw = new BcDecoder().DecodeRaw(m7sw, 4, 4, CompressionFormat.Bc7);
            bool swapEq = true;
            int[] w4 = { 0, 21, 43, 64 };
            for (int i = 0; i < 16; i++)
            {
                int sub = Bc7V5Encoder.Partition2Member(0, i);
                for (int ch = 0; ch < 4; ch++)
                {
                    int e0 = (ep7[sub * 2][ch] << 1) | p7[sub * 2];
                    int e1 = (ep7[sub * 2 + 1][ch] << 1) | p7[sub * 2 + 1];
                    e0 = (e0 << 2) | (e0 >> 4); e1 = (e1 << 2) | (e1 >> 4);
                    int w = w4[idxOrig[i]];
                    int expected = (e0 * (64 - w) + e1 * w + 32) >> 6;
                    int bcnVal = ch == 0 ? bcnSw[i].r : ch == 1 ? bcnSw[i].g : ch == 2 ? bcnSw[i].b : bcnSw[i].a;
                    if (expected != bcnVal || specSw[i * 4 + ch] != bcnVal) swapEq = false;
                }
            }
            Check("mode7 锚点交换+索引翻转与交换前解码严格等价", swapEq);

            // J5 V5 输出：只有模式 6/4，规范解码与 BCnEncoder 逐像素一致，模式 4 采纳块双口径严格优于自身模式 6 块。
            int v5SpecMismatch = 0, v5Mode4 = 0, v5GateTested = 0, v5GateViolations = 0, v5OtherModes = 0;
            int v5GateBcnMismatch = 0;
            int v5Checked = 0; double v5Sse = 0, v4Sse = 0, v5V4Psnr = 0, v5OwnPsnr = 0;
            foreach (var (_, img) in fixtures)
            {
                byte[] b4 = Bc7V4Encoder.Encode(img.Pixels, img.Width, img.Height);
                byte[] b5 = Bc7V5Encoder.Encode(img.Pixels, img.Width, img.Height);
                var decB4 = new BcDecoder().DecodeRaw(b4, img.Width, img.Height, CompressionFormat.Bc7);
                var decB5 = new BcDecoder().DecodeRaw(b5, img.Width, img.Height, CompressionFormat.Bc7);
                int bxCount = (img.Width + 3) / 4, byCount = (img.Height + 3) / 4;
                for (int by = 0; by < byCount; by++)
                {
                    for (int bx = 0; bx < bxCount; bx++)
                    {
                        int bi = by * bxCount + bx;
                        int off = bi * 16;
                        byte[] px = BlockPixels(img, bx, by);
                        byte[] block = b5.AsSpan(off, 16).ToArray();
                        byte[] spec = Bc7V5Encoder.DecodeBlockSpec(block);
                        int b0 = b5[off] & 0x1f;
                        if (b0 == 0x10) v5Mode4++;
                        else if ((b5[off] & 0x7f) != 0x40) v5OtherModes++;

                        double e5 = 0, e4 = 0;
                        for (int y = 0; y < 4; y++)
                        {
                            for (int x = 0; x < 4; x++)
                            {
                                int ix = y * 4 + x;
                                int pxX = Math.Min(bx * 4 + x, img.Width - 1);
                                int pxY = Math.Min(by * 4 + y, img.Height - 1);
                                int pi = pxY * img.Width + pxX, o = pi * 4;
                                var d5 = decB5[pi]; var d4 = decB4[pi];
                                if (spec[ix * 4] != d5.r || spec[ix * 4 + 1] != d5.g ||
                                    spec[ix * 4 + 2] != d5.b || spec[ix * 4 + 3] != d5.a) v5SpecMismatch++;
                                e5 += Sq(d5.r - img.Pixels[o]) + Sq(d5.g - img.Pixels[o + 1]) +
                                      Sq(d5.b - img.Pixels[o + 2]) + Sq(d5.a - img.Pixels[o + 3]);
                                e4 += Sq(d4.r - img.Pixels[o]) + Sq(d4.g - img.Pixels[o + 1]) +
                                      Sq(d4.b - img.Pixels[o + 2]) + Sq(d4.a - img.Pixels[o + 3]);
                            }
                        }
                        v5Checked++; v5Sse += e5; v4Sse += e4;
                        if (b0 == 0x10)
                        {
                            byte[] block6 = Bc7V5Encoder.EncodeSingleBlockMode6(px);
                            double eSpec = Bc7V5Encoder.MeasureDecodedErrorSpec(px, block);
                            double eLeg = Bc7V5Encoder.MeasureDecodedErrorLegacy(px, block);
                            double e6 = Bc7V5Encoder.MeasureDecodedErrorSpec(px, block6);
                            v5GateTested++;
                            if (Math.Abs(eSpec - e5) > 1e-6) v5GateBcnMismatch++;
                            // 用 BCnEncoder 解码该块得到的 SSE(e5) 作独立口径做门判定；eSpec 亦须与其相等
                            if (!(e5 < e6 && eLeg < e6)) v5GateViolations++;
                        }
                    }
                }
            }
            double v5TotalPix = v5Checked * 16.0 * 4.0;
            v5V4Psnr = 10.0 * Math.Log10(255.0 * 255.0 * v5TotalPix / Math.Max(v4Sse, 1e-12));
            v5OwnPsnr = 10.0 * Math.Log10(255.0 * 255.0 * v5TotalPix / Math.Max(v5Sse, 1e-12));
            Check("v5 只输出模式 6/4 块", v5OtherModes == 0, $"其他模式 {v5OtherModes} 块");
            Check("v5 官方表规范解码与 BCnEncoder 逐像素一致（固定夹具全部输出块）", v5SpecMismatch == 0,
                $"不一致 texel {v5SpecMismatch}");
            Check("v5 模式 4 采纳块双口径（官方表/旧错误表）均严格优于自身模式 6 块", v5GateViolations == 0,
                $"检查 {v5GateTested} 块，违规 {v5GateViolations}");
            Check("v5 模式 4 块的规范口径 SSE 与 BCnEncoder 解码 SSE 一致", v5GateBcnMismatch == 0,
                $"{v5GateBcnMismatch} 块不一致");
            Check("v5 在固定夹具上实际采用了模式 4", v5Mode4 > 0, $"{v5Mode4}/{v5Checked} 块");
            // 说明：V5 相对 v4 没有“总 SSE 不高于/逐块不劣”的设计保证（官方表拟合会改变模式4候选，
            // 个别夹具/图片可能略差）；这里仅记录夹具上数值供参考，不作跨代断言。
            Console.WriteLine($"INFO  v5 固定夹具总 SSE：v4={v4Sse:F0} v5={v5Sse:F0}，PSNR {v5V4Psnr:F3}→{v5OwnPsnr:F3} dB（仅记录）");

            // J6 V5 块缓存无损、生效与隔离（与 v3/v4 同款）。
            int v5CacheMismatch = 0;
            foreach (var (_, img) in fixtures)
            {
                Bc7V5Encoder.BlockCacheEnabled = false;
                Bc7V5Encoder.ClearBlockCache();
                byte[] noCache5 = Bc7V5Encoder.Encode(img.Pixels, img.Width, img.Height);
                Bc7V5Encoder.BlockCacheEnabled = true;
                Bc7V5Encoder.ClearBlockCache();
                byte[] cold5 = Bc7V5Encoder.Encode(img.Pixels, img.Width, img.Height);
                byte[] warm5 = Bc7V5Encoder.Encode(img.Pixels, img.Width, img.Height);
                if (!noCache5.AsSpan().SequenceEqual(cold5) || !cold5.AsSpan().SequenceEqual(warm5)) v5CacheMismatch++;
            }
            Check("v5 块缓存无损（字节一致，4 夹具）", v5CacheMismatch == 0, $"{v5CacheMismatch} 个夹具不一致");

            Bc7V4Encoder.ClearBlockCache();
            Bc7V5Encoder.BlockCacheEnabled = true;
            Bc7V5Encoder.ClearBlockCache();
            byte[] coldAnti5 = Bc7V5Encoder.Encode(anti.Pixels, anti.Width, anti.Height);
            long v5CacheCold = Bc7V5Encoder.BlockCacheCount;
            byte[] warmAnti5 = Bc7V5Encoder.Encode(anti.Pixels, anti.Width, anti.Height);
            long v5CacheWarm = Bc7V5Encoder.BlockCacheCount;
            Check("v5 块缓存生效（热编码不新增缓存项）", v5CacheWarm == v5CacheCold && v5CacheCold > 0,
                $"缓存项 {v5CacheCold} → {v5CacheWarm}");
            Check("v5 块缓存热编码字节一致", coldAnti5.AsSpan().SequenceEqual(warmAnti5));
            Check("v5 缓存与 v4 缓存隔离（v5 编码不写入 v4 缓存）",
                Bc7V4Encoder.BlockCacheCount == 0 && Bc7V5Encoder.BlockCacheCount > 0,
                $"v4={Bc7V4Encoder.BlockCacheCount} v5={Bc7V5Encoder.BlockCacheCount}");
            Bc7V5Encoder.ClearBlockCache();

            // J7 NPOT/小尺寸覆盖：1x1、3x3、5x7、17x33 的 clamp 填充与块数/规范解码。
            int v5NpotBad = 0, v5NpotBlocks = 0;
            foreach (var (tw, th) in new[] { (1, 1), (3, 3), (5, 7), (17, 33) })
            {
                var tiny = new RgbaImage(tw, th);
                uint ts = (uint)(0x1234567 + tw * 131 + th * 17);
                for (int y = 0; y < th; y++)
                    for (int x = 0; x < tw; x++)
                    {
                        ts ^= ts << 13; ts ^= ts >> 17; ts ^= ts << 5;
                        int o = (y * tw + x) * 4;
                        tiny.Pixels[o] = (byte)ts; tiny.Pixels[o + 1] = (byte)(ts >> 8);
                        tiny.Pixels[o + 2] = (byte)(ts >> 16); tiny.Pixels[o + 3] = (byte)(ts >> 24);
                    }
                byte[] enc = Bc7V5Encoder.Encode(tiny.Pixels, tw, th);
                int nbx = (tw + 3) / 4, nby = (th + 3) / 4;
                if (enc.Length != nbx * nby * 16) { v5NpotBad++; continue; }
                for (int by = 0; by < nby; by++)
                    for (int bx = 0; bx < nbx; bx++)
                    {
                        byte[] blk = enc.AsSpan((by * nbx + bx) * 16, 16).ToArray();
                        byte[] specT = Bc7V5Encoder.DecodeBlockSpec(blk);
                        var bcnT = new BcDecoder().DecodeRaw(blk, 4, 4, CompressionFormat.Bc7);
                        for (int i = 0; i < 16; i++)
                            if (specT[i * 4] != bcnT[i].r || specT[i * 4 + 1] != bcnT[i].g ||
                                specT[i * 4 + 2] != bcnT[i].b || specT[i * 4 + 3] != bcnT[i].a) v5NpotBad++;
                        v5NpotBlocks++;
                    }
            }
            Check("v5 NPOT/小尺寸输出长度与规范解码正确（1x1/3x3/5x7/17x33）", v5NpotBad == 0,
                $"{v5NpotBlocks} 块，问题 {v5NpotBad}");

            // ---------------- 场景 K：V6（性价比档，基于 v5 校准核心） ----------------
            // K1 输出只含模式 6/4；规范解码与 BCnEncoder 逐像素一致；模式 4 采纳块双口径严格优于自身模式 6；
            // 合并双解码与分开调用 SSE 一致；固定夹具每张整图 PSNR 不低于 v2。
            int v6SpecMismatch = 0, v6Mode4 = 0, v6GateTested = 0, v6GateViolations = 0, v6OtherModes = 0;
            int v6GateBcnMismatch = 0, v6DualMismatch = 0, v6SlowerThanV2 = 0, v6Checked = 0;
            double v6Sse = 0, v2Sse = 0;
            Bc7V6Encoder.BlockCacheEnabled = true;
            Bc7V6Encoder.ForceSerial = false;
            Bc7V6Encoder.ClearBlockCache();
            foreach (var (fname, img) in fixtures)
            {
                byte[] b2 = Bc7FastEncoder.Encode(img.Pixels, img.Width, img.Height);
                byte[] b6 = Bc7V6Encoder.Encode(img.Pixels, img.Width, img.Height);
                var decB2 = new BcDecoder().DecodeRaw(b2, img.Width, img.Height, CompressionFormat.Bc7);
                var decB6 = new BcDecoder().DecodeRaw(b6, img.Width, img.Height, CompressionFormat.Bc7);
                int bxCount = (img.Width + 3) / 4, byCount = (img.Height + 3) / 4;
                double fSse6 = 0, fSse2 = 0;
                for (int by = 0; by < byCount; by++)
                {
                    for (int bx = 0; bx < bxCount; bx++)
                    {
                        int bi = by * bxCount + bx;
                        int off = bi * 16;
                        byte[] px = BlockPixels(img, bx, by);
                        byte[] block = b6.AsSpan(off, 16).ToArray();
                        byte[] spec = Bc7V6Encoder.DecodeBlockSpec(block);
                        if ((block[0] & 0x1f) == 0x10) v6Mode4++;
                        else if ((block[0] & 0x7f) != 0x40) v6OtherModes++;

                        double e6 = 0, e2 = 0;
                        for (int y = 0; y < 4; y++)
                        {
                            for (int x = 0; x < 4; x++)
                            {
                                int ix = y * 4 + x;
                                int pxX = Math.Min(bx * 4 + x, img.Width - 1);
                                int pxY = Math.Min(by * 4 + y, img.Height - 1);
                                int pi = pxY * img.Width + pxX, o = pi * 4;
                                var d6 = decB6[pi]; var d2 = decB2[pi];
                                if (spec[ix * 4] != d6.r || spec[ix * 4 + 1] != d6.g ||
                                    spec[ix * 4 + 2] != d6.b || spec[ix * 4 + 3] != d6.a) v6SpecMismatch++;
                                e6 += Sq(d6.r - img.Pixels[o]) + Sq(d6.g - img.Pixels[o + 1]) +
                                      Sq(d6.b - img.Pixels[o + 2]) + Sq(d6.a - img.Pixels[o + 3]);
                                e2 += Sq(d2.r - img.Pixels[o]) + Sq(d2.g - img.Pixels[o + 1]) +
                                      Sq(d2.b - img.Pixels[o + 2]) + Sq(d2.a - img.Pixels[o + 3]);
                            }
                        }
                        v6Checked++; v6Sse += e6; v2Sse += e2; fSse6 += e6; fSse2 += e2;
                        if ((block[0] & 0x1f) == 0x10)
                        {
                            byte[] block6 = Bc7V6Encoder.EncodeSingleBlockMode6(px);
                            double eSpec = Bc7V6Encoder.MeasureDecodedErrorSpec(px, block);
                            double eLeg = Bc7V6Encoder.MeasureDecodedErrorLegacy(px, block);
                            Bc7V6Encoder.MeasureDecodedErrorSpecAndLegacy(px, block, out double eSpecDual, out double eLegDual);
                            double e6own = Bc7V6Encoder.MeasureDecodedErrorSpec(px, block6);
                            v6GateTested++;
                            if (Math.Abs(eSpec - e6) > 1e-6) v6GateBcnMismatch++;
                            if (!(e6 < e6own && eLeg < e6own)) v6GateViolations++;
                            if (Math.Abs(eSpec - eSpecDual) > 1e-9 || Math.Abs(eLeg - eLegDual) > 1e-9) v6DualMismatch++;
                        }
                    }
                }
                double fpix = bxCount * byCount * 16.0 * 4.0;
                double fPsnr6 = 10.0 * Math.Log10(255.0 * 255.0 * fpix / Math.Max(fSse6, 1e-12));
                double fPsnr2 = 10.0 * Math.Log10(255.0 * 255.0 * fpix / Math.Max(fSse2, 1e-12));
                if (fPsnr6 < fPsnr2 - 0.01) v6SlowerThanV2++;
                Console.WriteLine($"INFO  v6 夹具「{fname}」PSNR：v2={fPsnr2:F3} dB → v6={fPsnr6:F3} dB");
            }
            double v6TotalPix = v6Checked * 16.0 * 4.0;
            double v6Psnr = 10.0 * Math.Log10(255.0 * 255.0 * v6TotalPix / Math.Max(v6Sse, 1e-12));
            double v2Psnr = 10.0 * Math.Log10(255.0 * 255.0 * v6TotalPix / Math.Max(v2Sse, 1e-12));
            Console.WriteLine($"INFO  v6 固定夹具总 SSE：v2={v2Sse:F0} v6={v6Sse:F0}，PSNR {v2Psnr:F3}→{v6Psnr:F3} dB");
            Check("v6 只输出模式 6/4 块", v6OtherModes == 0, $"其他模式 {v6OtherModes} 块");
            Check("v6 规范解码与 BCnEncoder 逐像素一致（固定夹具全部输出块）", v6SpecMismatch == 0,
                $"不一致 texel {v6SpecMismatch}");
            Check("v6 模式 4 采纳块双口径（官方表/旧错误表）均严格优于自身模式 6 块", v6GateViolations == 0,
                $"检查 {v6GateTested} 块，违规 {v6GateViolations}");
            Check("v6 模式 4 块的规范口径 SSE 与 BCnEncoder 解码 SSE 一致", v6GateBcnMismatch == 0,
                $"{v6GateBcnMismatch} 块不一致");
            Check("v6 合并双解码与分开两口径 SSE 一致", v6DualMismatch == 0, $"{v6DualMismatch} 块不一致");
            Check("v6 在固定夹具上实际采用了模式 4", v6Mode4 > 0, $"{v6Mode4}/{v6Checked} 块");
            Check("v6 固定夹具每张整图 PSNR 不低于 v2（容差 0.01 dB）", v6SlowerThanV2 == 0,
                $"{v6SlowerThanV2} 张低于 v2");

            // K5（V6 代码审查补强）：合并双解码的 mode6 / mode7 回退分支等价；v6 模式 6 单块与 v5 逐字节一致；
            // TrackStats=false 时任何计数都不增长。
            int v6DualM6Mismatch = 0, v6Mode6MismatchV5 = 0;
            foreach (var (_, img) in fixtures)
            {
                int bxC = (img.Width + 3) / 4, byC = (img.Height + 3) / 4;
                for (int by = 0; by < byC; by++)
                    for (int bx = 0; bx < bxC; bx++)
                    {
                        byte[] px = BlockPixels(img, bx, by);
                        byte[] m6v5 = Bc7V5Encoder.EncodeSingleBlockMode6(px);
                        byte[] m6v6 = Bc7V6Encoder.EncodeSingleBlockMode6(px);
                        if (!m6v5.AsSpan().SequenceEqual(m6v6)) v6Mode6MismatchV5++;
                        Bc7V6Encoder.MeasureDecodedErrorSpecAndLegacy(px, m6v6, out double dSpec, out double dLeg);
                        double sSpec = Bc7V6Encoder.MeasureDecodedErrorSpec(px, m6v6);
                        double sLeg = Bc7V6Encoder.MeasureDecodedErrorLegacy(px, m6v6);
                        if (Math.Abs(dSpec - sSpec) > 1e-9 || Math.Abs(dLeg - sLeg) > 1e-9 || Math.Abs(dSpec - dLeg) > 1e-9)
                            v6DualM6Mismatch++;
                    }
            }
            byte[] m7v6 = CraftMode7Vector(0, new[] { new[] { 0, 0, 0, 0 }, new[] { 31, 31, 31, 31 }, new[] { 0, 0, 0, 0 }, new[] { 31, 31, 31, 31 } }, new[] { 0, 0, 0, 0 }, new int[16]);
            Bc7V6Encoder.MeasureDecodedErrorSpecAndLegacy(zeroPx, m7v6, out double d7Spec, out double d7Leg);
            double s7Spec = Bc7V6Encoder.MeasureDecodedErrorSpec(zeroPx, m7v6);
            double s7Leg = Bc7V6Encoder.MeasureDecodedErrorLegacy(zeroPx, m7v6);
            Bc7V6Encoder.ResetStats();
            Bc7V6Encoder.TrackStats = false;
            Bc7V6Encoder.ClearBlockCache();
            _ = Bc7V6Encoder.Encode(src.Pixels, src.Width, src.Height);
            string v6ZeroStats = Bc7V6Encoder.FormatStats(0.0);
            bool v6StatsZero = v6ZeroStats.Contains("总块数 0，未命中块 0") &&
                               v6ZeroStats.Contains("模式 6 索引求解 0 次，模式 6 refit 0 次，模式 4 refit 0 次") &&
                               v6ZeroStats.Contains("模式 4 配置尝试 0，采纳 0");
            Check("v6 模式 6 单块输出与 v5 逐字节一致（K0 未改变模式 6 行为）", v6Mode6MismatchV5 == 0,
                $"{v6Mode6MismatchV5} 块不一致");
            Check("v6 合并双解码的 mode6 分支与分开口径一致（两口径相同）", v6DualM6Mismatch == 0,
                $"{v6DualM6Mismatch} 块不一致");
            Check("v6 合并双解码的 mode7 回退分支与分开口径一致",
                Math.Abs(d7Spec - s7Spec) <= 1e-9 && Math.Abs(d7Leg - s7Leg) <= 1e-9 && Math.Abs(d7Spec - d7Leg) <= 1e-9,
                $"spec={d7Spec:F3} legacy={d7Leg:F3}");
            Check("v6 TrackStats=false 时统计计数不增长（Reset 后为零）", v6StatsZero);

            // K2 块缓存无损、生效、热编码一致、与 v5 缓存隔离。
            int v6CacheMismatch = 0;
            foreach (var (_, img) in fixtures)
            {
                Bc7V6Encoder.BlockCacheEnabled = false;
                Bc7V6Encoder.ClearBlockCache();
                byte[] noCache6 = Bc7V6Encoder.Encode(img.Pixels, img.Width, img.Height);
                Bc7V6Encoder.BlockCacheEnabled = true;
                Bc7V6Encoder.ClearBlockCache();
                byte[] cold6 = Bc7V6Encoder.Encode(img.Pixels, img.Width, img.Height);
                byte[] warm6 = Bc7V6Encoder.Encode(img.Pixels, img.Width, img.Height);
                if (!noCache6.AsSpan().SequenceEqual(cold6) || !cold6.AsSpan().SequenceEqual(warm6)) v6CacheMismatch++;
            }
            Check("v6 块缓存无损（字节一致，4 夹具）", v6CacheMismatch == 0, $"{v6CacheMismatch} 个夹具不一致");

            Bc7V5Encoder.ClearBlockCache();
            Bc7V6Encoder.BlockCacheEnabled = true;
            Bc7V6Encoder.ClearBlockCache();
            byte[] coldAnti6 = Bc7V6Encoder.Encode(anti.Pixels, anti.Width, anti.Height);
            long v6CacheCold = Bc7V6Encoder.BlockCacheCount;
            byte[] warmAnti6 = Bc7V6Encoder.Encode(anti.Pixels, anti.Width, anti.Height);
            long v6CacheWarm = Bc7V6Encoder.BlockCacheCount;
            Check("v6 块缓存生效（热编码不新增缓存项）", v6CacheWarm == v6CacheCold && v6CacheCold > 0,
                $"缓存项 {v6CacheCold} → {v6CacheWarm}");
            Check("v6 块缓存热编码字节一致", coldAnti6.AsSpan().SequenceEqual(warmAnti6));
            Check("v6 缓存与 v5 缓存隔离（v6 编码不写入 v5 缓存）",
                Bc7V5Encoder.BlockCacheCount == 0 && Bc7V6Encoder.BlockCacheCount > 0,
                $"v5={Bc7V5Encoder.BlockCacheCount} v6={Bc7V6Encoder.BlockCacheCount}");

            // K3 并行/串行字节一致（128x128 = 1024 块，走并行路径；ForceSerial 强制串行）。
            Bc7V6Encoder.ClearBlockCache();
            Bc7V6Encoder.ForceSerial = false;
            byte[] par6 = Bc7V6Encoder.Encode(src.Pixels, src.Width, src.Height);
            Bc7V6Encoder.ClearBlockCache();
            Bc7V6Encoder.ForceSerial = true;
            byte[] ser6 = Bc7V6Encoder.Encode(src.Pixels, src.Width, src.Height);
            Bc7V6Encoder.ForceSerial = false;
            Check("v6 并行与串行编码字节一致（128x128，≥256 块）", par6.AsSpan().SequenceEqual(ser6));

            // K4 NPOT/小尺寸覆盖。
            int v6NpotBad = 0, v6NpotBlocks = 0;
            foreach (var (tw, th) in new[] { (1, 1), (3, 3), (5, 7), (17, 33) })
            {
                var tiny = new RgbaImage(tw, th);
                uint ts = (uint)(0x2345678 + tw * 131 + th * 17);
                for (int y = 0; y < th; y++)
                    for (int x = 0; x < tw; x++)
                    {
                        ts ^= ts << 13; ts ^= ts >> 17; ts ^= ts << 5;
                        int o = (y * tw + x) * 4;
                        tiny.Pixels[o] = (byte)ts; tiny.Pixels[o + 1] = (byte)(ts >> 8);
                        tiny.Pixels[o + 2] = (byte)(ts >> 16); tiny.Pixels[o + 3] = (byte)(ts >> 24);
                    }
                Bc7V6Encoder.ClearBlockCache();
                byte[] enc6 = Bc7V6Encoder.Encode(tiny.Pixels, tw, th);
                int nbx = (tw + 3) / 4, nby = (th + 3) / 4;
                if (enc6.Length != nbx * nby * 16) { v6NpotBad++; continue; }
                for (int by = 0; by < nby; by++)
                    for (int bx = 0; bx < nbx; bx++)
                    {
                        byte[] blk = enc6.AsSpan((by * nbx + bx) * 16, 16).ToArray();
                        byte[] specT = Bc7V6Encoder.DecodeBlockSpec(blk);
                        var bcnT = new BcDecoder().DecodeRaw(blk, 4, 4, CompressionFormat.Bc7);
                        for (int i = 0; i < 16; i++)
                            if (specT[i * 4] != bcnT[i].r || specT[i * 4 + 1] != bcnT[i].g ||
                                specT[i * 4 + 2] != bcnT[i].b || specT[i * 4 + 3] != bcnT[i].a) v6NpotBad++;
                        v6NpotBlocks++;
                    }
            }
            Check("v6 NPOT/小尺寸输出长度与规范解码正确（1x1/3x3/5x7/17x33）", v6NpotBad == 0,
                $"{v6NpotBlocks} 块，问题 {v6NpotBad}");

            Bc7V6Encoder.TrackStats = false;
            Bc7V6Encoder.ForceSerial = false;
            Bc7V6Encoder.BlockCacheEnabled = true;
            Bc7V6Encoder.ClearBlockCache();

            // ---------------- 场景 M：V7（V6 等价加速版）等价性与 BitWriter 边界 ----------------
            int v7BitBad = 0;
            {
                // 边界 A：bit=63 处 count=2 跨 64 位边界（先 9×7=63，再 2，再 9×7=63）
                int[] cA = { 7, 7, 7, 7, 7, 7, 7, 7, 7, 2, 7, 7, 7, 7, 7, 7, 7, 7, 7 };
                uint[] vA = new uint[cA.Length];
                for (int i = 0; i < vA.Length; i++) vA[i] = 0xFFFFFFF0u ^ (uint)(i * 0x9E3779B9u + 0x1234567u);
                byte[] gotA = Bc7V7Encoder.PackBitsForTest(vA, cA);
                byte[] expA = RefBitWriter(vA, cA);
                if (!gotA.AsSpan().SequenceEqual(expA)) v7BitBad++;

                // 边界 B：bit=62 处 count=3 跨 64 位边界（8×7=56 + 6 = 62，再 3，再 9×7=63）
                int[] cB = { 7, 7, 7, 7, 7, 7, 7, 7, 6, 3, 7, 7, 7, 7, 7, 7, 7, 7, 7 };
                uint[] vB = new uint[cB.Length];
                for (int i = 0; i < vB.Length; i++) vB[i] = 0xFFFFFFFFu ^ (uint)(i * 2654435761u);
                byte[] gotB = Bc7V7Encoder.PackBitsForTest(vB, cB);
                byte[] expB = RefBitWriter(vB, cB);
                if (!gotB.AsSpan().SequenceEqual(expB)) v7BitBad++;

                // 边界 C：count 1..7 全部覆盖（1..7 循环 4 次=112，再 7+6+3=16，共 128 bit）
                int[] cC = { 1, 2, 3, 4, 5, 6, 7, 1, 2, 3, 4, 5, 6, 7, 1, 2, 3, 4, 5, 6, 7, 1, 2, 3, 4, 5, 6, 7, 7, 6, 3 };
                uint[] vC = new uint[cC.Length];
                for (int i = 0; i < vC.Length; i++) vC[i] = 0xA5A5A5A5u ^ (uint)(i * 0x01010101u + 0x80000000u);
                byte[] gotC = Bc7V7Encoder.PackBitsForTest(vC, cC);
                byte[] expC = RefBitWriter(vC, cC);
                if (!gotC.AsSpan().SequenceEqual(expC)) v7BitBad++;
            }
            Check("v7 BitWriter128 与旧逐位 WriteBits 逐字节一致（跨界/1..7 位宽/脏高位）", v7BitBad == 0, $"{v7BitBad} 个用例不一致");

            int v7ByteDiff = 0, v7TinyDiff = 0, v7CacheInvariantBad = 0;
            var v7Fixtures = new List<(string name, RgbaImage img)>(fixtures);
            v7Fixtures.Add(("不透明", opaque));
            v7Fixtures.Add(("小图", small));
            v7Fixtures.Add(("NPOT302x200", npot));
            Bc7V6Encoder.TrackStats = false;
            Bc7V7Encoder.TrackStats = false;
            Bc7V6Encoder.ForceSerial = false;
            Bc7V7Encoder.ForceSerial = false;
            Bc7V6Encoder.BlockCacheEnabled = true;
            Bc7V7Encoder.BlockCacheEnabled = true;
            foreach (var (_, mimg) in v7Fixtures)
            {
                // 预热 2 次（覆盖 Tier 升温后的输出），再冷缓存比对；最后热缓存比对。
                for (int w = 0; w < 2; w++)
                {
                    Bc7V6Encoder.ClearBlockCache(); Bc7V7Encoder.ClearBlockCache();
                    _ = Bc7V6Encoder.Encode(mimg.Pixels, mimg.Width, mimg.Height);
                    _ = Bc7V7Encoder.Encode(mimg.Pixels, mimg.Width, mimg.Height);
                }
                Bc7V6Encoder.ClearBlockCache(); Bc7V7Encoder.ClearBlockCache();
                byte[] b6v = Bc7V6Encoder.Encode(mimg.Pixels, mimg.Width, mimg.Height);
                byte[] b7v = Bc7V7Encoder.Encode(mimg.Pixels, mimg.Width, mimg.Height);
                if (!b6v.AsSpan().SequenceEqual(b7v)) v7ByteDiff++;
                byte[] b6w = Bc7V6Encoder.Encode(mimg.Pixels, mimg.Width, mimg.Height);
                byte[] b7w = Bc7V7Encoder.Encode(mimg.Pixels, mimg.Width, mimg.Height);
                if (!b6w.AsSpan().SequenceEqual(b7w)) v7ByteDiff++;
            }

            // NPOT 小尺寸：与 K4 同样的确定性像素，V6/V7 逐字节一致。
            foreach (var (tw, th) in new[] { (1, 1), (3, 3), (5, 7), (17, 33) })
            {
                var tiny = new RgbaImage(tw, th);
                uint ts = (uint)(0x2345678 + tw * 131 + th * 17);
                for (int y = 0; y < th; y++)
                    for (int x = 0; x < tw; x++)
                    {
                        ts ^= ts << 13; ts ^= ts >> 17; ts ^= ts << 5;
                        int o = (y * tw + x) * 4;
                        tiny.Pixels[o] = (byte)ts; tiny.Pixels[o + 1] = (byte)(ts >> 8);
                        tiny.Pixels[o + 2] = (byte)(ts >> 16); tiny.Pixels[o + 3] = (byte)(ts >> 24);
                    }
                Bc7V6Encoder.ClearBlockCache(); Bc7V7Encoder.ClearBlockCache();
                byte[] t6 = Bc7V6Encoder.Encode(tiny.Pixels, tw, th);
                byte[] t7 = Bc7V7Encoder.Encode(tiny.Pixels, tw, th);
                if (!t6.AsSpan().SequenceEqual(t7)) v7TinyDiff++;
            }
            Check("v7 与 v6 固定夹具/大图/小尺寸整块输出逐字节一致（含冷/热缓存与预热）", v7ByteDiff == 0,
                $"{v7Fixtures.Count} 个夹具不一致 {v7ByteDiff}");
            Check("v7 与 v6 NPOT 小尺寸输出逐字节一致（1x1/3x3/5x7/17x33）", v7TinyDiff == 0, $"{v7TinyDiff} 个小图不一致");

            // 缓存开关 / 串并行不变量：V7 与 V6 一致，且 V7 自身字节不变。
            foreach (var (_, mimg) in new[] { ("渐变", src), ("反相关", anti), ("不透明", opaque) })
            {
                Bc7V6Encoder.BlockCacheEnabled = false; Bc7V7Encoder.BlockCacheEnabled = false;
                Bc7V6Encoder.ClearBlockCache(); Bc7V7Encoder.ClearBlockCache();
                byte[] nc6 = Bc7V6Encoder.Encode(mimg.Pixels, mimg.Width, mimg.Height);
                byte[] nc7 = Bc7V7Encoder.Encode(mimg.Pixels, mimg.Width, mimg.Height);
                if (!nc6.AsSpan().SequenceEqual(nc7)) v7CacheInvariantBad++;
                Bc7V6Encoder.BlockCacheEnabled = true; Bc7V7Encoder.BlockCacheEnabled = true;

                Bc7V6Encoder.ForceSerial = true; Bc7V7Encoder.ForceSerial = true;
                Bc7V6Encoder.ClearBlockCache(); Bc7V7Encoder.ClearBlockCache();
                byte[] se6 = Bc7V6Encoder.Encode(mimg.Pixels, mimg.Width, mimg.Height);
                byte[] se7 = Bc7V7Encoder.Encode(mimg.Pixels, mimg.Width, mimg.Height);
                if (!se6.AsSpan().SequenceEqual(se7)) v7CacheInvariantBad++;
                Bc7V6Encoder.ForceSerial = false; Bc7V7Encoder.ForceSerial = false;
                // V7 自身：关缓存 == 开缓存（冷）
                Bc7V7Encoder.ClearBlockCache();
                byte[] on7 = Bc7V7Encoder.Encode(mimg.Pixels, mimg.Width, mimg.Height);
                if (!on7.AsSpan().SequenceEqual(nc7)) v7CacheInvariantBad++;
            }
            Check("v7 缓存开/关与串行/并行不变量通过（与 v6 字节一致）", v7CacheInvariantBad == 0, $"{v7CacheInvariantBad} 项失败");

            // 确定性计数一致：FormatStats 的确定性行（总块数/确定性计数/err6 直方图）必须完全相同。
            Bc7V6Encoder.BlockCacheEnabled = true; Bc7V7Encoder.BlockCacheEnabled = true;
            Bc7V6Encoder.ForceSerial = false; Bc7V7Encoder.ForceSerial = false;
            Bc7V6Encoder.ClearBlockCache(); Bc7V7Encoder.ClearBlockCache();
            Bc7V6Encoder.ResetStats(); Bc7V7Encoder.ResetStats();
            Bc7V6Encoder.TrackStats = true; Bc7V7Encoder.TrackStats = true;
            byte[] st6blocks = Bc7V6Encoder.Encode(src.Pixels, src.Width, src.Height);
            byte[] st7blocks = Bc7V7Encoder.Encode(src.Pixels, src.Width, src.Height);
            string stats6 = Bc7V6Encoder.FormatStats(1.0);
            string stats7 = Bc7V7Encoder.FormatStats(1.0);
            Bc7V6Encoder.TrackStats = false; Bc7V7Encoder.TrackStats = false;
            string DetLines(string s) => string.Join("\n", s.Split('\n').Where(l => l.Contains("总块数") || l.Contains("确定性计数") || l.Contains("err6")));
            bool statsEqual = DetLines(stats6) == DetLines(stats7) && st6blocks.AsSpan().SequenceEqual(st7blocks);
            Check("v7 与 v6 的确定性统计计数/输出一致（--stats 口径）", statsEqual,
                statsEqual ? "一致" : "计数或输出不同");

            // TrackStats=false 时 V7 计数不增长。
            Bc7V7Encoder.ResetStats();
            Bc7V7Encoder.TrackStats = false;
            Bc7V7Encoder.ForceSerial = false;
            Bc7V7Encoder.ClearBlockCache();
            _ = Bc7V7Encoder.Encode(src.Pixels, src.Width, src.Height);
            string v7ZeroStats = Bc7V7Encoder.FormatStats(0.0);
            bool v7StatsZero = v7ZeroStats.Contains("总块数 0，未命中块 0") &&
                               v7ZeroStats.Contains("模式 6 索引求解 0 次，模式 6 refit 0 次，模式 4 refit 0 次") &&
                               v7ZeroStats.Contains("模式 4 配置尝试 0，采纳 0");
            Check("v7 TrackStats=false 时统计计数不增长（Reset 后为零）", v7StatsZero);

            Bc7V7Encoder.TrackStats = false;
            Bc7V7Encoder.ForceSerial = false;
            Bc7V7Encoder.BlockCacheEnabled = true;
            Bc7V7Encoder.ClearBlockCache();

            // ---------------- 场景 L：PNG 解码黄金样本（含负例） ----------------
            PngGoldenTests.Run((name, ok, detail) => Check(name, ok, detail));

            // ---------------- 场景 N：V8（MoE 噪声判别稀疏专家路由）正确性与护栏 ----------------
            RunScenarioNV8(root);

            if (perf)
            {
                // 1024x1024 估计真实大图集的耗时（4GB / i3 机器上跑这个更有参考意义）
                string p = Path.Combine(root, "perf");
                Directory.CreateDirectory(p);
                var big = new RgbaImage(1024, 1024);
                FillGradient(big, withAlpha: true, transparentBorder: 0);
                PngCodec.Write(Path.Combine(p, "big.png"), big);
                File.WriteAllText(Path.Combine(p, "big.atlas"), BuildAtlas(("big.png", 1024, 1024, false)));

                var sw = System.Diagnostics.Stopwatch.StartNew();
                int rcPerf = Packer.Pack(p, new PackOptions { Bc7 = true, ZstdLevel = 9 });
                sw.Stop();
                Check("1024x1024 BC7 打包成功", rcPerf == 0, $"{sw.Elapsed.TotalSeconds:F1}s");
            }
        }
        catch (Exception ex)
        {
            Check("自检过程未抛异常", false, ex.ToString());
        }

        Console.WriteLine();
        Console.WriteLine(_failures == 0 ? "自检全部通过 ✔" : $"自检失败 {_failures} 项 ✘");
        return _failures == 0 ? 0 : 1;
    }

    /// <summary>把块数据解码回来，算与源图的 RGBA 平均绝对误差。</summary>
    private static void RunScenarioNV8(string root)
    {
        void ResetV8Stats()
        {
            Bc7V8Encoder.TrackStats = true;
            Bc7V8Encoder.BlockCacheEnabled = false;
            Bc7V8Encoder.ForceSerial = true;
            Bc7V8Encoder.ClearBlockCache();
            Bc7V8Encoder.ResetStats();
        }
        void RestoreV8()
        {
            Bc7V8Encoder.TrackStats = false;
            Bc7V8Encoder.BlockCacheEnabled = true;
            Bc7V8Encoder.ForceSerial = false;
            Bc7V8Encoder.ResetStats();
            Bc7V8Encoder.ClearBlockCache();
        }
        byte[] Tile(byte[] blk, int nBlocks)
        {
            int side = (int)Math.Ceiling(Math.Sqrt(nBlocks));
            int w = side * 4, h = side * 4;
            var img = new byte[w * h * 4];
            for (int by = 0; by < side; by++) for (int bx = 0; bx < side; bx++)
                for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++)
                {
                    int di = ((by * 4 + y) * w + (bx * 4 + x)) * 4;
                    int si = (y * 4 + x) * 4;
                    img[di] = blk[si]; img[di + 1] = blk[si + 1]; img[di + 2] = blk[si + 2]; img[di + 3] = blk[si + 3];
                }
            return img;
        }
        byte[] RandBlock(int seed)
        {
            var r = new Random(seed); var b = new byte[64]; r.NextBytes(b); return b;
        }

        // N1 双口径结构门（>=5120 个非缓存块）
        try
        {
            RestoreV8();
            Bc7V8Encoder.BlockCacheEnabled = false;
            int bad = 0, totalB = 0;
            for (int im = 0; im < 20; im++)
            {
                var rnd = new Random(5000 + im);
                var img = new byte[64 * 64 * 4]; rnd.NextBytes(img);
                byte[] enc = Bc7V8Encoder.Encode(img, 64, 64);
                for (int bi = 0; bi < 256; bi++)
                {
                    totalB++;
                    byte[] blk = enc.Skip(bi * 16).Take(16).ToArray();
                    if ((blk[0] & 0x1F) != 0x10) continue; // 非模式 4 跳过
                    var px = new byte[64];
                    int bx = (bi % 16) * 4, by = (bi / 16) * 4;
                    for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++) Buffer.BlockCopy(img, ((by + y) * 64 + (bx + x)) * 4, px, (y * 4 + x) * 4, 4);
                    byte[] m6 = Bc7V8Encoder.EncodeSingleBlockMode6(px);
                    double e6 = Bc7V8Encoder.MeasureDecodedErrorSpec(px, m6);
                    double es = Bc7V8Encoder.MeasureDecodedErrorSpec(px, blk), el = Bc7V8Encoder.MeasureDecodedErrorLegacy(px, blk);
                    if (!(es < e6 && el < e6)) bad++;
                }
            }
            Check("N1 V8 模式4采纳块双口径严格优于自身模式6（>=5120块）", bad == 0 && totalB >= 5120, $"blocks={totalB} bad={bad}");
        }
        finally { RestoreV8(); }

        // N2 BCn 解码有效性与 NPOT
        try
        {
            RestoreV8();
            int fail = 0;
            int[,] sizes = { { 1, 1 }, { 3, 3 }, { 5, 7 }, { 17, 33 }, { 302, 200 } };
            for (int i = 0; i < sizes.GetLength(0); i++)
            {
                int w = sizes[i, 0], h = sizes[i, 1];
                var img = new byte[w * h * 4]; new Random(100 + i).NextBytes(img);
                byte[] enc = Bc7V8Encoder.Encode(img, w, h);
                var dec = new BcDecoder().DecodeRaw(enc, w, h, CompressionFormat.Bc7);
                if (dec == null || dec.Length != w * h) fail++;
            }
            var flat = new byte[32 * 32 * 4]; for (int i = 0; i < 32 * 32; i++) { flat[i * 4] = 100; flat[i * 4 + 1] = 120; flat[i * 4 + 2] = 140; flat[i * 4 + 3] = 255; }
            double psnr = 10 * Math.Log10(255.0 * 255.0 / Math.Max(1e-9, AvgSq(new BcDecoder().DecodeRaw(Bc7V8Encoder.Encode(flat, 32, 32), 32, 32, CompressionFormat.Bc7), flat)));
            Check("N2 V8 输出 BCn 可解码且 NPOT 尺寸覆盖有效", fail == 0 && psnr >= 10.0, $"fail={fail} flatPSNR={psnr:F2}");
        }
        catch (Exception ex) { Check("N2 V8 输出 BCn 可解码且 NPOT 尺寸覆盖有效", false, ex.Message); }
        finally { RestoreV8(); }

        // N3 缓存/串并行/TrackStats 字节一致
        try
        {
            var rnd = new Random(777); var img = new byte[302 * 200 * 4]; rnd.NextBytes(img);
            byte[] reference;
            RestoreV8(); reference = Bc7V8Encoder.Encode(img, 302, 200);
            bool allEq = true;
            foreach (bool cacheOn in new[] { true, false })
                foreach (bool serial in new[] { true, false })
                    foreach (bool st in new[] { true, false })
                    {
                        Bc7V8Encoder.TrackStats = st; Bc7V8Encoder.BlockCacheEnabled = cacheOn; Bc7V8Encoder.ForceSerial = serial; Bc7V8Encoder.ClearBlockCache();
                        byte[] o1 = Bc7V8Encoder.Encode(img, 302, 200);
                        byte[] o2 = Bc7V8Encoder.Encode(img, 302, 200);
                        if (!o1.AsSpan().SequenceEqual(reference) || !o2.AsSpan().SequenceEqual(reference)) allEq = false;
                    }
            Check("N3 缓存开/关、冷热、串并行、TrackStats 下输出逐字节一致", allEq);
        }
        finally { RestoreV8(); }

        // N4 与 V7 缓存隔离
        try
        {
            RestoreV8();
            Bc7V8Encoder.BlockCacheEnabled = true; Bc7V7Encoder.BlockCacheEnabled = true; Bc7V7Encoder.TrackStats = false;
            var imgA = new byte[128 * 128 * 4]; new Random(91).NextBytes(imgA);
            Bc7V7Encoder.ClearBlockCache(); Bc7V8Encoder.ClearBlockCache();
            byte[] onlyV8 = Bc7V8Encoder.Encode(imgA, 128, 128); long v8c1 = Bc7V8Encoder.BlockCacheCount;
            Bc7V7Encoder.ClearBlockCache(); Bc7V8Encoder.ClearBlockCache();
            byte[] v7a = Bc7V7Encoder.Encode(imgA, 128, 128); long v7c1 = Bc7V7Encoder.BlockCacheCount;
            byte[] thenV8 = Bc7V8Encoder.Encode(imgA, 128, 128); long v7cAfter = Bc7V7Encoder.BlockCacheCount; long v8cAfter = Bc7V8Encoder.BlockCacheCount;
            byte[] onlyV7 = v7a;
            Check("N4 V8 与 V7 块缓存隔离互不污染",
                  onlyV8.AsSpan().SequenceEqual(thenV8) && v8c1 == v8cAfter && v7c1 == v7cAfter && v7c1 > 0 && v8c1 > 0,
                  $"v7={v7c1}/{v7cAfter} v8={v8c1}/{v8cAfter}");
        }
        finally { RestoreV8(); }

        // N5 TrackStats 无副作用与重置
        try
        {
            var img = new byte[128 * 128 * 4]; new Random(92).NextBytes(img);
            RestoreV8();
            byte[] bFalse = Bc7V8Encoder.Encode(img, 128, 128);
            bool zeroOff = Bc7V8Encoder.StatMode4Configs == 0 && Bc7V8Encoder.StatE0 == 0 && Bc7V8Encoder.StatE1 == 0 && Bc7V8Encoder.StatE2 == 0 && Bc7V8Encoder.StatE3 == 0;
            ResetV8Stats();
            byte[] bTrue = Bc7V8Encoder.Encode(img, 128, 128);
            bool nonzeroOn = Bc7V8Encoder.StatMode4Configs > 0;
            Check("N5 TrackStats=false 计数不增长、开关统计输出字节一致", zeroOff && nonzeroOn && bFalse.AsSpan().SequenceEqual(bTrue));
        }
        finally { RestoreV8(); }

        // N6 rot1==0 去重（E1 跳过，覆盖 M 段与 H 段）与计数上限
        try
        {
            byte[] midBlk = null;
            for (int s = 1; s <= 200 && midBlk == null; s++)
            {
                var r = new Random(s); var b = new byte[64];
                for (int i = 0; i < 16; i++) { b[i * 4] = (byte)(128 + r.Next(-8, 9)); b[i * 4 + 1] = (byte)(128 + r.Next(-8, 9)); b[i * 4 + 2] = (byte)(128 + r.Next(-8, 9)); b[i * 4 + 3] = (byte)(128 + r.Next(-30, 31)); }
                double[] vs = new double[4];
                for (int c = 0; c < 4; c++) { double sm = 0, s2 = 0; for (int i = 0; i < 16; i++) { double v = b[i * 4 + c]; sm += v; s2 += v * v; } double m = sm / 16; vs[c] = s2 / 16 - m * m; }
                double e = Bc7V8Encoder.MeasureBlock6ResidualForTest(b);
                if (vs[3] > vs[0] && vs[3] > vs[1] && vs[3] > vs[2] && e > 96.0 && e <= 4096.0) midBlk = b;
            }
            byte[] hiBlk = null;
            for (int s = 1; s <= 200 && hiBlk == null; s++)
            {
                var r = new Random(s); var b = new byte[64]; r.NextBytes(b);
                double[] vs = new double[4];
                for (int c = 0; c < 4; c++) { double sm = 0, s2 = 0; for (int i = 0; i < 16; i++) { double v = b[i * 4 + c]; sm += v; s2 += v * v; } double m = sm / 16; vs[c] = s2 / 16 - m * m; }
                double e = Bc7V8Encoder.MeasureBlock6ResidualForTest(b);
                if (vs[3] > vs[0] && vs[3] > vs[1] && vs[3] > vs[2] && e > 4096.0) hiBlk = b;
            }
            if (midBlk == null || hiBlk == null) { Check("N6 前置可构造双段 rot1==0 测试块", false); return; }
            var flat = new byte[64]; for (int i = 0; i < 16; i++) { flat[i * 4] = 128; flat[i * 4 + 1] = 128; flat[i * 4 + 2] = 128; flat[i * 4 + 3] = 255; }
            // 4×4 网格对齐拼成 3 列 × 4 行（12 块，全部块对齐，无跨块像素混合）
            var blocks = new[] { midBlk, hiBlk, flat, midBlk, hiBlk, flat, midBlk, hiBlk, flat, midBlk, hiBlk, flat };
            int cols = 3, rows = 4, w = cols * 4, h = rows * 4;
            var img = new byte[w * h * 4];
            for (int k = 0; k < blocks.Length; k++) for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++)
            {
                int bx = (k % cols) * 4 + x, by = (k / cols) * 4 + y, di = (by * w + bx) * 4, si = (y * 4 + x) * 4;
                img[di] = blocks[k][si]; img[di + 1] = blocks[k][si + 1]; img[di + 2] = blocks[k][si + 2]; img[di + 3] = blocks[k][si + 3];
            }
            ResetV8Stats();
            Bc7V8Encoder.Encode(img, w, h);
            long gate = Bc7V8Encoder.StatGateHits, cfg = Bc7V8Encoder.StatMode4Configs;
            long sumE = Bc7V8Encoder.StatE0 + Bc7V8Encoder.StatE1 + Bc7V8Encoder.StatE2 + Bc7V8Encoder.StatE3;
            bool ok = gate >= 2 && Bc7V8Encoder.StatE1 == 0 && Bc7V8Encoder.StatE0 == gate && cfg == sumE && cfg <= (long)Bc7V8Encoder.MaxExpertsConst * gate;
            Check("N6 R3 rot1==0 时 E1 去重跳过且跨 M/H 段计数对账成立", ok, $"gate={gate} E0={Bc7V8Encoder.StatE0} cfg={cfg} maxE={Bc7V8Encoder.MaxExpertsConst}");
        }
        finally { RestoreV8(); }

        // N7 重残差 frob 噪声判别门精确触发
        try
        {
            byte[] noiseBlk = null;
            for (int seed = 1; seed < 500; seed++)
            {
                var cand = RandBlock(seed * 31 + 7);
                if (Bc7V8Encoder.MeasureBlock6ResidualForTest(cand) > 4096.0 && Bc7V8Encoder.ComputeFrobForTest(cand) < Bc7V8Encoder.ThetaFrobConst) { noiseBlk = cand; break; }
            }
            var smoothBlk = new byte[64];
            for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++) { int i = (y * 4 + x) * 4; byte v = (byte)(x * 60 + 15); smoothBlk[i] = v; smoothBlk[i + 1] = (byte)(v * 0.9); smoothBlk[i + 2] = (byte)(255 - v); smoothBlk[i + 3] = 255; }
            bool pre = noiseBlk != null && Bc7V8Encoder.MeasureBlock6ResidualForTest(noiseBlk) > 4096.0
                       && Bc7V8Encoder.ComputeFrobForTest(noiseBlk) < Bc7V8Encoder.ThetaFrobConst
                       && Bc7V8Encoder.ComputeFrobForTest(noiseBlk) < Bc7V8Encoder.ComputeFrobForTest(smoothBlk);
            if (noiseBlk != null)
            {
                ResetV8Stats();
                Bc7V8Encoder.Encode(noiseBlk, 4, 4);
                long g = Bc7V8Encoder.StatGateHits, c = Bc7V8Encoder.StatMode4Configs, e0 = Bc7V8Encoder.StatE0, e123 = Bc7V8Encoder.StatE1 + Bc7V8Encoder.StatE2 + Bc7V8Encoder.StatE3;
                pre = pre && g == 1 && c == 1 && e0 == 1 && e123 == 0;
            }
            Check("N7 R3 重残差噪声判别块(err6>4096, frob<θ)仅执行 E0", pre);
        }
        finally { RestoreV8(); }

        // N8 触发门 96 不变
        try
        {
            var flat = new byte[64]; for (int i = 0; i < 16; i++) { flat[i * 4] = 128; flat[i * 4 + 1] = 128; flat[i * 4 + 2] = 128; flat[i * 4 + 3] = 255; }
            byte[] img = Tile(flat, 16); // 16x16 px
            ResetV8Stats();
            Bc7V8Encoder.Encode(img, 16, 16);
            Check("N8 err6<=96 平坦非空块不触发模式4（门96不变）", img.Length == 16 * 16 * 4 && Bc7V8Encoder.StatGateHits == 0 && Bc7V8Encoder.StatMode4Configs == 0);
        }
        finally { RestoreV8(); }

        // N9 确定性计数可复现
        try
        {
            var rnd = new Random(12345); var img = new byte[128 * 128 * 4]; rnd.NextBytes(img);
            ResetV8Stats(); byte[] a = Bc7V8Encoder.Encode(img, 128, 128);
            long g1 = Bc7V8Encoder.StatGateHits, c1 = Bc7V8Encoder.StatMode4Configs, e01 = Bc7V8Encoder.StatE0, e11 = Bc7V8Encoder.StatE1, e21 = Bc7V8Encoder.StatE2, e31 = Bc7V8Encoder.StatE3;
            ResetV8Stats(); byte[] b = Bc7V8Encoder.Encode(img, 128, 128);
            long g2 = Bc7V8Encoder.StatGateHits, c2 = Bc7V8Encoder.StatMode4Configs;
            Check("N9 串行关缓存下两次统计计数与输出完全一致",
                  g1 > 0 && c1 > 0 && g1 == g2 && c1 == c2 && e01 == Bc7V8Encoder.StatE0 && e11 == Bc7V8Encoder.StatE1 && e21 == Bc7V8Encoder.StatE2 && e31 == Bc7V8Encoder.StatE3 && a.AsSpan().SequenceEqual(b));
        }
        finally { RestoreV8(); }

        // N10 BlockEncoder 显式路由与默认核对（当前默认 v7）
        try
        {
            RestoreV8();
            var img = new byte[64 * 64 * 4]; new Random(55).NextBytes(img);
            var beV8 = new BlockEncoder(true, BCnEncoder.Encoder.CompressionQuality.Balanced, "v8");
            var beDef = new BlockEncoder(true, BCnEncoder.Encoder.CompressionQuality.Balanced);
            bool ok = beV8.EncodeLevel(img, 64, 64).AsSpan().SequenceEqual(Bc7V8Encoder.Encode(img, 64, 64)) &&
                      beDef.EncodeLevel(img, 64, 64).AsSpan().SequenceEqual(Bc7V7Encoder.Encode(img, 64, 64)) &&
                      new PackOptions().Encoder == "v7";
            Check("N10 BlockEncoder --encoder v8 路由生效且默认仍为 v7", ok);
        }
        finally { RestoreV8(); }

        // N11 CLI DXT5 显式 v8 告警与产物
        try
        {
            RestoreV8();
            string dir = Path.Combine(root, "v8_n11"); Directory.CreateDirectory(dir);
            var src = new RgbaImage(32, 32);
            for (int i = 0; i < src.Pixels.Length; i += 4) { src.Pixels[i] = 200; src.Pixels[i + 1] = 50; src.Pixels[i + 2] = 90; src.Pixels[i + 3] = 255; }
            string png = Path.Combine(dir, "t.png"); PngCodec.Write(png, src);
            string outD = Path.Combine(dir, "out"); Directory.CreateDirectory(outD);
            var oldOut = Console.Out; var oldErr = Console.Error;
            var swOut = new System.IO.StringWriter(); var swErr = new System.IO.StringWriter();
            int rc;
            try { Console.SetOut(swOut); Console.SetError(swErr); rc = Program.Main(new[] { "pack", png, "--format", "dxt5", "--encoder", "v8", "--out-dir", outD, "--no-zstd", "--overwrite" }); }
            finally { Console.SetOut(oldOut); Console.SetError(oldErr); }
            string logAll = swOut.ToString() + swErr.ToString();
            string[] ddsFiles = Directory.GetFiles(outD, "*.dds");
            bool fourcc = false;
            if (ddsFiles.Length == 1)
            {
                byte[] fb = File.ReadAllBytes(ddsFiles[0]);
                fourcc = fb.Length >= 88 && fb[84] == (byte)'D' && fb[85] == (byte)'X' && fb[86] == (byte)'T' && fb[87] == (byte)'5';
            }
            Check("N11 DXT5 显式 v8 触发忽略告警且输出 BC3/DXT5 格式", rc == 0 && fourcc && logAll.Contains("--encoder v8"), $"rc={rc} fourcc={fourcc}");
        }
        finally { RestoreV8(); }

        // N12 E0 恒执行、总配置对账与中残差段 V7 逐字节直通验证
        try
        {
            var rnd = new Random(77777); var img = new byte[128 * 128 * 4]; rnd.NextBytes(img);
            ResetV8Stats();
            Bc7V8Encoder.Encode(img, 128, 128);
            long cfg = Bc7V8Encoder.StatMode4Configs, gate = Bc7V8Encoder.StatGateHits, e0 = Bc7V8Encoder.StatE0;
            long sumE = e0 + Bc7V8Encoder.StatE1 + Bc7V8Encoder.StatE2 + Bc7V8Encoder.StatE3;
            bool part1 = gate > 0 && e0 == gate && cfg == sumE && cfg <= (long)Bc7V8Encoder.MaxExpertsConst * gate;

            // 后半：构造全部由 (96,4096] 门块与平坦非门块按 4x4 网格组成的图（0 个 err6>4096 块，>=64 个中残差门块）
            var midPool = new List<byte[]>();
            for (int k = 0; k < 72; k++)
            {
                var r = new Random(9000 + k * 17); var b = new byte[64];
                for (int i = 0; i < 16; i++) { b[i * 4] = (byte)(128 + r.Next(-12, 13)); b[i * 4 + 1] = (byte)(128 + r.Next(-12, 13)); b[i * 4 + 2] = (byte)(128 + r.Next(-12, 13)); b[i * 4 + 3] = (byte)(128 + r.Next(-12, 13)); }
                midPool.Add(b);
            }
            bool part2 = false; int midN = 0, hiN = 0, gateN = 0; bool eqV7 = false;
            if (midPool.Count >= 64)
            {
                var flatB = new byte[64]; for (int i = 0; i < 16; i++) { flatB[i * 4] = 100; flatB[i * 4 + 1] = 110; flatB[i * 4 + 2] = 120; flatB[i * 4 + 3] = 255; }
                // 12x12 = 144 块：偶数位放 mid 块、奇数位放 flat 块（共 72 个 mid 块），尺寸 48x48
                int side = 12, W = side * 4; var im2 = new byte[W * W * 4];
                for (int k = 0; k < side * side; k++)
                {
                    byte[] srcB = (k % 2 == 0) ? midPool[(k / 2) % midPool.Count] : flatB;
                    for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++)
                    {
                        int bx = (k % side) * 4 + x, by = (k / side) * 4 + y, di = (by * W + bx) * 4, si = (y * 4 + x) * 4;
                        for (int c = 0; c < 4; c++) im2[di + c] = srcB[si + c];
                    }
                }
                // 按整图 4x4 网格逐块用 MeasureBlock6ResidualForTest 统计确认
                for (int by = 0; by < W / 4; by++) for (int bx = 0; bx < W / 4; bx++)
                {
                    var px = new byte[64];
                    for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++) Buffer.BlockCopy(im2, ((by * 4 + y) * W + bx * 4 + x) * 4, px, (y * 4 + x) * 4, 4);
                    double e = Bc7V8Encoder.MeasureBlock6ResidualForTest(px);
                    if (e > 96.0) gateN++;
                    if (e > 96.0 && e <= 4096.0) midN++;
                    if (e > 4096.0) hiN++;
                }
                Bc7V8Encoder.BlockCacheEnabled = false; Bc7V8Encoder.TrackStats = false; Bc7V8Encoder.ClearBlockCache();
                Bc7V7Encoder.BlockCacheEnabled = false; Bc7V7Encoder.TrackStats = false; Bc7V7Encoder.ClearBlockCache();
                byte[] o8 = Bc7V8Encoder.Encode(im2, W, W), o7 = Bc7V7Encoder.Encode(im2, W, W);
                eqV7 = o8.AsSpan().SequenceEqual(o7);
                part2 = gateN >= 64 && midN >= 64 && hiN == 0 && eqV7;
            }
            Check("N12 R3 计数对账且中残差(96,4096]段输出与 V7 整图逐字节一致", part1 && part2,
                  $"part1={part1} midN={midN} gateN={gateN} hiN={hiN} eqV7={eqV7}");
        }
        finally { RestoreV8(); }
    }

    private static double AvgSq(ColorRgba32[] dec, byte[] rgba)
    {
        double s = 0;
        for (int i = 0; i < rgba.Length / 4; i++)
        {
            int dr = dec[i].r - rgba[i * 4], dg = dec[i].g - rgba[i * 4 + 1], db = dec[i].b - rgba[i * 4 + 2], da = dec[i].a - rgba[i * 4 + 3];
            s += (double)dr * dr + dg * dg + db * db + da * da;
        }
        return s / (rgba.Length / 4 * 4);
    }

    /// <summary>场景 M 的参考实现：旧逐位 WriteBits（只取低 count 位），要求恰好 128 bit。</summary>
    private static byte[] RefBitWriter(uint[] values, int[] counts)
    {
        if (values.Length != counts.Length) throw new ArgumentException("values/counts 长度不一致");
        var dst = new byte[16];
        int bit = 0;
        for (int i = 0; i < values.Length; i++)
        {
            uint v = values[i];
            int c = counts[i];
            for (int b = 0; b < c; b++)
            {
                if (((v >> b) & 1) != 0) dst[bit >> 3] |= (byte)(1 << (bit & 7));
                bit++;
            }
        }
        if (bit != 128) throw new InvalidOperationException($"RefBitWriter 期望 128 bit，实际 {bit}");
        return dst;
    }

    private static double EncodedError(byte[] blocks, RgbaImage source)
    {
        var decoded = new BcDecoder().DecodeRaw(blocks, source.Width, source.Height, CompressionFormat.Bc7);
        double sum = 0;
        for (int i = 0; i < decoded.Length; i++)
        {
            int o = i * 4;
            sum += Math.Abs(decoded[i].r - source.Pixels[o]);
            sum += Math.Abs(decoded[i].g - source.Pixels[o + 1]);
            sum += Math.Abs(decoded[i].b - source.Pixels[o + 2]);
            sum += Math.Abs(decoded[i].a - source.Pixels[o + 3]);
        }
        return decoded.Length > 0 ? sum / (decoded.Length * 4.0) : 0;
    }

    /// <summary>用与 verify/bench 相同的 BCnEncoder 解码，返回每块的 RGBA 平方误差和。</summary>
    private static double[] DecodedBlockSse(RgbaImage img, byte[] blocks)
    {
        var dec = new BcDecoder().DecodeRaw(blocks, img.Width, img.Height, CompressionFormat.Bc7);
        int bxCount = (img.Width + 3) / 4, byCount = (img.Height + 3) / 4;
        var sse = new double[bxCount * byCount];
        for (int by = 0; by < byCount; by++)
        {
            for (int bx = 0; bx < bxCount; bx++)
            {
                double e = 0;
                for (int y = 0; y < 4; y++)
                {
                    for (int x = 0; x < 4; x++)
                    {
                        int px = Math.Min(bx * 4 + x, img.Width - 1);
                        int py = Math.Min(by * 4 + y, img.Height - 1);
                        int i = py * img.Width + px, o = i * 4;
                        e += Sq(dec[i].r - img.Pixels[o]) + Sq(dec[i].g - img.Pixels[o + 1])
                           + Sq(dec[i].b - img.Pixels[o + 2]) + Sq(dec[i].a - img.Pixels[o + 3]);
                    }
                }
                sse[by * bxCount + bx] = e;
            }
        }
        return sse;
    }

    /// <summary>按块坐标取出 4×4 像素（边缘按钳制复制，与编码器一致）。</summary>
    private static byte[] BlockPixels(RgbaImage img, int bx, int by)
    {
        var px = new byte[16 * 4];
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int sx = Math.Min(bx * 4 + x, img.Width - 1);
                int sy = Math.Min(by * 4 + y, img.Height - 1);
                int si = (sy * img.Width + sx) * 4, di = (y * 4 + x) * 4;
                px[di] = img.Pixels[si];
                px[di + 1] = img.Pixels[si + 1];
                px[di + 2] = img.Pixels[si + 2];
                px[di + 3] = img.Pixels[si + 3];
            }
        }
        return px;
    }

    /// <summary>
    /// 平铺一个真实立绘里的 4x4 边缘块：暗部不透明、亮部半透明、含白色高光。
    /// v1 的 4D 包围盒会把它配成「黑→白」的对角线，整块褪成灰度。
    /// </summary>
    /// <summary>
    /// 手工构造模式 4 黄金向量：端点固定为 颜色 黑→白（RGB0=0/RGB1=31）、alpha 0→255（A0=0/A1=63），
    /// 端点按通道成对 R0 R1 G0 G1 B0 B1 A0 A1 写出；索引 uniform（idx2 供 2bit 流、idx3 供 3bit 流），
    /// selector 决定哪条流是颜色槽。
    /// </summary>
    private static byte[] CraftMode4Vector(int rotation, int selector, int idx2, int idx3)
    {
        byte[] dst = new byte[16];
        int bit = 0;
        void W(uint v, int n) { for (int i = 0; i < n; i++) { if (((v >> i) & 1) != 0) dst[bit >> 3] |= (byte)(1 << (bit & 7)); bit++; } }

        W(0x10, 5);                 // mode 4
        W((uint)rotation, 2);
        W((uint)selector, 1);
        W(0, 5); W(31, 5);          // R0 R1
        W(0, 5); W(31, 5);          // G0 G1
        W(0, 5); W(31, 5);          // B0 B1
        W(0, 6); W(63, 6);          // A0 A1

        // 物理流顺序固定：先 2bit 宽（锚点 1 bit）、后 3bit 宽（锚点 2 bit）
        for (int i = 0; i < 16; i++)
            W((uint)(i == 0 ? (idx2 & 1) : idx2), i == 0 ? 1 : 2);
        for (int i = 0; i < 16; i++)
            W((uint)(i == 0 ? (idx3 & 3) : idx3), i == 0 ? 2 : 3);
        return dst;
    }

    /// <summary>手工构造模式 6 黄金向量：端点全 0，p0=1/p1=0，索引全 0。</summary>
    private static byte[] CraftMode6Vector()
    {
        byte[] dst = new byte[16];
        int bit = 0;
        void W(int v, int n) { for (int i = 0; i < n; i++) { if (((v >> i) & 1) != 0) dst[bit >> 3] |= (byte)(1 << (bit & 7)); bit++; } }
        W(0x40, 7);
        for (int c = 0; c < 4; c++) { W(0, 7); W(0, 7); }
        W(1, 1); W(0, 1);              // p0, p1
        W(0, 3);                      // index0 (3bit)
        for (int i = 1; i < 16; i++) W(0, 4);
        return dst;
    }

    /// <summary>
    /// 手工构造模式 7 黄金向量。ep[endpoint][channel] 为 5bit 原始端点，pBits 为 4 个端点级 p-bit，
    /// idx 为 16 个 texel 索引（两锚点 texel 只写 1bit，必须 &lt;2）。
    /// </summary>
    private static byte[] CraftMode7Vector(int partition, int[][] ep, int[] pBits, int[] idx)
    {
        byte[] dst = new byte[16];
        int bit = 0;
        void W(int v, int n) { for (int i = 0; i < n; i++) { if (((v >> i) & 1) != 0) dst[bit >> 3] |= (byte)(1 << (bit & 7)); bit++; } }
        W(0x80, 8);
        W(partition, 6);
        for (int ch = 0; ch < 4; ch++)
            for (int e = 0; e < 4; e++) W(ep[e][ch], 5);
        for (int e = 0; e < 4; e++) W(pBits[e], 1);
        int anchor = Bc7V5Encoder.Anchor2Of(partition);
        for (int i = 0; i < 16; i++)
            W(idx[i], i == 0 || i == anchor ? 1 : 2);
        if (bit != 128) throw new InvalidOperationException("mode7 黄金向量位预算不为 128: " + bit);
        return dst;
    }

    private static bool DecodeTextEqualsSpec(byte[] block, params int[] rgba)
    {
        byte[] spec = Bc7V5Encoder.DecodeBlockSpec(block);
        for (int c = 0; c < rgba.Length; c++) if (spec[c] != rgba[c]) return false;
        return true;
    }

    /// <summary>解码单个模式 4 块并输出每个 texel 的 RGBA 文本（诊断用）。</summary>
    private static string DecodeBlockText(byte[] block)
    {
        var dec = new BcDecoder().DecodeRaw(block, 4, 4, CompressionFormat.Bc7);
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < 16; i++)
        {
            sb.Append($"t{i}=({dec[i].r},{dec[i].g},{dec[i].b},{dec[i].a}) ");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 反相关夹具：每个 4x4 块内 RGB 与 alpha 反方向、G 独立成第二条线。
    /// 模式 6 只能在 4D 空间画一条线，必然两头妥协；模式 4 的两条独立索引流正中靶心。
    /// </summary>
    private static void FillAntiCorrelated(RgbaImage img)
    {
        for (int y = 0; y < img.Height; y++)
        {
            for (int x = 0; x < img.Width; x++)
            {
                int u = x & 3, v = y & 3;
                int o = (y * img.Width + x) * 4;
                img.Pixels[o] = (byte)(u * 85);
                img.Pixels[o + 1] = (byte)(v * 85);
                img.Pixels[o + 2] = (byte)Math.Min(255, (u + v) * 43);
                img.Pixels[o + 3] = (byte)(255 - u * 85);
            }
        }
    }

    /// <summary>单块（4x4）解码回读的平均绝对误差，用于模式 4 语义往返测试。</summary>
    private static double BlockMeanAbsErr(byte[] block, byte[] px)
    {
        var dec = new BcDecoder().DecodeRaw(block, 4, 4, CompressionFormat.Bc7);
        double sum = 0;
        for (int i = 0; i < 16; i++)
        {
            int o = i * 4;
            sum += Math.Abs(dec[i].r - px[o]);
            sum += Math.Abs(dec[i].g - px[o + 1]);
            sum += Math.Abs(dec[i].b - px[o + 2]);
            sum += Math.Abs(dec[i].a - px[o + 3]);
        }
        return sum / 64.0;
    }

    private static void FillHardEdgeBlock(RgbaImage img)
    {
        byte[,] block =
        {
            { 141, 149, 159, 13 }, { 61, 52, 66, 163 }, { 51, 37, 47, 246 }, { 182, 173, 179, 246 },
            { 73, 73, 90, 120 }, { 47, 36, 48, 242 }, { 143, 133, 141, 245 }, { 255, 252, 255, 255 },
            { 32, 28, 40, 229 }, { 96, 85, 92, 239 }, { 245, 242, 247, 248 }, { 255, 254, 255, 255 },
            { 77, 63, 72, 239 }, { 221, 217, 223, 241 }, { 255, 255, 255, 255 }, { 255, 250, 251, 255 },
        };

        for (int y = 0; y < img.Height; y++)
        {
            for (int x = 0; x < img.Width; x++)
            {
                int src = (y % 4) * 4 + (x % 4);
                int o = (y * img.Width + x) * 4;
                for (int c = 0; c < 4; c++) img.Pixels[o + c] = block[src, c];
            }
        }
    }

    private static double EncodedRgbError(byte[] blocks, RgbaImage source)
    {
        var decoded = new BcDecoder().DecodeRaw(blocks, source.Width, source.Height, CompressionFormat.Bc7);
        double sum = 0;
        for (int i = 0; i < decoded.Length; i++)
        {
            int o = i * 4;
            sum += Math.Abs(decoded[i].r - source.Pixels[o]);
            sum += Math.Abs(decoded[i].g - source.Pixels[o + 1]);
            sum += Math.Abs(decoded[i].b - source.Pixels[o + 2]);
        }
        return decoded.Length > 0 ? sum / (decoded.Length * 3.0) : 0;
    }

    private static double EncodedAlphaError(byte[] blocks, RgbaImage source)
    {
        var decoded = new BcDecoder().DecodeRaw(blocks, source.Width, source.Height, CompressionFormat.Bc7);
        double sum = 0;
        for (int i = 0; i < decoded.Length; i++)
            sum += Math.Abs(decoded[i].a - source.Pixels[i * 4 + 3]);
        return decoded.Length > 0 ? sum / decoded.Length : 0;
    }

    private static string BuildAtlas(params (string name, int w, int h, bool pma)[] pages)
    {
        var sb = new System.Text.StringBuilder();
        bool first = true;
        foreach (var (name, w, h, pma) in pages)
        {
            if (!first) sb.AppendLine();
            first = false;
            sb.AppendLine(name);
            sb.AppendLine($"size: {w},{h}");
            sb.AppendLine("format: RGBA8888");
            sb.AppendLine("filter: Linear,Linear");
            sb.AppendLine("repeat: none");
            if (pma) sb.AppendLine("pma: true");
            sb.AppendLine("region");
            sb.AppendLine("  rotate: false");
            sb.AppendLine($"  xy: 0, 0");
            sb.AppendLine($"  size: {w}, {h}");
            sb.AppendLine($"  orig: {w}, {h}");
            sb.AppendLine("  offset: 0, 0");
            sb.AppendLine("  index: -1");
        }
        return sb.ToString();
    }

    private static void FillGradient(RgbaImage img, bool withAlpha, int transparentBorder)
    {
        for (int y = 0; y < img.Height; y++)
        {
            for (int x = 0; x < img.Width; x++)
            {
                int o = (y * img.Width + x) * 4;
                img.Pixels[o] = (byte)(x * 255 / Math.Max(1, img.Width - 1));
                img.Pixels[o + 1] = (byte)(y * 255 / Math.Max(1, img.Height - 1));
                img.Pixels[o + 2] = (byte)(128 + ((x + y) % 64));

                byte alpha = 255;
                if (withAlpha) alpha = (byte)(x * 255 / Math.Max(1, img.Width - 1));
                if (transparentBorder > 0 &&
                    (x < transparentBorder || y < transparentBorder ||
                     x >= img.Width - transparentBorder || y >= img.Height - transparentBorder))
                    alpha = 0;
                img.Pixels[o + 3] = alpha;
            }
        }
    }

    private static byte[] Slice(byte[] dds, DdsInfo info, int level)
    {
        int w = Math.Max(1, info.Width >> level);
        int h = Math.Max(1, info.Height >> level);
        int size = DdsFile.LevelBytes(w, h, info.BlockSize);
        int offset = info.DataOffset;
        for (int i = 0; i < level; i++)
        {
            int lw = Math.Max(1, info.Width >> i);
            int lh = Math.Max(1, info.Height >> i);
            offset += DdsFile.LevelBytes(lw, lh, info.BlockSize);
        }
        var block = new byte[size];
        Buffer.BlockCopy(dds, offset, block, 0, size);
        return block;
    }

    private static (double avgError, int minAlpha, long semiTransparent) DecodeAlpha(byte[] dds, DdsInfo info, RgbaImage source)
    {
        var format = info.IsBc7 ? CompressionFormat.Bc7 : CompressionFormat.Bc3;
        var decoded = new BcDecoder().DecodeRaw(Slice(dds, info, 0), info.Width, info.Height, format);

        long error = 0;
        long semi = 0;
        int min = 255;
        for (int y = 0; y < info.Height; y++)
        {
            for (int x = 0; x < info.Width; x++)
            {
                int i = y * info.Width + x;
                int a = decoded[i].a;
                if (a < min) min = a;
                if (a > 0 && a < 255) semi++;
                int sa = source.Pixels[i * 4 + 3];
                error += Math.Abs(a - sa);
            }
        }
        return ((double)error / (info.Width * info.Height), min, semi);
    }

    private static double ColorError(byte[] dds, DdsInfo info, RgbaImage source)
    {
        var format = info.IsBc7 ? CompressionFormat.Bc7 : CompressionFormat.Bc3;
        var decoded = new BcDecoder().DecodeRaw(Slice(dds, info, 0), info.Width, info.Height, format);

        long error = 0;
        for (int y = 0; y < info.Height; y++)
        {
            for (int x = 0; x < info.Width; x++)
            {
                int i = y * info.Width + x;
                int o = i * 4;
                error += Math.Abs(decoded[i].r - source.Pixels[o]);
                error += Math.Abs(decoded[i].g - source.Pixels[o + 1]);
                error += Math.Abs(decoded[i].b - source.Pixels[o + 2]);
            }
        }
        return (double)error / (info.Width * info.Height * 3);
    }

    private static double Sq(int d) => (double)d * d;

    /// <summary>
    /// 常量 alpha（128）、B 恒定（80），R/G 各自独立伪随机变化。
    /// 这是旧版“alpha 恒定即跳过模式 4”剪枝的反例：rotation 把 R 或 G 放进 alpha 槽后，
    /// 模式 4 的两条独立索引流正好能分别拟合这两个互不相关的通道。
    /// </summary>
    private static void FillConstAlphaTwoChannelNoise(RgbaImage img)
    {
        uint s = 0x9E3779B9u;
        for (int y = 0; y < img.Height; y++)
        {
            for (int x = 0; x < img.Width; x++)
            {
                s ^= s << 13; s ^= s >> 17; s ^= s << 5;
                int o = (y * img.Width + x) * 4;
                img.Pixels[o] = (byte)s;
                img.Pixels[o + 1] = (byte)(s >> 8);
                img.Pixels[o + 2] = 80;
                img.Pixels[o + 3] = 128;
            }
        }
    }

    private static void Check(string name, bool ok, string detail = "")
    {
        if (ok)
        {
            Console.WriteLine("PASS  " + name + (detail.Length > 0 ? "  (" + detail + ")" : ""));
        }
        else
        {
            _failures++;
            Console.WriteLine("FAIL  " + name + (detail.Length > 0 ? "  (" + detail + ")" : ""));
        }
    }
}
