# DdsPacker PNG 解码优化（2026-12-18）

> 依据独立审查（子代理 `png-decode-review`，DeepSeek-V4.1-Flash / high，只读）的结论实施。
> 改动范围仅 `Png.cs`；不改编码器、zstd、CLI、DDS 格式与游戏运行时接口。
> 证据目录：`迭代日志存放点/png_decode_2026-12-18/`。

## 1. 背景与口径修正

同口径 `pack --profile`（手机 proot / 手机平台 6 核 / .NET 10.0.16）在 zstd 9 时测得：
1152×2048 PNG 解码全段 132.2 ms（inflate 27.3 + unfilter 65.2 + RGBA 26.2 + 读/CRC 13.5）；
4K 为 380.7 ms（83.1 + 200.9 + 72.2 + 24.6）。zstd 默认改为 3 后，PNG 解码成为仅次于编码器的
第二段。审查要求先补“PNG 解码黄金样本 + decode-only 计时”，本报告按该顺序执行。

**口径修正（如实记录）**：审查时给出的各步绝对门槛（4K unfilter 150 ms、4K PNG 解码 ≤260 ms）
来自 `--profile` 冷进程数据；本次新建的 decode-only harness 在热身 + 交替配对下，4K 基线
total 约 215 ms、unfilter 约 103 ms（1152 total 约 52 ms、unfilter 约 19 ms）。因此本报告以
**相对配对收益**为门槛（原计划的相对门槛不变），绝对数字仅作记录。手机 4K 单次波动很大
（同轮基线从 215~300 ms），所有结论基于同进程新旧交替的配对差（≥9 对）与中位值，而非跨时间比。

## 2. 阶段 0：前置证据

- **黄金样本**（`make_png_golden.py` → `PngGoldenFixtures.cs`，接入 `SelfTest` 场景 L）：
  - 正例 96 个：color type 0/2/3/4/6 × 全部合法位深（15 种组合）× filter 0–4，另含窄图、
    非整除宽度、单行、单像素、16bit、tRNS 灰/RGB、调色板+tRNS、tRNS 长度不足、ct4/ct6 带
    tRNS（按语义忽略）等边界。
  - 负例 9 个：未知 filter、调色板越界、截断、CRC 错误、非法 ct/位深组合、Adam7、
    坏文件头、缺 IDAT、非法位深。
  - 期望 RGBA 由脚本按 PNG 规范独立计算并用 Pillow 13 交叉校验；96 个正例中 93 个经 Pillow
    全量 RGBA 校验一致，3 个差异及 1 个 Pillow 能力限制均已知：`trns_ct0_bd4_f3` 是 Pillow 不处理 4bit 灰度 tRNS
    （期望 alpha=0，Pillow 给 255）；`short_trns_ct0_bd8_f2` 与 `short_trns_ct2_bd8_f3`
    的 tRNS 长度不足，Pillow 直接拒绝打开而本解码器按原通用路径容错（视为无 tRNS，alpha=255）。
    另：`ct2_bd16+tRNS` 的 alpha 无法由 Pillow 交叉校验（Pillow RGB 模式丢弃 16bit 低字节且
    不按 tRNS 生成 alpha），脚本已核对 RGB 高字节与读到的 tRNS 值；`ct0_bd16` 已用 Pillow
    原始 16bit 值 + `transparency` 重建完整 RGBA 校验。上述差异均保留脚本按规范的期望并在
    `golden/manifest.csv` 与生成日志中记录。
  - 黄金期望以 RGBA SHA-256 固化，避免“自己写自己读”的自洽假象。
- **decode-only harness**（`harness/`，独立 csproj，不参与 DdsPacker 构建）：
  - 同时编译冻结基线 `PngBaselineCodec.cs`（改前 `Png.cs` 拷贝、仅改类名）与当前 `Png.cs`；
    同一进程内交替先后顺序做配对测量（默认 9 对，本次正式测量 15 对），记录 total 与
    inflate/unfilter/expand 分阶段值、RGBA SHA-256 是否一致。
  - `DdsPacker.csproj` 增加 `迭代日志存放点/png_decode_2026-12-18/**/*.cs` 的 `Compile Remove`。
- 基线产物 SHA-256 已冻结（`logs/baseline_artifact_sha256.txt`）：见第 5 节。

## 3. 分步实施与结果

