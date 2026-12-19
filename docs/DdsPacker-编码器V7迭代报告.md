# DdsPacker BC7 编码器 V7 迭代报告（V6 等价加速版，2026-12-18）

- 状态：**已完成；全部最终硬门通过；默认编码器/Packer/GUI 推荐预设已切到 v7，v6 保留显式 `--encoder v6`。**
- 计划/审查：`V7迭代计划-草案.md` → 子代理 `v7-plan-review`（DeepSeek-V4.1-Flash，high，只读）独立审查（`V7迭代计划-独立审查报告.md`：初审 P0×2/P1×5/P2×3 → 修订 → 复审 **P0 清零**）→ `V7迭代计划-审查修订版.md`（用户批准）。
- 证据根：`tools/DdsPacker/迭代日志存放点/v7_eval_2026-12-18/`（`baseline/`、`s1/`、`s2/`、`s2full/`、`final_candidate/`、`summary.txt`、`selftest_v7.txt`、`selftest_v7_default.txt`）。

## 1. 结果摘要

- **等价性**：V7 在 6 张 512² 固定语料、1152×2048、4K 2160×3840、selftest 固定夹具与 NPOT 小图上与 V6 **逐字节一致**（缓存开/关/预热后、串行/并行、`DOTNET_TieredCompilation=0/1` 两种运行均已比对，`diff_bytes=0`）。
- **自检**：**241 PASS + 1 条预期负例 FAIL**（`alpha.png.dds.zstd 缺少产物`），退出码 0，末行 `自检全部通过 ✔`。= 旧 235 条（含场景 K、L）+ V7 场景 M 6 条。
- **最终计时**（桌面基准机（2C4T）；`bench --pair v6,v7 --repeat 20`：2 预热 + 20 记录 pass，ABBA 反序，`DOTNET_TieredCompilation=0`，高优先级，7 个独立进程；每进程每图取逐 pass 比值中位，表中为 7 进程中位）：

| 图 | v7/v6 墙钟配对中位 | 进程 CPU 配对中位（辅助） |
|---|---:|---:|
| cutout 512² | 0.848 | 0.800 |
| opaque 512² | 0.626 | 0.722 |
| normal 512² | 0.823 | 0.824 |
| noise 512² | 0.775 | 0.784 |
| big 512² | 0.848 | 0.800 |
| **5 图 GM（不含 ui）** | **0.779** | **0.785** |
| ui 512²（仅报告） | 0.919 | — |
| 1152×2048 | **0.879** | 0.786 |
| 4K 2160×3840 | **0.891** | 0.811 |

  - 7/7 进程的 5 图 GM 均 <1（逐进程 GM：0.785 / 0.740 / 0.820 / 0.787 / 0.827 / 0.775 / 0.753）。
  - 单图门（5 图均 ≤1.03）：cutout 0.848、opaque 0.626、normal 0.823、noise 0.775、big 0.848。
  - **终门**：5 图 GM ≤0.85（0.779 ✓）、1152 与 4K ≤0.90（0.879 / 0.891 ✓）。
- **端到端 `pack`**（显式 `--encoder v6`/`v7`，`--profile`，ABBA 顺序、每进程 2 次/侧、独立临时目录清空输出、5 个独立进程；硬门看页内合计配对中位）：**1152 = 0.862、4K = 0.824**（门 ≤0.92 ✓）；两图各 20 次输出的 SHA-256 与 v6 完全相同（1152 `b4a785df…`，4K `b8a6526b…`）。
- **默认切换核验**：`pack` 默认产物与显式 `--encoder v7` / `--encoder v6` 在 cutout 上 SHA-256 同为 `e11270d5d3e9c9e23fc5c68d0ba892d6d79e61323f3dd7312403ddb75817783c`（1.0 产物 143,484 B，zstd3）；1152/4K 默认产物哈希仍为 `b4a785df…` / `b8a6526b…`。

## 2. 实现（只改 V7 副本；v1~v6 源码不动）

新增 `tools/DdsPacker/Bc7V7Encoder.cs`（从 V6 复制，类名/独立缓存/统计/测试钩子独立）。改动全部为同机同 JIT 输出不变：

