# DdsPacker 编码器 V8 迭代报告（R3 分段预算 MoE + frob 协方差集中度判别）

- 完成日期：2026-12-30
- 定级：**L2（新编码器代际）**；实施轮次：R1（P0 No-Go 终止）→ R2（实现并过部分终门，分支 B）→ **R3（最终落地版本）**。
- 最终生效定位：**方案 Q（质量追赶型）+ 分支 A2**（CLI/Packer 默认编码器保持 **`v7`**；GUI「更重画质」预设由 `v4` 切换为 **`v8`**；「推荐」`v7` 与「兼容」`DXT5` 不变）。
- 开源同步：本文件为公开版本迭代报告（收录于开源仓库 `docs/`）。**本公开仓库的 CLI/Packer 默认编码器恒为 `v7`，`v8` 通过 `--encoder v8` 显式使用**；文中“内部 GUI 1.0.1 预设”描述的是作者内部完整分发树的分支 A2 结果。

## 1. 交付物与版本纪律

| 项 | 内容 |
|---|---|
| 自包含编码器 | `tools/DdsPacker/Bc7V8Encoder.cs`（约 1785 行，`namespace DdsPacker; internal static class Bc7V8Encoder`） |
| 自包含纪律 | 从冻结 `Bc7V7Encoder.cs` 原样复制基础算法起步改造，不调用 `Bc7V7Encoder` 内部实现；独立 `_blockCache`、`BlockScratch`、统计与测试钩子；`DdsPacker.csproj` 未修改（SDK 默认 `**/*.cs` 编译自动包含） |
| v1~v7 冻结 | `bc7` 的 v1~v7 七个编码器文件 SHA-256 与 P0 初始基线 7/7 `OK`（证据 `v8_eval_2026-12-30/baseline_encoder_sha256.txt` 与各阶段复核） |
| 默认与路由 | `BlockEncoder`/`Packer.PackOptions` 默认 `"v7"`；`--encoder v8` 为显式可选档并用于 GUI「更重画质」预设；与 `--format dxt5` 或 `--quality best` 同用时按既有规则打印告警并忽略（自检 N11 验证） |
| 模式输出 | 仅输出 BC7 模式 6 与模式 4；`Mode4TryThreshold = 96` 与模式 6 p-bit/refit 完全不改 |

## 2. R3 架构与参数

### 2.1 分段预算 MoE 路由

1. **共享主干（模式 6）**：V7 原样 `BuildMode6Block`；`err6 ≤ 96` 直接输出模式 6。
2. **中残差层 `96 < err6 ≤ 4096`（V7 直通层）**：执行 E0 `(rot1, selBest)`；`rot1 != 0` 时执行 E1 `(0, selBest)`（`rot1 == 0` 时跳过与 E0 完全同配置的第二次拟合，严格 `<` 平局规则下结果与 V7 逐字节等价）。本层**不计算判别特征、不运行 E2/E3**，自检 N12 实测中残差合成图与 V7 整图逐字节一致。
3. **重残差层 `err6 > 4096`（稀疏专家判别层）**：计算协方差能量集中度 `frob = ΣC[a,b]² / (tr² + 1.0)`（C 为 4×4 像素 4 通道总体协方差矩阵；无幂迭代、无开方、单次除法、专用缓冲零堆分配）。恒执行 E0；若 `frob < θ_frob` 判为噪声只保留 E0/模式 6 候选；若 `frob ≥ θ_frob` 在总配置执行上限 `MaxExperts`（含 E0）内按槽序 `[E2, E1, E3]` 与谓词去重追加专家：
   - E2 `(rot1, 1-selBest)`：`p2 = true`；
   - E1 `(0, selBest)`：`p1 = (r0 > θ_gain) || !feas0`；
   - E3 `(0, 1-selBest)`：`p3 = (!feas0) || (r0 > θ_gain)`；
   其中 `r0 = eSpec0/(exact6+1.0)`，`feas0` 表示 E0 在 W8Spec 与 W8Legacy 两表下均严格 `< exact6`。