| 步骤 | 内容 | 1152 unfilter / expand / total (ms) | 4K unfilter / expand / total (ms) |
|---|---|---|---|
| 基线 | 改前（9 对，min） | 18.81 / 15.73 / 52.36 | 102.84 / 55.23 / 214.73 |
| 1a | 原地去滤波 + 标量特化（保留 scan） | 21.72 / 19.16 / 63.07（同轮基线 22.75 / 19.14 / 64.67） | 118.78 / 60.60 / 256.96（同轮基线 130.54 / 59.42 / 262.51） |
| 1b | 删 scan 分配/拷贝，Expand 直接读 raw 带步长 | 19.43 / 18.13 / 62.94（同轮基线 23.75 / 19.17 / 72.00） | 111.46 / 60.52 / 243.12（同轮基线 131.70 / 59.57 / 270.73） |
| 2 | Expand 8bit 常见格式标量快路径 | 19.52 / 2.48 / 45.75（同轮基线 22.72 / 19.18 / 69.06） | 112.07 / 7.21 / 189.19（同轮基线 125.80 / 59.64 / 262.68） |
| 3 | 条件 Up SIMD（`Vector<byte>`，尾标量） | 12.53 / 2.31 / 36.80（同轮基线 22.34 / 19.20 / 64.45） | 97.10 / 6.70 / 173.26（同轮基线 125.15 / 59.26 / 257.73） |

注：上表各行来自独立进程/不同时间，机器降频与负载使绝对值不能跨行直接比较；每行括号内是同轮
交替基线，配对差见 `logs/harness_step*.txt`。正式 15 对的 paired_delta_avg：
1a 为 -6.0 ms（1152）/ -16.0 ms（4K）；1b 为 -19.1 / -23.2 ms；step2 为 -28.3 / -67.6 ms；
step3 为 -34.3 / -75.8 ms。全部配对中新旧 RGBA 输出一致。

- **1a**：单独未在 1152 上明确达到“unfilter 降 ≥10%”（约 -5%），4K 约 -9%；但与 1b 合并后
  （同轮基线对比）1152 unfilter -18%、4K -15%，且总耗时配对改善，故保留 1a/1b（1a 本身是
  1b 的前提且无行为变化）。偏差如实记录。
- **1b**：删 scan 后 4K 峰值少约 33 MB（`height*rowBytes`）；profile 的 unfilter 桶不再含 scan
  分配/清零，收益会部分落到后续 GC 桶，这是预期内的桶归因变化。
- **2**：Expand 4K 59.26→6.70 ms（-89%），1152 19.20→2.31 ms（-88%），超过计划门槛
  （≤45 ms / 4K），且黄金样本覆盖全部格式路径。
- **3**：审查原条件“4K unfilter 仍 >150 ms”来自 profile 冷口径；decode-only 下基线已 <150 ms，
  但 1/2 后 unfilter 仍占总解码约 53~59%（4K 112/189 ms，1152 19.5/45.8 ms），且 4K 行 filter
  中 Up 占 46%、1152 占 77%，故按“Up 占比显著、收益实测”的实质条件实施。用
  `Vector<byte>` 对 filter 2 做模 256 加法，尾部标量兜底；4K unfilter 112.07→97.10 ms（-13%），
  1152 19.52→12.53 ms（-36%），总耗时进一步改善；未使用 unsafe、未引新依赖。
- 未实施：Parallel.For、Paeth/Average/Sub SIMD、inflate/CRC/读文件优化、libdeflate/融合/流式
  inflate（按审查结论不纳入本批）。

## 4. 正确性与兼容性

- 黄金样本 105 条全部通过（`selftest` 场景 L）；负例异常类型与消息前缀符合现状。正例同时断言宽高与 RGBA SHA-256；负例 9 条均 PASS（那 1 条预期 FAIL 是 `verify` 对清单产物缺失的 E2 负例，与 PNG 无关）。
- `selftest` 现为 **235 PASS + 1 条预期负例 FAIL**（原 130 + 场景 L 105：96 正例 + 9 负例），
  退出码 0，末行“自检全部通过 ✔”。
- 原地去滤波约束均已满足：首行零 prev、`rowStride=rowBytes+1`、raw 偏移 +1、`raw.LongLength
  < expected` 校验、尾部最多 65536 字节、未知 filter 逐行抛错、索引/异常路径不变。
- `PngCodec` 仅被 `Packer`（pack）、`Verifier`（verify --deep）、`Bench` 调用；`IconGen` 只用
  `PngCodec.Write`。公共 CLI、DDS 头、游戏运行时接口均未改；v1~v6 编码器与 zstd 未改。

## 5. 打包产物逐字节回归

改前改后默认（v6 + zstd 3）与 `--no-zstd` 产物 SHA-256 完全一致：