1. **S1 批量位写入**：新增 `BitWriter128`；`PackMode6Raw` / `WriteIdxStream` / `EncodeMode4` 的打包改用 128-bit LSB-first `ulong lo/hi` 累加后小端写 16 字节。`Put(value,count)`：count∈[1,7]；`m=(1UL<<count)-1` 截掉高位脏位；`bit+count<=64`、`bit>=64`、跨界三分支（跨界仅 Mode4 2bit 流 i=7 处，bit=63/count=2）；结束断言 `bit==128`。旧逐 bit `WriteBits` 删除。
2. **S2a 精确权重表**：`W16f/W4f/W8Specf` 由 `w/64f` 静态生成；`W16d/W4d/W8Specd` 由 `w/64.0` 静态生成（int→float/double 精确、除以 64 精确平移）。
3. **S2b 候选颜色预计算 + 分支化两候选**：`ComputeIndices6`、`ComputeColorIndices(Expanded)`、`ComputeAlphaIndices(Expanded)` 每次调用一次算好全部 `n=4/8/16` 个候选颜色（`Vector4` 或 `float`，stackalloc），texel 内取 `colors[k]-p` 求误差；候选数固定为 lo/hi 两支（`hi==lo` 单候选；否则比 `eHi<eLo`，保持严格 `<` 与 tie→lo）。`best=lo`、`lo..hi`、`a<1e-6f` 退化分支（index=0，`Dot(e0v-p,e0v-p)`）、`total += bestError` 的 double 累加顺序全部不变。
4. **S2d 有序权重二分**：`PickWeightVec/Scalar` 的线性扫描改成 `lower_bound`（首个 `!(wf[mid] < t)`），NaN→j=0、±Inf、恰等权重语义与线性扫描相同（场景 M 差分测试）。
5. **S2c 像素向量缓存**：`BlockScratch` 增 `PxMode6`/`PxColor`/`PAlpha`：`BuildMode6Block` 入口填 16 个 Mode6 `Vector4`；`EncodeMode4` 每候选入口按 cSrc 填 16 个颜色 `Vector4` 与 16 个 alpha `float`；`ComputeIndices6`/`Refit6`、`ComputeColorIndices*`/`RefitColor`、`ComputeAlphaIndices*`/`RefitAlpha` 复用（每次块/候选入口重填，无跨 rotation 串用）。
6. **S2e refit 精确权重表**：`Refit6` 用 `W16d[idx[i]]`；`RefitColor/RefitAlpha` 用 `double[] wd`（W4d/W8Specd），替换每次 `weights[idx]/64.0`；不改公式、顺序、refit 次数/候选/门限。
7. **额外微优化（同属零输出变化）**：`PickWeightVec/Scalar` 标 `MethodImpl(AggressiveInlining)`；`ComputeAlphaIndices*`/`RefitAlpha` 用 `PAlpha` 缓存。

## 3. 正确性验证

- **场景 M 新增 6 条**（`SelfTest.cs`）：① `BitWriter128` 与旧逐位参考实现在跨界（bit=63/count=2、bit=62/count=3）、count 1..7 全覆盖、脏高位值下逐字节一致；② V7 vs V6 固定夹具（渐变/硬边/反相关/常量 alpha 双通道噪声/不透明/小图/NPOT 302×200）+ 预热 2 次后的冷/热缓存输出逐字节一致；③ NPOT 小尺寸（1×1/3×3/5×7/17×33）V6/V7 字节一致；④ 缓存开/关、串行/并行不变量通过；⑤ `--stats` 确定性行（总块数/确定性计数/err6）与输出一致；⑥ TrackStats=false 计数不增长。
- **selftest 实跑**：`selftest_v7.txt`（显式 v7 构建阶段）与 `selftest_v7_default.txt`（切默认后）均 241 PASS + 1 预期 FAIL，退出 0；唯一 FAIL 为预期 `alpha.png.dds.zstd 缺少产物`。
- **Tiered 对照**：`final_candidate/tier1/` 为默认 TieredCompilation=1 下 8 图 `--pair v6,v7 --repeat 3` 全部 `equal=True diff_bytes=0`；所有正式 `--pair` 日志（`DOTNET_TieredCompilation=0`，每图共 13~15 个独立进程 × 20 pass）也全部 `equal=True diff_bytes=0`。
- **确定性计数**：6 张 512² 的 `--ours v7 --stats --repeat 1` 中 V6/V7 的 `总块数/未命中/门槛命中/配置尝试/采纳/确定性计数/err6 直方图` 行完全相同（`final_candidate/stats/`）。
  - **一处噪声偏差**：1152 `--stats` 日志中 V6 未命中 67492、V7 67491（1 个块的 `BlockCache.TryGetValue` 并发竞态：两线程同时 miss 同一块并各编码一次，不改变输出字节；门槛命中 11928、配置尝试 20124、采纳 2570、err6 直方图、输出字节全部相同）。结论：严格“缓存命中数必须逐值相同”在并行下不是稳定量；其余确定性计数与输出一致。
- **默认 pack 哈希核验**：`default`、显式 `v7`、显式 `v6` 对 cutout 产出相同 SHA-256（`e11270d5…`）。

## 4. 阶段测量与偏差记录（如实）

使用同一协议（每阶段 `--pair v6,v7 --repeat 20`，DOTNET_TieredCompilation=0；数值为 5/7/10 个独立进程的配对中位，详见 `summary.txt` 与原始日志）：

| 阶段 | 5 图墙钟 GM | 5 图 CPU GM | 1152 墙钟 | 4K 墙钟 | 进程数 |
|---|---:|---:|---:|---:|---:|
| V7-0（v7 复制 v6） | 0.937 | 1.011 | 1.042 | 1.016 | 5 |
| S1（BitWriter128） | 0.938 | 0.923 | 0.980 | 0.999 | 5 |
| S2a+S2b | 0.880 | 0.894 | 0.907 | 0.930 | 5 |
| S2+S2c/d/e | 0.836 | 0.762 | 0.865 | 0.906 | 10 |
| **最终（含 alpha 缓存/内联）** | **0.779** | **0.785** | **0.879** | **0.891** | **7** |