4. **组合裁决（WTA）**：已执行且双口径合规（`eSpec < exact6 && eLegacy < exact6`）的槽位按固定槽序 `E0→E1→E2→E3` 取 `eSpec` 最小者（严格 `<` 平局保留先槽）；无合规者回退模式 6。因此 **A2 结构保证成立**（采纳的模式 4 块在两表下均严格优于本块模式 6），但**不保证任意图或逐块 PSNR 不劣于 V7/V4**。

### 2.2 P0 冻结参数与选择过程

- 冻结常量：`R3ThetaFrob = 0.5`、`R3ThetaGain = 0.8`、`R3MaxExperts = 4`（P0 冻结 JSON SHA-256 `df79746891ca1776c0281016ce9598bd72c612a90ec1aba590bfd42e29d45a93`）。
- 参数域：56 组唯一三元组（`θ_frob∈{0.40,0.42,0.44,0.45,0.46,0.48,0.50}` × `θ_gain∈{0.35,0.50,0.65,0.80}` × `MaxExperts∈{3,4}`），无局部细化。
- P0 前置自检：直链未改生产 `Bc7V7Encoder` 与 `V7OrigRefEncoder` 输出在 Tune 4 图逐字节一致（4/4）；离线求值与实时 `EncodeR3` 在 36 组不同参数 × 3 张 Tune 图上字节一致、`Mode4Configs` 计数相等、PSNR 差 `<1e-9 dB`（**108/108**）。
- 56/56 过 Tune 离线质量门，按预注册排序（normal 配置数比升序 → cutout PSNR 降序 → 字典序）取 Top-8，各做 3 个串行独立 OS 进程 × 2+20 pass 真配对测速，6/8 过 P0 Tune 速度子门；按闭集并列规则选定 `idx=2` `(0.5, 0.8, 4)`。
- **冻结后一次性核验全部通过**：
  - 全新 Holdout **10/10**（4K 两个未触碰坐标裁切 `crop4k_A` 46.53 vs V7 45.29、`crop4k_B` 42.26 vs 41.49，8 张新种子合成图每张 +0.21~0.23 dB，且缓存开/关输出字节全一致）；
  - `big` 3 进程短测 `t_V8/t_V7` 中位 **0.9059 ≤ 1.05**；1152 `PSNR_V8 = 43.917 ≥ V7` 且 `S_V8 = 480 ≤ 555`。

## 3. 三轮迭代演进与教训摘要

- **R1（MoE 参考，四槽 E0~E3 + E0 实测反馈谓词）**：L2 审查获批后 P0 离线求值显示质量可达（cutout 44.018 dB），但 noise 必跑专家配置数 ≥1.81×V7（`noise/V7` 实测 1.13~1.62 > 1.05），P0 No-Go 未写生产代码。教训：纯残差比谓词分不清“噪声块”与“高收益结构边缘块”；线性单斜率成本模型在并行小图上拟合出负斜率。
- **R2（加 12 次幂迭代 `pcaConc` 噪声判别门）**：P0 用真 V7 基线实测选参判 GO，实现自包含 `Bc7V8Encoder.cs`（自检 253 PASS）。P2 质量大幅提升（cutout 43.98、1152 PSNR +5.07 dB），但所有门块计算幂迭代特征导致 `noise/V7=1.068`、`big/V7=1.151`、5 图 GM/V7=1.1546（超 1.15）且 1152 `S_V8=865>555` 四项未过，落分支 B 仅留实验档。
- **R3（分段预算 + 无迭代 `frob`）**：利用 V7 自身 K1d/K1a 分段结构，把判别特征和额外专家预算集中到误差增益贡献 97.5% 的 `err6>4096` 重残差段，中残差段零特征直通 V7；`frob` 替代幂迭代 `pcaConc` 后单门块无循环除法，噪声配置比回落到 ~1.000。

## 4. 测试与验收协议（含用户批准的 1152 门限调整）

### 4.1 用户批准的 1152 速度门限变更（2026-12-30）