| 产物 | SHA-256 |
|---|---|
| 1152 `.dds.zstd` | `b4a785df65e93a0e7a5686a828ccfb48d38856a00b429eed562ca8936ba76f71` |
| 1152 `.dds` | `a4036af9a479da8d84faecfbafbb789c87c7b6606fd4638a18b2cc8220960971` |
| 4K `.dds.zstd` | `b8a6526bf23e8642829ad47a88e1be33dd0019c46d20c234786c753e2d9bd76f` |
| 4K `.dds` | `e4665071c7a604794639c584767628c1f17d77e0ea537db8447401e5905b9d72` |

## 6. 端到端 `pack --profile`（zstd 3，5 个独立进程，改后）

| 素材 | inflate min | unfilter min | RGBA min | 页内合计 min |
|---|---:|---:|---:|---:|
| 1152×2048 | 31.62 | 46.23 | 6.73 | 1260.14 |
| 2160×3840 | 94.25 | 173.96 | 18.04 | 2472.38 |

手机当前负载下总耗时含编码器波动（比早先记录慢），但 PNG 解码三段相对旧 profile（1152：
27/65/26；4K：83/201/72）在 expand/unfilter 上明显下降；以 decode-only 配对结果为准。

## 7. 复现

```bash
cd /storage/emulated/0/创作资料库/AzureArchiveOptimizer/tools/DdsPacker
/opt/dotnet/dotnet build -c Release
/opt/dotnet/dotnet bin/Release/net6.0/DdsPacker.dll selftest     # 期望 235 PASS + 1 预期 FAIL
python3 迭代日志存放点/png_decode_2026-12-18/prepare_refs.py     # 生成 /tmp/Image_ref_05.png
cd 迭代日志存放点/png_decode_2026-12-18/harness
/opt/dotnet/dotnet build -c Release
/opt/dotnet/dotnet bin/Release/net10.0/PngDecodeBench.dll \
  ../../../迭代日志存放点/v6_eval_2026-12-17/ref_full_1152x2048.png /tmp/Image_ref_05.png --repeats 9
python3 ../make_png_golden.py   # 重新生成黄金夹具（需 Pillow；会更新 PngGoldenFixtures.cs）
```

> 黄金夹具哈希已固化；重新生成脚本前确认解码语义未变。手机数字不能直接外推到 桌面基准机（2C4T）；
> 主计时机 桌面基准机（2C4T） 上的 decode-only 复测已于 2026-12-18 完成，见 §9。

## 8. 审查后补强（P2/P3，2026-12-18）

- Pillow 交叉校验补强：`ct0_bd16` 改为用 Pillow 原始 16bit 值 + `transparency` 重建完整 RGBA 比较；
  `ct2_bd16+tRNS` 的 Pillow 限制在报告/日志中明确记录，不再笼统声称“全部一致”。
- 新增 4 个快路径条件专项样本（96 正例）：tRNS 长度不足的 ct0/ct2、ct4/ct6 带 tRNS（忽略）。
- `PngGoldenFixtures.Case` 增加 Width/Height，`PngGoldenTests` 同时断言尺寸与 RGBA 哈希。
- harness 正式计时对也逐对比较宽高与 RGBA 字节，不一致计入 failures（不再只看热身阶段）。
- 删除 `Expand` 中已不再使用的 `channels`/`bitsPerPixel`（P3），Release 仍 0 警告。
- `--profile` 桶口径变化已补入 README-DdsPacker（unfilter 不再含 scan 分配/清零）。
- 复测：`selftest` 235 PASS + 1 预期 FAIL；harness 9 对全部 equal，`RESULT: RGBA identical`。
  日志：`logs/selftest_step3_p2fix.txt`、`logs/harness_step3_p2fix.txt`、`logs/golden_generate.txt`。

## 9. 主计时机 桌面基准机（2C4T） 的 decode-only 复测（2026-12-18）

- **环境**：本机 桌面基准机（2C4T）（2 核 4 线程）/ 3.7 GB / Windows 10 19045；.NET SDK 10.0.400、运行时 10.0.11；
  harness 与手机相同（`PngDecodeBench`，Release，Profile=true，改前冻结 `PngBaselineCodec` 对当前
  `PngCodec`，同进程交替配对，仅测 `Decode(byte[])`）。手机对照环境为 proot / 手机平台 / .NET 10.0.16。