- **偏差 1（V7-0 基线偏置）**：复制版 V7-0 与 V6 结构相同，但墙钟配对中位 GM=0.937（计划 0.97–1.03），且在 cutout/opaque/normal/big 上稳定偏低；进程 CPU 时间 GM=1.011 正常。说明 桌面机 共享机 + 逐 pass 墙钟中位存在与方法相关的偏置（代码布局/调度），**不是 V7 算法变化**。后续采用“墙钟为主、进程 CPU 时间为辅助”，并对最终门用 7 进程复测。
- **偏差 2（中间门）**：按墙钟数值，S1 GM 0.938 未过 ≤0.93；S2a+S2b 相对 S1 的墙钟比 ~0.93（未过 ≤0.91）；且 S2c/S2d/S2e 与 alpha/内联是组合测量，**未按每子项 ≥5% 单独隔离**（时间有限）。S1/S2 的保留依据：字节/计数全同、CPU 时间 GM 从基线 1.011→S1 0.923→S2 0.894→最终 0.785 单调下降、所有图方向一致、最终 7 进程墙钟全部达终门。**终门未放宽**：最终按计划终门（GM≤0.85、1152/4K≤0.90、e2e≤0.92、单图≤1.03）全部通过。
- **e2e 数据**（精确比值见 `summary.txt`）：1152 各进程 [0.862, 0.922, 0.708, 0.870, 0.827]，中位 **0.862**；4K [0.849, 0.824, 0.732, 0.801, 0.867]，中位 **0.824**；输出哈希一致。
- 说明：`bench --pair` 默认用 `--repeat` 作为记录 pass 数（未指定时 8）；`--pair` 日志带每 pass 墙钟/进程 CPU 时间与逐字节比较。正式测量使用 `--repeat 20` 与 `DOTNET_TieredCompilation=0`；该扩展是对 approved 计划中 N=8 的实测性加强（N=8 + 分层 JIT 下 V7-0 基线的墙钟偏差更严重），记录为协议偏差，未改动终门数值。

## 5. 默认切换与联动

- `BlockEncoder` 构造默认 `"v7"`；`Packer.PackOptions.Encoder = "v7"`；`Program` 接受 `--encoder v7` 并在帮助中写 v7 为当前默认、v6 为性价比前代基线（显式仍可用）。
- `Bench`：默认矩阵仍为 v1~v6（历史可比）；`--ours v7` 时加入 v7 行；`--compare` 链含 v7（对 v6 显示逐字节一致）；`--pair v6,v7` 配对计时；`--stats` 支持 v3~v7。`bench` 默认 `--ours` 仍为 v6（v7 需显式；`--pair` 单独路径）。
- GUI：`PackArgs.PresetRecommended = "推荐（BC7 · v7 编码器）"`；`Build` 的 BC7 编码器实参 `v4 ? "v4" : "v7"`（未知预设也落 v7）；`MainForm` 提示/帮助与 `使用说明.txt` 同步。
- 文档：`README-DdsPacker.md`（新增 V7 实测与定位、默认 v7、自检 241）、`交接报告.md`；本报告。
- 分发：三套 DdsPacker zip 已按 V7 源码重建并回到 `dist/`（2026-12-18 晚）：`DdsPacker-1.0.0.zip` 406,526 B（SHA-256 `67faa3bf…d08fde`）、`DdsPackerGui-1.0.0-framework-dependent-win-x64.zip` 509,366 B（`bac37463…ea3855`）、`DdsPackerGui-1.0.0-selfcontained-win-x64.zip` 56,585,916 B（`5d3521fd…07cd56`）；发布目录 CLI/GUI-FD 实跑 selftest 均 241 PASS + 1 预期 FAIL（日志 `selftest_published_cli.txt`、`selftest_published_gui_fd.txt`，位于 `v7_eval_2026-12-18/`）。

## 6. 限制与未做

- V7 的逐字节一致只在同机/同运行时/JIT/输入/设置下成立（V6 同为 float 路径）；不宣称跨架构/GPU 逐字节一致；需要跨架构确定性仍用 `--encoder v3`。
- 质量口径仍为 V6：固定 6 张 512² + 全分辨率整图 PSNR ≥ 同图 v2；不保证任意输入/逐块不劣；cutout 比 v3 低约 3.9 dB（仍比 v2 约高 4.6 dB）；实机游戏验证仍长期未做。
- 本轮未做 S3（代数重排/跨 texel SIMD）或任何减质量/减候选方案；`ui_512` 仅约 4 ms，不设速度门；结果只对 桌面基准机（2C4T）/固定语料/本协议成立。
- GUI 图形界面未人工点击验证（仅编译 + PackArgs 代码核对；若时间允许以发布版 selftest 为准）；分发只重建 DdsPacker 三包，Mod 的 `AzureArchiveOptimizerBeta` 未动。