R3 首轮 P2 正式终门其余 G 项全过，仅 1152 bench `t_V8/t_V4 = 0.869974 > 0.75` 未过（当时按预注册判分支 B）。用户随后要求“1152 门限按 V7 的 0.785 口径重新评估”，并明确选择将 1152 速度项由 `t_V8/t_V4 ≤ 0.75` 改为 **`t_V8/t_V7 ≤ 1.15`**（同时直接测得正式同协议下 V7 在 1152 的 `t_V7/t_V4` 跨批中位基线为 **0.78670**，证据 `v8_eval_2026-12-30/v7_1152_check/`）。

按新 1152 门对**同一冻结生产代码**（`Bc7V8Encoder.cs` 哈希 `4257d657fedf79dde96f00111889143cf7dec7ba8d07d51fedb4005bccbac3bf` 在 P2 前后未变）已冻结的正式 7×20 原始日志与质量测量判定：**G = true，D = false → 分支 A2**。编码器二进制与计时逻辑未做任何改参或复测挑优（该 1152 子门实测 `1.108902 ≤ 1.15` 直接通过）。

### 4.2 正式测量环境与方法

- 机器：Linux 沙箱，5 vCPU AMD EPYC 9K65，.NET SDK 6.0.301 / 运行时 6.0.6（GUI 跨平台 win-x64 发布另用隔离 SDK 6.0.428）。
- 配对计时：Release，`DOTNET_TieredCompilation=0`，`PriorityClass=High`，`--pair A,B --repeat 20`（2 预热 AB/BA + 20 记录 pass ABBA），计时仅包 `Encode`，`TrackStats=false`，每 pass 清双方缓存、缓存开。两组独立序列：`--pair v4,v8` 与 `--pair v7,v8` 各 **7 批 × N=20**，每（批,图）独立子进程按固定顺序执行。
- 统计：直接解析 `pair_summary_exact` 未舍入 `R` 格式 `median_ratio` 作 `r_{k,i}`，自算跨批中位 `r_i`、批 `GM_k` 与 5 图 GM；`--ours v8 --compare-to v4` 同次读取 `psnr_exact`、`edge_exact` 与 `significant_worse_vs_v4=<key>`。

## 5. P2 终门实测结果汇总（按分支 A2 生效时口径）

### 5.1 质量、尾部与结构（全部通过）

| 图 | V8 PSNR (dB) | V7 PSNR | V4 PSNR | closure | `S_V8`（ref=V4） | 其它门 |
|---|---:|---:|---:|---:|---:|---|
| cutout_alpha_512 | **44.0242** | 40.0794 | 44.0104 | **1.0035**（≥0.85） | **40**（≤81） | 边缘 MAE `edge_exact` **8.1858 ≤ 9.0** |
| opaque_texture_512 | 51.6751 | 51.6751 | 51.6915 | — | 19 | 与 V7 未舍入 PSNR 精确相等 |
| normal_512 | **27.0003** | 26.7963 | 27.0531 | — | 3397（S_V7=7660） | ≥V7+0.05 且 ≥V4−0.20 |
| noise_512 | 14.4898 | 14.4898 | 14.6507 | — | 8239（与 V7 同） | 与 V7 未舍入 PSNR 精确相等 |
| big_alpha_512 | **46.2626** | 46.1282 | 46.2818 | 0.8747 | 34（S_V7=50） | ≥V7 且 ≥V2 |
| ui_512 | **48.7182** | 47.6617 | 48.7169 | **1.0012**（≥0.60） | 3（S_V7=54） | ≥V4−0.35 且 ≥V4−0.35（实测高于 V4） |
| 1152×2048 | **43.9175** | 38.6945 | 43.8954 | 1.0042 | **480**（≤`⌊0.25×2223⌋`=555） | PSNR 超 V7 +5.22 dB |
| 4K 2160×3840 | **46.1847** | 44.8384 | 46.1941 | 0.9931 | 1583（S_V7=4247） | 高于 V7 +1.35 dB、仅比 V4 低 0.009 dB |