- **素材**（RGBA SHA-256 与手机正式日志一致）：
  - 1152×2048：`迭代日志存放点/v6_eval_2026-12-17/ref_full_1152x2048.png`（1,515,717 B，
    RGBA `a647e5b1…f40b406`）。
  - 4K 2160×3840：`AI绘图/参考图/Image_ref_05.png`（4,111,692 B，RGBA `c0169540…1c3e001`；
    PNG 文件 sha256 `f71321cc…`、webp 源 sha256 `4caafc17…`，与 `logs/ref_4k_hash.txt` 一致）。
    `prepare_refs.py` 内的 `/storage/...`、`/tmp` 路径仍为手机口径；本次在 PC 上直接使用同哈希 PNG，
    未运行该脚本。
- **方法**：3 个独立进程，每个进程对两张图各 `--repeats 15`（共 90 对正式计时）；每进程每图先 3 次热身。
  日志 `logs/i3_2026-12-18/run{1,2,3}.txt`，汇总 `logs/i3_2026-12-18/summary.txt`。

**total 耗时**（ms，min / med；配对均值 Δ = 15 对 `cur − base` 的平均）：

| 图 | 进程 | 基线 min / med | 改后 min / med | 配对均值 Δ | 降幅（min / 配对均值） |
|---|---|---:|---:|---:|---:|
| 1152×2048 | run1 | 117.33 / 162.14 | 70.28 / 106.02 | −55.30 | −40.1% / −33.4% |
| 1152×2048 | run2 | 103.80 / 132.79 | 59.07 / 76.60 | −69.38 | −43.1% / −46.4% |
| 1152×2048 | run3 | 75.47 / 91.36 | 45.97 / 55.68 | −44.43 | −39.1% / −43.7% |
| 4K 2160×3840 | run1 | 500.15 / 579.17 | 320.27 / 396.59 | −202.59 | −36.0% / −33.1% |
| 4K 2160×3840 | run2 | 284.74 / 335.71 | 204.78 / 222.29 | −105.46 | −28.1% / −31.8% |
| 4K 2160×3840 | run3 | 300.45 / 317.96 | 209.20 / 224.11 | −95.32 | −30.4% / −29.5% |

**分阶段**（ms；3 个独立进程逐项取最小，括号为相对基线降幅）：

| 图 | inflate | unfilter | expand | total |
|---|---|---|---|---:|
| 1152×2048 | 22.34 → 22.84（+2.2%） | 24.26 → 12.30（−49.3%） | 21.69 → 4.29（−80.2%） | 75.47 → 45.97（−39.1%） |
| 4K 2160×3840 | 78.22 → 75.28（−3.8%） | 122.67 → 90.16（−26.5%） | 61.10 → 15.95（−73.9%） | 284.74 → 204.78（−28.1%） |

- **正确性**：3 进程 × 2 图 × 15 对 = 90 对正式计时全部 `equal=True`（另每进程每图 3 次热身比较），
  三份日志均以 `RESULT: RGBA identical in all pairs` 结束；两图 RGBA SHA-256 与手机日志相同。
- **桌面机 上 selftest 复核**：`dotnet build -c Release` 0 警告 0 错误；`dotnet bin\Release\net6.0\DdsPacker.dll selftest`
  为 **235 PASS + 1 条预期负例 FAIL**（`alpha.png.dds.zstd 缺少产物`），退出码 0，末行“自检全部通过 ✔”
  （`logs/i3_2026-12-18/selftest_i3.txt`）。
- **结论**：
  - 方向与手机一致：每个进程配对的 total 都下降（1152 降 39~43%，4K 降 28~36%）；
    三轮取最小 1152 total 0.609×、4K total 0.719×。
  - Expand 收益最大（−74~−84%），unfilter 同轮 −21~−58%；inflate 代码未改，其上下波动
    （1152 run2 +24.7% 最大）属计时噪声/负载，不代表退化。
  - run1 绝对值明显偏慢（4K 基线 500 ms，另两轮 285~300 ms），但同轮配对降幅仍有 −36% / −40%，
    故以同轮配对差与三轮取最小为结论，不跨进程直接比较绝对值。
  - 桌面机 绝对值高于手机 proot 同口径（三轮最小 total：1152 75.47 / 45.97 ms vs 手机 64.45 / 36.80 ms；
    4K 284.74 / 204.78 ms vs 257.73 / 173.26 ms；机器与运行时版本不同，仅作参考）。
  - 本次只复测最终版 vs 基线的 decode-only，不重跑 1a/1b/step2/step3 中间步骤。同机 `pack --profile` 与 zstd 绝对值的复测另见 `DdsPacker-e2e分阶段耗时记录-2026-12-17.md` §7 与 `DdsPacker-zstd档位测试-2026-12-18.md` 的 桌面机 小节：默认 v6+zstd3 页内合计最小 2160.81 ms（1152）/ 3431.79 ms（4K），产物哈希与手机一致。