- 8 张图 `PSNR_V8 ≥ PSNR_V7` 且 `≥ PSNR_V2` 全部成立（含精确相等项）。
- **外部结构门**：同程序集链接生产 `Bc7V8Encoder.cs`、关缓存编码 **106,496** 个非缓存块（其中 70,489 个输出模式 4），`W8Spec` 与 `W8Legacy` 严格 `< exact6` 违规数 **0**，`BCnEncoder` 解码失败 **0**。
- **自检**：`selftest` 在默认与 `DOTNET_TieredCompilation=0` 下均为 **253 PASS + 1 条预期负例 FAIL**（`alpha.png.dds.zstd 缺少产物`），**退出码 0**，末行 `自检全部通过 ✔`（保留旧 241 条 + 新增场景 N 12 条；N6/N7/N12 按 R3 防空过规则更新）。缓存开/关、冷热、串并行、`TrackStats` 开关输出字节一致；与 V7 缓存隔离；`--pair v6,v7` 保持字节相等退出 0 / 不等退出 1 的旧语义，`--pair v4,v8`、`--pair v7,v8` 退出码 0。

### 5.2 速度（正式 7×20 跨批中位 `r_i`）

| 指标 | 实测值 | 生效门限 | 结论 |
|---|---:|---:|---|
| 5 图 GM `t_V8/t_V4` | **0.58201**（7/7 批 `GM_k≤0.70`） | ≤ 0.70（且 ≥5/7 批） | PASS |
| cutout `t_V8/t_V4` | 0.68304 | ≤ 0.88 | PASS |
| normal / noise `t_V8/t_V4` | 0.50624 / 0.36788 | 各 ≤ 0.70 | PASS |
| 5 图 GM `t_V8/t_V7` | **1.07862**（7/7 批 `GM_k≤1.15`） | ≤ 1.15（且 ≥5/7 批） | PASS |
| opaque / noise / big `t_V8/t_V7` | **1.03459 / 1.02094 / 1.01318** | 各 ≤ 1.05 | PASS |
| cutout `t_V8/t_V7` | 1.02951 | ≤ 1.30 | PASS |
| normal `t_V8/t_V7` | 1.32511 | ≤ 1.65 | PASS |
| 1152 `t_V8/t_V7`（用户批准的新口径） | **1.10890** | **≤ 1.15** | PASS |
| 4K bench `t_V8/t_V4` | **0.72516** | ≤ 0.80 | PASS |
| e2e `pack` 1152 `--profile` `合计`（v8/v4，5 进程中位再取中位） | **0.87898** | ≤ 0.90 | PASS |
| V8 `pack --no-zstd` level 0 PSNR 与 bench 差 | **0.00 dB**；`verify` 退出码 **0** | ≤0.01 dB、退出码 0 | PASS |

- 附加门 **D**（5 图 GM `t_V8/t_V7 ≤1.03` 且 5 图单图均 `≤1.10`）：实测 GM 1.0786、normal/V7 1.3251，**D = false** → 不将 CLI 默认切到 v8，走分支 A2。

## 6. 作者内部完整分发树的分支 A2 切换与三包验证（供参考；本公开仓库不含 GUI 工程）

### 6.1 内部默认与 GUI 预设（精确值）

- `BlockEncoder` 默认参数与 `Packer.PackOptions.Encoder`：仍为 **`"v7"`**（自检 N10 直接断言）。
- GUI `PackArgs`：
  - `PresetRecommended = "推荐（默认，BC7·v7）"` → `--format bc7 --encoder v7`；
  - `PresetBalanced = "更重画质（BC7·v8）"` → `--format bc7 --encoder v8`；
  - `PresetCompat = "老显卡兼容（DXT5）"` → `--format dxt5`（不传 `--encoder`）。
- `PackArgs.Build` 显式按 `PresetBalanced` 常量映射 `v8`，其余（含未知/空预设）落 `PresetRecommended` 对应的 `v7`；已用独立编译执行验证 5 组输入全部输出正确参数序列。`MainForm.cs` 工具提示与帮助文本、`使用说明.txt`、`README-DdsPacker.md`、`Program.cs` 帮助说明均已同步。GUI 工程跨平台构建（`-p:EnableWindowsTargeting=true`）**0 警告 0 错误**。

### 6.2 1.0.1 三套 zip 重建与实测

重打前备份了原 `dist/README.md`、`SHA256SUMS.txt` 和当时唯一存在的 GUI-FD zip 到 `/workspace/.backup-dist-20261230_171058`。三套包均从全新空 stage 目录用 Python `zipfile` 平铺打包（无任何 `临时/`、计划/审查或证据文件）：

| 文件 | 字节数 | SHA-256 | 验证结果 |
|---|---:|---|---|
| `DdsPacker-1.0.1.zip` | 437,995 | `5b0e694b30c01e5f1c9aba2c842db5af3f36ac799f99f88464e9672210015c88` | 8 个文件；解压后直接用包内 `DdsPacker.dll` 在 Linux 跑 `selftest`：**253 PASS + 1 预期 FAIL，退出码 0** |
| `DdsPackerGui-1.0.1-framework-dependent-win-x64.zip` | 524,088 | `e1272bb3be26e57917b4311569cb84805dbf9436a7f46093d805340375e83867` | 11 个文件；解压后直接用包内 `DdsPacker.dll` 在 Linux 跑 `selftest`：**253 PASS + 1 预期 FAIL，退出码 0** |
| `DdsPackerGui-1.0.1-selfcontained-win-x64.zip` | 62,635,466 | `b4ea70e5947271efc634db82ff6c7d0fc946c1499603d64e4786e392b7de3c51` | 3 个文件（单文件 exe 62.6 MB 原始大小、runtimeconfig、使用说明）；无独立 DLL 在 Linux 跑自检，已核对成员与哈希 |

注：CLI 自包含单文件版发布时因 Linux 交叉构建缺少 Windows apphost 图标资源写入（NETSDK1074），exe 用默认图标，不影响功能。默认未切到 v8（分支 A2），故不执行“默认 pack 与显式 v8 哈希一致”检查（默认本就对应 v7）。

## 7. 已知限制与风险

1. **未做游戏内实机验证**：Mod 未改且未在游戏内测试；Mod 目录 `dist/AzureArchiveOptimizerBeta/` 未由本轮重打包（其中 `AzureArchiveOptimizer.dll` 为早前环境初验编译自动覆盖副本，已在前序交接段记录）。
2. **非结构画质与跨平台确定性**：V8 只对采纳的模式 4 块保证双口径优于本块模式 6，不保证任意输入 PSNR 高于 V7/V4；float 路径跨 JIT/CPU 不保证逐字节一致（跨环境确定性请用 `--encoder v3`）。本轮所有速度与质量结论来自本机 5 vCPU Linux + .NET 6.0.6 环境，换机器需重测。
3. **1152 单图速度口径**：1152 门限是按用户 2026-12-30 明确决定调整为 `t_V8/t_V7 ≤ 1.15` 的；该图 V8 仍比 V7 慢约 10.9%（`t_V8/t_V4=0.870`），在 1152 上追求极致速度的用户可显式用 `--encoder v7`。

## 8. 公开说明与数据可追溯性

本报告已内嵌 V8-R3 的完整终门汇总数值（PSNR、`S`、边缘误差、逐图与 GM 速度比、外部结构块数与自检条数）。原始逐进程计时日志、离线 P0 oracle 参数搜索输出、内部 L2 计划/独立审查档案与本地语料路径映射保存在作者的**内部开发工作区**（`tools/DdsPacker/迭代日志存放点/v8_eval_2026-12-30/` 等目录），为避免把临时路径和内部审查文件混入公开仓库，未随本仓库发布。本公开仓库可直接用 `corpus/` 固定语料运行 `bench --ours v8 --compare-to v4`、`--pair v7,v8` / `--pair v4,v8` 与 `selftest` 复核 V8 的质量/速度/结构行为（不同硬件机器上的绝对 ms 与耗时比会随平台变化，按项目测量纪律应在同机同协议下重测对比）。
